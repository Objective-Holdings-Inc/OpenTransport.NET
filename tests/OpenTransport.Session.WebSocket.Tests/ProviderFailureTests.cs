// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>A token provider that throws for <c>AUTHENTICATE</c> (OT-SES-228) over a real WebSocket.</summary>
[NotInParallel("session-websocket")]
internal sealed class ProviderFailureTests
{
    /// <summary>
    /// The handshake throws the provider's exception and the client session is disposed at once: the dispose does not cut
    /// the close off, so the server still learns <c>internal-error</c>.
    /// </summary>
    [Test]
    public async Task OtSes228_TheServerLearnsInternalErrorWhenTheClientIsDisposedAtOnce()
    {
        var failure = new InvalidOperationException("the token source is down");
        AccessTokenProvider tokens = (_, _) => ValueTask.FromException<string?>(failure);
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        var client = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                tokens,
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        Exception? thrown = null;
        try
        {
            await client
                .Client.HandshakeAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }
        finally
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
        }

        Expect.That(ReferenceEquals(thrown, failure), $"the handshake threw {thrown}");
        await server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            server.Transport.CloseCode == SessionCloseCode.InternalError,
            $"server close code {server.Transport.CloseCode}"
        );
    }
}
