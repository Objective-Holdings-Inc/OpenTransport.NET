using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class AuthorizerTests
{
    private sealed class DenyAllAuthorizer : IOpenTransportAuthorizer
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            _ = principal;
            _ = operation;
            _ = cancellationToken;
            Interlocked.Increment(ref _calls);
            return new ValueTask<bool>(false);
        }
    }

    [Test]
    public async Task WebTransportHostUsesConfiguredAuthorizerOnOpen()
    {
        var authorizer = new DenyAllAuthorizer();
        await using var loop = await Loopback
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await loop.ConnectClientAsync().Bound().ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using (var handshake = new CancellationTokenSource(TestBounds.Limit))
        {
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }

        var stream = await client
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        // No END after the OPEN: the refusal answers from it and stops the client's sending, so a later write races
        // that stop (see RateLimiterTests).
        var problem = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );

        Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
    }
}
