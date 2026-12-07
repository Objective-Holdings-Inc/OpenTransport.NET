using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>Hostile WebSocket messages named for OT-SES-900, 901, 910, 920, 921, 941.</summary>
[NotInParallel("session-websocket")]
internal sealed class HostileTests
{
    [Test]
    public async Task OtSes900_TextMessageClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                "{}"u8.ToArray(),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes900_TwoFramesInOneMessageClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Convert.FromHexString("0112001200"),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes900_NonShortestStreamIdClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Convert.FromHexString("40011200"),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes901_StreamIdGapClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Frames.SocketMessage(2, Frames.Get()),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes901_NewIdWithoutOpenClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Frames.SocketMessage(1, Frames.End()),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes910_FrameForClosedStreamClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Frames.SocketMessage(1, Frames.Remove()),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes920_ResetIsAnsweredAndTheSessionGoesOn()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await hold.Cancelled.Bound().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes921_UnknownResetCodeIsInternalErrorAndAnswered()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Frames.SocketMessage(1, Convert.FromHexString("200163")),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Cancelled.Bound().ConfigureAwait(false);
        // OpenTransport.NET-archive#100: the server reads the unknown byte 0x63 as internal-error (OT-SES-921), and answers with cancel
        // (OT-SES-920): each side's code is asserted on its own.
        Expect.That(
            hold.PeerReset == StreamResetCode.InternalError,
            $"the server read the reset as {hold.PeerReset}"
        );
        await BudgetTests
            .WaitUntil(() => stream.PeerReset is not null, "reset answer")
            .ConfigureAwait(false);
        Expect.That(stream.PeerReset == StreamResetCode.Cancel, $"answer {stream.PeerReset}");
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes941_VersionMismatchUsesSessionCloseCode()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        var client = await loop.ConnectClientAsync().Bound().ConfigureAwait(false);
        await using var clientSession = client;
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await client
            .Transport.Control.WriteAsync(Frames.Hello("9.0"), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.VersionMismatch, "server")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(client.Transport, SessionCloseCode.VersionMismatch, "client")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes900_OversizedMessageClosesOverloaded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var payload = new byte[SessionLimits.FrameCeiling + 9];
        await connected
            .Client.Socket.SendAsync(
                payload,
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Within("oversized send")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes900_PartialFrameDoesNotStallDispose()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await raw.SendPartialBinaryAsync(
                Frames.SocketMessage(1, Frames.Get()),
                CancellationToken.None
            )
            .Within("partial send")
            .ConfigureAwait(false);
        await server.DisposeAsync().Within("dispose during partial").ConfigureAwait(false);
        Expect.That(
            server.Transport.CloseCode == SessionCloseCode.GoingAway,
            $"close {server.Transport.CloseCode?.ToReason() ?? "null"}"
        );
    }

    [Test]
    public async Task OtSes510_SlowDripFragmentsCloseAtStartedFrameDeadline()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        var armed = loop.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
        );
        await raw.SendPartialBinaryAsync(
                Frames.SocketMessage(1, Frames.Get()),
                CancellationToken.None
            )
            .Within("slow-drip fragment")
            .ConfigureAwait(false);
        await armed.Within("started-frame deadline armed").ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds));
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_ScratchCountsTowardSessionBudget()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await BudgetTests.WaitAtRest(server).ConfigureAwait(false);
        var before = server.BufferedBytes;
        var fragment = new byte[1024 * 1024];
        await raw.SendPartialBinaryAsync(fragment, CancellationToken.None)
            .Within("scratch fragment")
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => server.BufferedBytes >= before + fragment.Length, "scratch budget")
            .ConfigureAwait(false);
        Expect.That(
            server.BufferedBytes >= before + fragment.Length,
            $"scratch {server.BufferedBytes} baseline {before}"
        );
    }
}
