using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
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
    public async Task WebSocketHostUsesConfiguredAuthorizerOnOpen()
    {
        var authorizer = new DenyAllAuthorizer();
        await using var loop = await Loopback
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        // No END after the OPEN: the refusal's PROBLEM and RESET can reach the client before a second write, and a write
        // after the client's own RESET is refused (OT-SES-332), so an END written here races the refusal.
        var problem = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );

        Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
    }
}
