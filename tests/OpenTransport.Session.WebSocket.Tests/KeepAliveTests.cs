// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>OT-SES-940, OT-SES-941, OT-SES-242. RFC 6455 ping/pong and the 30 s silence close.</summary>
[NotInParallel("session-websocket")]
internal sealed class KeepAliveTests
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(
        SessionLimits.WebSocketSilenceSeconds
    );

    [Test]
    public async Task OtSes940_HostTakesTheWebSocketPingInterval()
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        await using var loop = await Loopback.StartAsync(pingInterval: ping).ConfigureAwait(false);
        Expect.That(loop.PingInterval == ping, $"ping {loop.PingInterval}");
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        Expect.That(connected.Server.Server.IsReady, "server is not ready");
    }

    /// <summary>
    /// The ping timer and the silence timer run on the manual clock. Near the floor the server has
    /// sent a ping with no payload; the pong re-arms the silence timer, so a second advance of the
    /// same size passes the floor measured from the start and the session is still open, and the
    /// server has sent another ping. Only the pong keeps the session open.
    /// </summary>
    [Test]
    public async Task OtSes940_IdleSessionSurvivesPastTheSilenceFloor(
        CancellationToken cancellationToken
    )
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        var nearFloor = Silence - ping;
        await using var loop = await Loopback.StartAsync(pingInterval: ping).ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        loop.Silence.Advance(nearFloor);
        var first = await raw.ReceivePingAsync(cancellationToken)
            .Within("server ping frame")
            .ConfigureAwait(false);
        Expect.That(first.Length == 0, $"keep-alive ping payload {first.Length} bytes");
        Expect.That(server.Transport.CloseCode is null, "server closed before the silence floor");
        var rearmed = loop.Silence.WhenTimerArmed(Silence);
        await raw.SendPongAsync(first, cancellationToken).ConfigureAwait(false);
        await rearmed.Within("the pong re-arms the silence timer").ConfigureAwait(false);
        loop.Silence.Advance(nearFloor);
        var second = await raw.ReceivePingAsync(cancellationToken)
            .Within("second server ping frame")
            .ConfigureAwait(false);
        Expect.That(second.Length == 0, $"second ping payload {second.Length} bytes");
        Expect.That(
            server.Transport.CloseCode is null,
            "server closed although the pong answered the ping"
        );
        Expect.That(server.Socket.State == WebSocketState.Open, $"socket {server.Socket.State}");
        Expect.That(server.Server.IsReady, "server left ready during the idle time");
    }

    /// <summary>
    /// The peer keeps its connection and the silence timer is never advanced, so no silence close can
    /// end the session, and the transport does not take the ping: the gate holds the server's next
    /// flush, as a peer that stopped reading does once the send buffer is full. The ping write holds
    /// the write lock, so the session must end by the bound of the frame (30 s from the start of its write) and not wait for
    /// the peer.
    /// </summary>
    [Test]
    public async Task OtSes940_PingTheTransportDoesNotTakeEndsTheSessionOverloaded(
        CancellationToken cancellationToken
    )
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        var gate = new TransportGate();
        await using var loop = await Loopback
            .StartAsync(pingInterval: ping, gate: gate)
            .ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        try
        {
            gate.Arm();
            loop.Silence.Advance(ping);
            await gate.Holding.Within("the ping reaches the transport").ConfigureAwait(false);

            // The ping is a frame like any other: 30 s from the start of its write, on the session clock (OT-SES-943).
            loop.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(
                server.Transport.CloseCode is null,
                $"server closed {server.Transport.CloseCode} at 29,999 ms"
            );
            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            var duplex = (WebSocketDuplex)server.Transport;
            await BudgetTests
                .WaitUntil(
                    () => duplex.WriteUsers == 0,
                    "aborting the wire cancels the held ping write and releases the write lock"
                )
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// OpenTransport.NET-archive#154: a ping that ticks while a large frame is on the transport waits for the write lock: the frame arrives
    /// whole and the ping (exactly <c>89 00</c>) follows it, never inside it.
    /// </summary>
    [Test]
    public async Task OtSes940_APingThatTicksDuringAFrameWriteFollowsTheWholeFrame(
        CancellationToken cancellationToken
    )
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback
            .StartAsync(paced, pingInterval: ping, gate: gate)
            .ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        try
        {
            await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Board()), cancellationToken)
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);
            gate.Arm();
            paced.Next();
            await gate.Holding.Within("the frame reaches the transport").ConfigureAwait(false);

            // The tick runs on this thread and parks on the write lock the frame holds.
            loop.Silence.Advance(ping);
            gate.Release();

            var message = await raw.ReceiveBinaryAsync(cancellationToken)
                .Within("the whole frame")
                .ConfigureAwait(false);
            Expect.That(
                message.Length > PacedHandler.PayloadBytes,
                $"the frame arrived with {message.Length} bytes"
            );
            var payload = await raw.ReceivePingAsync(cancellationToken)
                .Within("the ping after the frame")
                .ConfigureAwait(false);
            Expect.That(payload.Length == 0, $"ping payload {payload.Length}");
            Expect.That(
                server.Transport.CloseCode is null,
                $"server closed {server.Transport.CloseCode}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The transport does not honour the cancel of the ping write, so the ping stays parked past its
    /// bound and the session is disposed after the bound claimed overloaded. The close must still
    /// complete: <see cref="IDuplexSession.WhenClosed"/> finishes and the host's closed callback runs
    /// (the host forgets the session; the wrapper is not disposed, so only that callback does it).
    /// </summary>
    [Test]
    public async Task OtSes940_StuckPingBoundCompletesTheCloseWhenTheSessionIsDisposed(
        CancellationToken cancellationToken
    )
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        var gate = new TransportGate();
        await using var loop = await Loopback
            .StartAsync(pingInterval: ping, gate: gate)
            .ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        var duplex = (WebSocketDuplex)server.Transport;
        Expect.That(loop.TrackedSessions == 1, $"tracked {loop.TrackedSessions} before");
        try
        {
            gate.Arm(holdPastCancel: true);
            loop.Silence.Advance(ping);
            await gate.Holding.Within("the ping reaches the transport").ConfigureAwait(false);
            loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds));
            await BudgetTests
                .WaitUntil(
                    () => server.Transport.CloseCode == SessionCloseCode.Overloaded,
                    "the ping bound claims overloaded"
                )
                .ConfigureAwait(false);
            await duplex.DisposeAsync().Within("dispose of the session").ConfigureAwait(false);
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    public async Task OtSes940_941_SilentPeerSendsCloseWithNoStatus(
        CancellationToken cancellationToken
    )
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        loop.Silence.Advance(Silence);
        var close = await raw.ReceiveCloseAsync(cancellationToken)
            .Within("server silence close frame")
            .ConfigureAwait(false);
        Expect.That(close.Code is null, $"silence close code {close.Code}");
        Expect.That(close.Reason.Length == 0, $"silence close reason '{close.Reason}'");
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ws-partial-message-is-no-activity: the client writes the first fragment of a message and never finishes it, and keeps
    /// the connection alive with a pong every 15 s. The bytes of a message that has not arrived whole do not restart the
    /// silence timer, and the message is not whole 30 s after its first byte, so the server ends the connection by OT-SES-940
    /// at 30,000 ms: a close frame without a code, the session going-away.
    /// </summary>
    [Test]
    public async Task OtSes940_APartialMessageIsNoActivityAndEndsTheConnectionAt30SecondsFromItsFirstByte(
        CancellationToken cancellationToken
    )
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        var armed = loop.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
        );
        await raw.SendPartialBinaryAsync(new byte[] { 0x01, 0x10, 0x26 }, cancellationToken)
            .ConfigureAwait(false);
        await armed.Within("started-frame deadline armed").ConfigureAwait(false);

        var step = TimeSpan.FromMilliseconds(14_999);
        for (var i = 0; i < 2; i++)
        {
            loop.Time.Advance(step);
            loop.Silence.Advance(step);
            var silenceReset = loop.Silence.WhenTimerArmed(Silence);
            await raw.SendPongAsync(ReadOnlyMemory<byte>.Empty, cancellationToken)
                .ConfigureAwait(false);
            await silenceReset.Within("silence timer reset by pong").ConfigureAwait(false);
        }

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        loop.Silence.Advance(TimeSpan.FromMilliseconds(1));
        Expect.That(
            server.Transport.CloseCode is null,
            $"the server closed {server.Transport.CloseCode} at 29,999 ms"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        loop.Silence.Advance(TimeSpan.FromMilliseconds(1));
        var close = await raw.ReceiveCloseAsync(cancellationToken)
            .Within("close frame at 30,000 ms")
            .ConfigureAwait(false);
        Expect.That(close.Code is null, $"close code {close.Code}");
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The silence timer passes while a frame of the server is on the wire (OT-SES-940, OT-SES-943): the connection does not
    /// end under the frame. It ends when the transport has taken the frame, with a close frame that carries no code.
    /// </summary>
    [Test]
    public async Task OtSes943_TheSilenceTimerThatPassesDuringAWriteEndsTheConnectionWhenTheFrameIsTaken(
        CancellationToken cancellationToken
    )
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        var (raw, server) = await ConnectRawAsync(loop, cancellationToken).ConfigureAwait(false);
        await using var rawClient = raw;
        await using var serverSession = server;
        try
        {
            await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Board()), cancellationToken)
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);
            gate.Arm();
            paced.Next();
            await gate.Holding.Within("the frame reaches the transport").ConfigureAwait(false);

            loop.Silence.Advance(Silence);
            Expect.That(
                server.Transport.CloseCode is null,
                $"the connection ended under the frame: {server.Transport.CloseCode}"
            );

            gate.Release();
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
                .ConfigureAwait(false);
            _ = await raw.ReceiveBinaryAsync(cancellationToken)
                .Within("the whole frame")
                .ConfigureAwait(false);
            var close = await raw.ReceiveCloseAsync(cancellationToken)
                .Within("the close frame after it")
                .ConfigureAwait(false);
            Expect.That(close.Code is null, $"close code {close.Code}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Only the client's silence timer runs on the clock this test advances, so the server's close
    /// is its answer to a frame that came in. The server maps a close frame with no payload to
    /// going-away. A close with any status maps to its own code, and an aborted socket is not
    /// closed by the peer, so a received close that maps to going-away carried no status.
    /// </summary>
    [Test]
    public async Task OtSes940_941_ClientSilenceSendsCloseWithNoStatus()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var clientSilence = new ManualTimeProvider(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        WebSocketSessionConnector.SilenceClock = clientSilence;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        clientSilence.Advance(Silence);
        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.GoingAway, "client")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
        var state = connected.Server.Socket.State;
        Expect.That(
            state is WebSocketState.CloseReceived or WebSocketState.Closed,
            $"the server saw no close frame (socket {state})"
        );
    }

    [Test]
    public async Task OtSes242_DisposeOfALiveSessionIsGoingAway()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected.Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    private static async Task<(Rfc6455Client Raw, WebSocketServerSession Server)> ConnectRawAsync(
        Loopback loop,
        CancellationToken cancellationToken
    )
    {
        var pending = loop.AcceptServerAsync();
        var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        try
        {
            var server = await pending.Bound().ConfigureAwait(false);
            try
            {
                await WaitUntilReady(server, cancellationToken).ConfigureAwait(false);
                return (raw, server);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            await raw.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task WaitUntilReady(
        WebSocketServerSession server,
        CancellationToken cancellationToken
    )
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(TestBounds.Limit);
        while (!server.Server.IsReady)
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException("The server did not become ready.");
            }

            await Task.Yield();
        }
    }
}
