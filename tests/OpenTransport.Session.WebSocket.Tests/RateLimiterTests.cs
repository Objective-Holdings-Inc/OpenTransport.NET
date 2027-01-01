using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// Per-call rate limiting and <see cref="OperationCall.RemoteAddress"/> over a real WebSocket loopback
/// (issue #255).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed partial class RateLimiterTests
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
                (_, _) => new ValueTask<string?>("member"),
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
        await using var authServer = await pendingAuth.Bound().ConfigureAwait(false);
        using (var hs = new CancellationTokenSource(TestBounds.Limit))
        {
            await authClient.Client.HandshakeAsync(hs.Token).Bound().ConfigureAwait(false);
        }

        // Denied call -> 429 too-many-calls, handler does not run. Every call here sends only its opening frame: the
        // refusal and this handler answer from it, and the answer stops the client's sending, so a later write would
        // race that stop.
        limiter.NextResult = false;
        var deniedStream = await authClient
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await deniedStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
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
                (_, _) => new ValueTask<string?>("member"),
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

    [Test]
    public async Task WebSocket_RateLimiterExceptionAndTimeout_LogEvents15And16()
    {
        var events = new List<(string Category, LogLevel Level, int EventId)>();
        var logger = new EventRecordingLogger(WebSocketLog.Category, events);
        WebSocketLog.ReportRateLimiterFailure(
            logger,
            "v1/public/welcome",
            new InvalidOperationException("boom")
        );
        WebSocketLog.ReportRateLimiterFailure(logger, "v1/public/welcome", exception: null);

        Expect.That(events.Count == 2, $"expected 2 log events, got {events.Count}");
        Expect.That(
            events[0].Level == LogLevel.Error && events[0].EventId == 15,
            $"event 0: {events[0]}"
        );
        Expect.That(
            events[1].Level == LogLevel.Warning && events[1].EventId == 16,
            $"event 1: {events[1]}"
        );

        // Also prove WebSocketSessionHost wires OnRateLimiterFailed through ILoggerFactory.
        var hostEvents = new List<(string Category, LogLevel Level, int EventId)>();
        using var loggerProvider = new EventRecordingLoggerProvider(hostEvents);
        var throwingLimiter = new ThrowingRateLimiter();
        var handler = new AddressRecordingHandler();
        await using var loop = await Loopback
            .StartAsync(
                handler: handler,
                allowAnonymous: true,
                rateLimiter: throwingLimiter,
                configure: builder => builder.Services.AddSingleton<ILoggerProvider>(loggerProvider)
            )
            .ConfigureAwait(false);

        var pending = loop.AcceptServerAsync();
        await using var client = await WebSocketSessionConnector
            .ConnectAsync(
                loop.Target("/desk-ws"),
                loop.ClientOptions(),
                (_, _) => new ValueTask<string?>("member"),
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
        var frame = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(frame.Type == FrameType.End, $"expected fail-open END, got {frame.Type}");
        Expect.That(
            hostEvents.Exists(static e =>
                e.Category == WebSocketLog.Category && e.Level == LogLevel.Error && e.EventId == 15
            ),
            "expected WebSocketLog event 15 on rate-limiter exception"
        );
    }

    [Test]
    public async Task WebSocket_PeerEndArrived_CancelsIncompleteUnaryAtCloseAndKeepsCompleteUnary()
    {
        // (1) Without client END, PeerEndArrived is false: closing the client cancels the held rate-limit check.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new HoldingRateLimiter(entered, cancelled, release);
            var handler = new AddressRecordingHandler();
            await using var loop = await Loopback
                .StartAsync(handler: handler, allowAnonymous: true, rateLimiter: limiter)
                .ConfigureAwait(false);

            var pending = loop.AcceptServerAsync();
            await using var client = await WebSocketSessionConnector
                .ConnectAsync(
                    loop.Target("/desk-ws"),
                    loop.ClientOptions(),
                    (_, _) => new ValueTask<string?>("member"),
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
            await stream
                .WriteAsync(Frames.Get(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await entered.Task.Bound().ConfigureAwait(false);

            await client
                .Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await cancelled.Task.Bound().ConfigureAwait(false);
            release.TrySetResult(true);
            await server.DisposeAsync().ConfigureAwait(false);
            Expect.That(handler.Calls == 0, "incomplete unary must not start after client close");
        }

        // (2) With client END, PeerEndArrived is true: closing the client keeps the held check alive and runs handler.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var handlerStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new HoldingRateLimiter(entered, cancelled, release);
            var handler = new SignallingHandler(handlerStarted);
            await using var loop = await Loopback
                .StartAsync(handler: handler, allowAnonymous: true, rateLimiter: limiter)
                .ConfigureAwait(false);

            var pending = loop.AcceptServerAsync();
            await using var client = await WebSocketSessionConnector
                .ConnectAsync(
                    loop.Target("/desk-ws"),
                    loop.ClientOptions(),
                    (_, _) => new ValueTask<string?>("member"),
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
            await stream
                .WriteAsync(Frames.Get(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAndFinishAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await entered.Task.Bound().ConfigureAwait(false);

            await client
                .Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await server.Transport.WhenClosed.Bound().ConfigureAwait(false);
            Expect.That(
                !cancelled.Task.IsCompleted,
                "complete unary check must not be cancelled at client close"
            );

            release.TrySetResult(true);
            await handlerStarted.Task.Bound().ConfigureAwait(false);
        }
    }

    private sealed class HoldingRateLimiter(
        TaskCompletionSource entered,
        TaskCompletionSource cancelled,
        TaskCompletionSource<bool> release
    ) : IOpenTransportRateLimiter
    {
        public async ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            await Task.Yield();
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            return await release.Task.ConfigureAwait(false);
        }
    }

    private sealed class SignallingHandler(TaskCompletionSource started) : IOperationHandler
    {
        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            _ = operation;
            _ = cancellationToken;
            started.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingRateLimiter : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            _ = cancellationToken;
            throw new InvalidOperationException("ws-limiter-boom");
        }
    }

    private sealed class EventRecordingLoggerProvider(
        List<(string Category, LogLevel Level, int EventId)> events
    ) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            new EventRecordingLogger(categoryName, events);

        public void Dispose() { }
    }

    private sealed class EventRecordingLogger(
        string category,
        List<(string Category, LogLevel Level, int EventId)> events
    ) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            _ = state;
            _ = exception;
            _ = formatter;
            lock (events)
            {
                events.Add((category, logLevel, eventId.Id));
            }
        }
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
