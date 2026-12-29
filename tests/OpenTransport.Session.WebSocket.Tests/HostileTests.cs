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

        // The reset goes through the client's own duplex, with the code 0x63 that the table does not hold: the duplex
        // marks the stream reset and takes the server's answer as the answer to it. Written on the socket beneath the
        // duplex, the RESET left the duplex unaware of it, so it answered the server's answer with a RESET of its own, and
        // that late RESET could overwrite the code the server's call had read (#139).
        await stream
            .ResetAsync((StreamResetCode)0x63, CancellationToken.None)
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

    /// <summary>
    /// The session is disposed while the answer to AUTHENTICATE is still on the transport and the transport does
    /// not honour the cancel. The write finishes after the duplex is disposed; it must not touch the disposed
    /// write lock, and the disposal of the session must not throw (the failure of the #117 run).
    /// </summary>
    [Test]
    public async Task OtSes900_DisposeWithAHandshakeWriteInFlightEndsWithoutAnError()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            _ = await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);
            gate.Arm(holdPastCancel: true);
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("member")),
                    bound.Token
                )
                .ConfigureAwait(false);
            await gate
                .Holding.Within("the answer to AUTHENTICATE reaches the transport")
                .ConfigureAwait(false);

            await ((WebSocketDuplex)server.Transport)
                .DisposeAsync()
                .Within("dispose of the duplex")
                .ConfigureAwait(false);
            gate.Release();
            await server.DisposeAsync().Within("dispose of the session").ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            await server.DisposeAsync().ConfigureAwait(false);
        }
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

        // A message that is not whole 30 s after its first byte ends the connection by OT-SES-940: going-away, not a code.
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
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
