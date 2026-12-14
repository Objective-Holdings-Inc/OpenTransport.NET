// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>OT-SES-242, OT-SES-941. Close-frame mapping, including a true no-status close.</summary>
[NotInParallel("session-websocket")]
internal sealed class CloseMappingTests
{
    [Test]
    public void OtSes242_1001IsProtocolViolation()
    {
        var code = WebSocketCloseCodes.Map(
            WebSocketCloseStatus.EndpointUnavailable,
            "going-away",
            closePayloadLength: 2
        );
        Expect.That(
            code == SessionCloseCode.ProtocolViolation,
            $"1001 mapped to {code.ToReason()}"
        );
    }

    [Test]
    public void OtSes941_1000EmptyReasonIsProtocolViolation()
    {
        var code = WebSocketCloseCodes.Map(
            WebSocketCloseStatus.NormalClosure,
            "",
            closePayloadLength: 2
        );
        Expect.That(
            code == SessionCloseCode.ProtocolViolation,
            $"1000 empty reason mapped to {code.ToReason()}"
        );
    }

    [Test]
    public void OtSes940_EmptyPayloadCloseIsGoingAway()
    {
        var code = WebSocketCloseCodes.Map(
            WebSocketCloseStatus.NormalClosure,
            "",
            closePayloadLength: 0
        );
        Expect.That(code == SessionCloseCode.GoingAway, $"empty close mapped to {code.ToReason()}");
    }

    [Test]
    public async Task OtSes242_PeerEmptyCloseIsGoingAway()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await raw.SendCloseAsync(code: null, reason: "", CancellationToken.None)
            .Within("send empty close")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes242_Peer1001IsProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await raw.SendCloseAsync(code: 1001, reason: "going-away", CancellationToken.None)
            .Within("send 1001")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .ConfigureAwait(false);
    }
}
