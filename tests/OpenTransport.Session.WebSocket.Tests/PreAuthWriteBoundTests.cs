// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// P148 / OpenTransport.NET#368 WebSocket mirrors of the OpenTransport@fef6b1ab pre-auth write-bound scenarios.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class PreAuthWriteBoundTests
{
    /// <summary>websocket.json::ws-stalled-hello-write-ends-at-handshake-timeout</summary>
    [Test]
    public async Task WsStalledHelloWriteEndsAtHandshakeTimeout()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var server = await pending.ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        var becameReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        server.Server.OnBecameReady = () => becameReady.TrySetResult();
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            gate.Arm(holdPastCancel: true);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            await gate.Holding.WaitAsync(bound.Token).ConfigureAwait(false);
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("member")),
                    bound.Token
                )
                .ConfigureAwait(false);
            await becameReady.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

            loop.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(server.Server.CloseCode is null, "closed before the handshake deadline");
            Expect.That(
                !duplex.WhenConnectionEnded.IsCompleted,
                "connection ended before the handshake deadline"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await BudgetTests
                .WaitUntil(
                    () => duplex.CloseCode == SessionCloseCode.HandshakeTimeout,
                    "server decided handshake-timeout"
                )
                .ConfigureAwait(false);

            // Close frame waits behind the held HELLO write; OT-SES-942's 2 s bound ends the connection.
            // Wait until WriteCloseAsync has armed the bound (CloseCode is claimed first).
            await BudgetTests
                .WaitUntil(
                    () => loop.Time.HasTimerDueIn(WebSocketDuplex.CloseSendTimeout),
                    "close-frame bound armed"
                )
                .ConfigureAwait(false);
            loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.HandshakeTimeout, "server")
                .ConfigureAwait(false);
            await duplex.WhenConnectionEnded.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
            Expect.That(
                server.Server.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"session closed {server.Server.CloseCode}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>websocket.json::ws-stalled-hello-before-version-mismatch-ends-at-handshake-timeout</summary>
    [Test]
    public async Task WsStalledHelloBeforeVersionMismatchEndsAtHandshakeTimeout()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var server = await pending.ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            gate.Arm(holdPastCancel: true);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("3.0")), bound.Token)
                .ConfigureAwait(false);
            await gate.Holding.WaitAsync(bound.Token).ConfigureAwait(false);
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("member")),
                    bound.Token
                )
                .ConfigureAwait(false);

            loop.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(server.Server.CloseCode is null, "closed before the handshake deadline");

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await BudgetTests
                .WaitUntil(
                    () => duplex.CloseCode == SessionCloseCode.HandshakeTimeout,
                    "server decided handshake-timeout"
                )
                .ConfigureAwait(false);

            await BudgetTests
                .WaitUntil(
                    () => loop.Time.HasTimerDueIn(WebSocketDuplex.CloseSendTimeout),
                    "close-frame bound armed"
                )
                .ConfigureAwait(false);
            loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.HandshakeTimeout, "server")
                .ConfigureAwait(false);
            await duplex.WhenConnectionEnded.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
            Expect.That(
                server.Server.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"session closed {server.Server.CloseCode}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// websocket.json::ws-stalled-hello-write-with-refused-authenticate-ends-at-handshake-timeout
    /// </summary>
    [Test]
    public async Task WsStalledHelloWriteWithRefusedAuthenticateEndsAtHandshakeTimeout()
    {
        var refusedEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var gate = new TransportGate();
        await using var loop = await Loopback
            .StartAsync(gate: gate, validator: new SignallingRefuseValidator(refusedEntered))
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var server = await pending.ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            gate.Arm(holdPastCancel: true);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            await gate.Holding.WaitAsync(bound.Token).ConfigureAwait(false);
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("refused")),
                    bound.Token
                )
                .ConfigureAwait(false);
            await refusedEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

            loop.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(server.Server.CloseCode is null, "closed before the handshake deadline");
            Expect.That(
                !duplex.WhenConnectionEnded.IsCompleted,
                "connection ended before the handshake deadline"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await BudgetTests
                .WaitUntil(
                    () => duplex.CloseCode == SessionCloseCode.HandshakeTimeout,
                    "server decided handshake-timeout"
                )
                .ConfigureAwait(false);

            await BudgetTests
                .WaitUntil(
                    () => loop.Time.HasTimerDueIn(WebSocketDuplex.CloseSendTimeout),
                    "close-frame bound armed"
                )
                .ConfigureAwait(false);
            loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.HandshakeTimeout, "server")
                .ConfigureAwait(false);
            await duplex.WhenConnectionEnded.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
            Expect.That(
                server.Server.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"session closed {server.Server.CloseCode}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>websocket.json::ws-stalled-refusing-problem-write-ends-at-5-s-although-the-client-pings</summary>
    [Test]
    public async Task WsStalledRefusingProblemWriteEndsAtFiveSecondsAlthoughTheClientPings()
    {
        var gate = new TransportGate();
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        await using var loop = await Loopback
            .StartAsync(gate: gate, pingInterval: ping)
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var server = await pending.ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            _ = await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);

            gate.Arm(holdPastCancel: true);
            var problemBoundArmed = loop.Time.WhenTimerArmed(
                TimeSpan.FromSeconds(SessionLimits.RefusingProblemWriteSeconds)
            );
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("refused")),
                    bound.Token
                )
                .ConfigureAwait(false);
            await gate.Holding.WaitAsync(bound.Token).ConfigureAwait(false);
            await problemBoundArmed.Within("refusing PROBLEM bound armed").ConfigureAwait(false);

            // Queue a pre-ready RESET(Refused) and a keep-alive PingAsync behind the already-armed refusing
            // PROBLEM 401 write: neither may retarget or extend the 5 s OT-SES-221 bound.
            await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Board()), bound.Token)
                .ConfigureAwait(false);
            loop.Silence.Advance(ping);

            loop.Time.Advance(TimeSpan.FromSeconds(2));
            // Peer ping while PROBLEM holds the write lock: OT-SES-221 / OT-SES-943 say pings excuse nothing.
            await raw.SendPingAsync(bound.Token).ConfigureAwait(false);

            loop.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.RefusingProblemWriteSeconds)
                    - TimeSpan.FromSeconds(2)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(server.Server.CloseCode is null, "closed before the 5 s bound");
            Expect.That(
                !duplex.WhenConnectionEnded.IsCompleted,
                "connection ended before the 5 s bound"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await BudgetTests
                .WaitUntil(
                    () => duplex.CloseCode == SessionCloseCode.Overloaded,
                    "server decided overloaded"
                )
                .ConfigureAwait(false);
            // FailStuckWriteAsync aborts the wire; WhenClosed completes without the close-frame 2 s bound.
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            await duplex.WhenConnectionEnded.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// OT-SES-228 / P148: a WebSocket client with <c>HandshakeTimeout = 30 s</c> that stalls on <c>HELLO</c> closes
    /// <c>handshake-timeout</c>, not <c>overloaded</c> from OT-SES-943's 30 s stuck-frame timer.
    /// </summary>
    [Test]
    public async Task WsClientStalledHelloAtThirtySecondHandshakeTimeoutClosesHandshakeTimeout()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: false)
            .ConfigureAwait(false);
        var duplex = peer.Subject;
        var holdWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.HoldFrameWrite = async () =>
        {
            writeEntered.TrySetResult();
            await holdWrite.Task.ConfigureAwait(false);
        };

        var handshakeTimeout = TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutCeilingSeconds);
        await using var client = new SessionClient(
            duplex,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = peer.Time,
                EnableAutoRefresh = false,
                HandshakeTimeout = handshakeTimeout,
            },
            static (_, _) => new ValueTask<string?>("member")
        );

        // Register before HandshakeAsync so an unsuppressed OT-SES-943 arm during HELLO completes this wait.
        // The handshake timer itself was already armed in the SessionClient constructor at the same span.
        var stuckArmed = peer.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await writeEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        // Without suppress, ArmFrameBound arms OT-SES-943 after the constructor's handshake timer and
        // completes stuckArmed; FireLastTimerDueIn(handshakeTimeout) would then close Overloaded.
        // With suppress the stuck-frame timer never arms, so leave the handshake timer for Advance.
        Expect.That(
            !stuckArmed.IsCompleted,
            "OT-SES-943 stuck-frame timer armed during suppressed client HELLO"
        );

        peer.Time.Advance(handshakeTimeout - TimeSpan.FromMilliseconds(1));
        Expect.That(!handshake.IsCompleted, "handshake ended before the 30 s budget");
        Expect.That(client.CloseCode is null, $"closed early {client.CloseCode}");
        Expect.That(
            !stuckArmed.IsCompleted,
            "OT-SES-943 stuck-frame timer armed during suppressed client HELLO"
        );

        peer.Time.Advance(TimeSpan.FromMilliseconds(1));
        HandshakeFailedException? thrown = null;
        try
        {
            await handshake.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is { CloseCode: SessionCloseCode.HandshakeTimeout, Problem: null },
            $"expected HandshakeTimeout, got {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout || client.CloseCode is null,
            $"client close {client.CloseCode}"
        );
        Expect.That(
            duplex.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"duplex closed {duplex.CloseCode}"
        );
        Expect.That(
            duplex.CloseCode != SessionCloseCode.Overloaded,
            "OT-SES-943 Overloaded raced the 30 s handshake budget"
        );

        holdWrite.TrySetResult();
    }

    private sealed class SignallingRefuseValidator(TaskCompletionSource refusedEntered)
        : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            if (token == "refused")
            {
                refusedEntered.TrySetResult();
                return ValueTask.FromResult(CredentialValidation.Refused);
            }

            return ValueTask.FromResult(
                CredentialValidation.Accept(
                    new SessionPrincipal("s1", "https://issuer.example", ["member"], now),
                    now.AddHours(1)
                )
            );
        }
    }
}
