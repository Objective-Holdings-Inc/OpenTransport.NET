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
/// Anonymous sessions (OT-SES-226) over a real WebSocket: the connector with no token source sends a null
/// <c>AUTHENTICATE</c>, and the host opted in with <see cref="SessionOptions.AllowAnonymous"/>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AnonymousSessionTests
{
    [Test]
    public async Task OtSes226_ConnectorWithoutTokensOpensAnAnonymousSessionThatOpensNothing()
    {
        await using var loop = await Loopback
            .StartAsync(allowAnonymous: true)
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                null,
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using (var handshake = new CancellationTokenSource(TestBounds.Limit))
        {
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }

        Expect.That(client.Client.Lifetime == TimeSpan.FromHours(1), $"{client.Client.Lifetime}");
        Expect.That(server.Server.IsReady, "the anonymous session is not ready");
        Expect.That(server.Server.Principal is null, "an anonymous session has a principal");

        var stream = await client
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        // No END after the OPEN, as in AuthorizerTests: the refusal's PROBLEM and RESET can arrive before a second write.
        var problem = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(client.Client.CloseCode is null, "client closed");
        Expect.That(server.Server.CloseCode is null, "server closed");
    }

    /// <summary>
    /// An anonymous session over a real WebSocket opens the operation the catalog marks anonymous (OT-SES-226,
    /// OT-SES-316): the handler runs with no principal and the client reads its <c>MESSAGE</c> and <c>END</c>.
    /// </summary>
    [Test]
    public async Task OtSes316_AnAnonymousSessionOpensTheOperationTheCatalogMarksAnonymous()
    {
        var handler = new WelcomeHandler();
        await using var loop = await Loopback
            .StartAsync(handler: handler, allowAnonymous: true)
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                null,
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using (var handshake = new CancellationTokenSource(TestBounds.Limit))
        {
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }

        var stream = await client
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Welcome(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        var message = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(message.Type == FrameType.Message, $"got {message.Type}");
        Expect.That(
            message.Payload.Span.SequenceEqual(WelcomeHandler.Payload),
            "the welcome payload"
        );
        var end = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"got {end.Type}");
        Expect.That(handler.Calls == 1, $"the handler ran {handler.Calls} times");
        Expect.That(handler.PrincipalWasNull, "the anonymous call carried a principal");
        Expect.That(server.Server.Principal is null, "an anonymous session has a principal");
    }
}

/// <summary>Answers <c>v1/public/welcome</c> with the string <c>welcome</c> and <c>END</c>, noting its principal.</summary>
internal sealed class WelcomeHandler : IOperationHandler
{
    internal static readonly byte[] Payload = [0xA7, 0x77, 0x65, 0x6C, 0x63, 0x6F, 0x6D, 0x65];

    private int _calls;

    internal int Calls => Volatile.Read(ref _calls);

    internal bool PrincipalWasNull { get; private set; }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        // Drain the client's END before answering (as ItemHandler does) so two-way END calls end cleanly without
        // racing the WebSocket stop-sending RESET of OT-SES-332.
        _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        PrincipalWasNull = operation.Principal is null;
        _ = Interlocked.Increment(ref _calls);
        await operation.WriteMessageAsync(Payload, cancellationToken).ConfigureAwait(false);
        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
