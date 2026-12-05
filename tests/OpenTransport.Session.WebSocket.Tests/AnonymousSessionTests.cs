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
        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        var problem = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(client.Client.CloseCode is null, "client closed");
        Expect.That(server.Server.CloseCode is null, "server closed");
    }
}
