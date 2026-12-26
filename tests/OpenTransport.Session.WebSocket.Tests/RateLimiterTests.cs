using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// Per-call rate limiting and <see cref="OperationCall.RemoteAddress"/> over a real WebSocket loopback
/// (issue #255).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class RateLimiterTests
{
    [Test]
    public async Task WebSocket_AuthenticatedAndAnonymousCalls_PropagateRemoteAddressAndEnforceRateLimit()
    {
        var limiter = new RecordingRateLimiter();
        var handler = new AddressRecordingHandler();
        await using var loop = await Loopback
            .StartAsync(
                handler: handler,
                allowAnonymous: true,
                configure: builder =>
                    builder.Services.AddSingleton<IOpenTransportRateLimiter>(limiter)
            )
            .ConfigureAwait(false);

        // 1. Authenticated WebSocket session
        var pendingAuth = loop.AcceptServerAsync();
        await using var authClient = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                (_, _) => new ValueTask<string>("member"),
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var authServer = await pendingAuth.Bound().ConfigureAwait(false);
        using (var hs = new CancellationTokenSource(TestBounds.Limit))
        {
            await authClient.Client.HandshakeAsync(hs.Token).Bound().ConfigureAwait(false);
        }

        // Denied call -> 429 too-many-calls, handler does not run
        limiter.NextResult = false;
        var deniedStream = await authClient
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await deniedStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await deniedStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var problem = Frames.Read(
            await deniedStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 429 && body.Title == "too-many-calls", body.Title);
        Expect.That(handler.Calls == 0, "handler must not run when rate-limited");
        Expect.That(limiter.Observed.Count == 1, $"observed {limiter.Observed.Count}");
        Expect.That(limiter.Observed[0].Transport == CallTransportKind.WebSocket, "transport");
        Expect.That(limiter.Observed[0].Principal?.Subject == "s1", "principal");
        Expect.That(
            limiter.Observed[0].RemoteAddress is not null
                && IPAddress.IsLoopback(limiter.Observed[0].RemoteAddress!),
            $"expected loopback, got {limiter.Observed[0].RemoteAddress}"
        );

        // Allowed call -> handler runs and observes loopback RemoteAddress
        limiter.NextResult = true;
        var allowedStream = await authClient
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await allowedStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await allowedStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var end = Frames.Read(
            await allowedStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"got {end.Type}");
        Expect.That(handler.Calls == 1, $"handler ran {handler.Calls}");
        Expect.That(
            handler.LastRemoteAddress is not null
                && IPAddress.IsLoopback(handler.LastRemoteAddress),
            $"expected loopback in handler, got {handler.LastRemoteAddress}"
        );

        // 2. Anonymous WebSocket session
        var pendingAnon = loop.AcceptServerAsync();
        await using var anonClient = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                null,
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var anonServer = await pendingAnon.Bound().ConfigureAwait(false);
        using (var hs = new CancellationTokenSource(TestBounds.Limit))
        {
            await anonClient.Client.HandshakeAsync(hs.Token).Bound().ConfigureAwait(false);
        }

        limiter.NextResult = false;
        var anonStream = await anonClient
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await anonStream
            .WriteAsync(Frames.Welcome(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await anonStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var anonProblem = Frames.Read(
            await anonStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(anonProblem.Type == FrameType.Problem, $"got {anonProblem.Type}");
        var anonBody = Frames.ReadProblem(anonProblem);
        Expect.That(anonBody.Status == 429 && anonBody.Title == "too-many-calls", anonBody.Title);
        Expect.That(limiter.Observed[^1].Principal is null, "anonymous principal must be null");
        Expect.That(
            limiter.Observed[^1].RemoteAddress is not null
                && IPAddress.IsLoopback(limiter.Observed[^1].RemoteAddress!),
            $"expected loopback, got {limiter.Observed[^1].RemoteAddress}"
        );
    }

    [Test]
    public async Task WebSocket_ExplicitOptionsRateLimiter_WinsOverDiRegisteredLimiter()
    {
        var explicitLimiter = new RecordingRateLimiter { NextResult = false };
        var diLimiter = new RecordingRateLimiter { NextResult = true };
        var handler = new AddressRecordingHandler();
        await using var loop = await Loopback
            .StartAsync(
                handler: handler,
                rateLimiter: explicitLimiter,
                configure: builder =>
                    builder.Services.AddSingleton<IOpenTransportRateLimiter>(diLimiter)
            )
            .ConfigureAwait(false);

        var pending = loop.AcceptServerAsync();
        await using var client = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                (_, _) => new ValueTask<string>("member"),
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using (var hs = new CancellationTokenSource(TestBounds.Limit))
        {
            await client.Client.HandshakeAsync(hs.Token).Bound().ConfigureAwait(false);
        }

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
        Expect.That(body.Status == 429 && body.Title == "too-many-calls", body.Title);
        Expect.That(explicitLimiter.Observed.Count == 1, "explicit limiter must run");
        Expect.That(diLimiter.Observed.Count == 0, "DI limiter must not run");
        Expect.That(handler.Calls == 0, "handler must not run");
    }

    private sealed class RecordingRateLimiter : IOpenTransportRateLimiter
    {
        internal List<CallRateLimitContext> Observed { get; } = [];
        internal bool NextResult { get; set; } = true;

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            Observed.Add(context);
            return new ValueTask<bool>(NextResult);
        }
    }

    private sealed class AddressRecordingHandler : IOperationHandler
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);
        internal IPAddress? LastRemoteAddress { get; private set; }

        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            LastRemoteAddress = operation.RemoteAddress;
            Interlocked.Increment(ref _calls);
            return operation.WriteEndAsync(cancellationToken);
        }
    }
}
