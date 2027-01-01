using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class ExceptionMapperTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task DiExceptionMapperFallback_MapsDeclared409AndCollapses408To500()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var return408 = false;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
                return408
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "disallowed",
                            [],
                            408,
                            "timeout",
                            "https://app.example/problems/408"
                        )
                    )
                    : new ValueTask<Problem?>(
                        new Problem(
                            "conflict",
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    )
        );

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        var app = builder.Build();
        app.UseWebSockets();
        var catalog = new MapperCatalog();
        var host = app.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            8,
            new ThrowingHandler()
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            var port = new Uri(addresses.Addresses.First()).Port;
            var accept = AcceptOneAsync(host);
            var client = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri($"ws://127.0.0.1:{port}/desk-ws"),
                    new SessionClientOptions
                    {
                        TimeProvider = time,
                        CatalogVersion = catalog.Version,
                        EnableAutoRefresh = false,
                    },
                    new NamedTokens("member").Provide,
                    [ProtocolTokens.Json]
                )
                .Bound()
                .ConfigureAwait(false);
            await using (client)
            await using (var server = await accept.Bound().ConfigureAwait(false))
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);

                var mapped = await CallProblemAsync(client.Client, MapperCatalog.OpKey)
                    .ConfigureAwait(false);
                Expect.That(
                    mapped.Status == 409 && mapped.Title == "conflict",
                    $"DI mapped status={mapped.Status} title={mapped.Title}"
                );

                return408 = true;
                var collapsed = await CallProblemAsync(client.Client, MapperCatalog.OpKey)
                    .ConfigureAwait(false);
                Expect.That(
                    collapsed.Status == 500
                        && collapsed.Title == "internal-error"
                        && collapsed.Detail is null,
                    $"408 collapsed status={collapsed.Status} title={collapsed.Title}"
                );
            }
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task MissingThrowingAndCollapsedMappers_AreLogged()
    {
        var missing = await LogsForOneFaultAsync(null).ConfigureAwait(false);
        Expect.That(
            missing.Count == 1 && missing[0] == LogLevel.Error,
            $"missing mapper: {string.Join(",", missing)}"
        );

        var throwing = await LogsForOneFaultAsync(
                new ScriptableMapper(
                    (_, _, _) =>
                        ValueTask.FromException<Problem?>(
                            new InvalidOperationException("mapper-boom")
                        )
                )
            )
            .ConfigureAwait(false);
        Expect.That(
            throwing.Count == 2 && throwing.All(level => level == LogLevel.Error),
            $"throwing mapper: {string.Join(",", throwing)}"
        );

        var disallowed = new Problem(
            null,
            [],
            408,
            "timeout",
            "https://app.example/problems/timeout"
        );
        var collapsed = await LogsForOneFaultAsync(
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>(disallowed))
            )
            .ConfigureAwait(false);
        Expect.That(
            collapsed.Count == 1 && collapsed[0] == LogLevel.Warning,
            $"collapsed mapper: {string.Join(",", collapsed)}"
        );

        var logOnly = await LogsForOneFaultAsync(
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>((Problem?)null))
            )
            .ConfigureAwait(false);
        Expect.That(logOnly.Count == 0, $"log-only mapper: {string.Join(",", logOnly)}");
    }

    [Test]
    public async Task ThrowingDiMapperFactory_KeepsTheUpgrade_AndAnswers500Logged()
    {
        var levels = await LogsForOneFaultAsync(
                null,
                static services =>
                    services.AddSingleton<IOpenTransportExceptionMapper>(_ =>
                        throw new InvalidOperationException("factory-boom")
                    )
            )
            .ConfigureAwait(false);
        Expect.That(
            levels.Count == 2 && levels.All(level => level == LogLevel.Error),
            $"throwing DI mapper factory: {string.Join(",", levels)}"
        );
    }

    [Test]
    [Arguments(CallShape.Unary)]
    [Arguments(CallShape.ServerStream)]
    [Arguments(CallShape.ClientStream)]
    [Arguments(CallShape.Duplex)]
    public async Task CallScopeInitializerFailure_IsNotOfferedToTheMapper_AndIsLogged(
        CallShape shape
    )
    {
        Exception[] faults =
        [
            new InvalidOperationException("init-failed"),
            new ProblemException(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            ),
        ];

        foreach (var fault in faults)
        {
            var mapperCalls = 0;
            var mapper = new ScriptableMapper(
                (_, _, _) =>
                {
                    Interlocked.Increment(ref mapperCalls);
                    return new ValueTask<Problem?>(
                        new Problem(
                            null,
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    );
                }
            );
            var logged = new ConcurrentQueue<Exception?>();

            var (problem, events) = await RunOneFaultAsync(
                    mapper,
                    handler: new InitializerFailingHandler(fault),
                    shape: shape,
                    logged: logged
                )
                .ConfigureAwait(false);

            Expect.That(
                problem is { Status: 500, Title: "internal-error" },
                $"{shape}: {problem.Status} {problem.Title}"
            );
            Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
            Expect.That(
                events.Count == 1 && events[0] == (LogLevel.Error, 6),
                $"events: {string.Join(",", events)}"
            );
            Expect.That(
                logged.TryPeek(out var exception) && ReferenceEquals(exception, fault),
                "logged exception"
            );
        }
    }

    [Test]
    public async Task HubOperationHookFailure_IsNotOfferedToTheMapper_AndIsLogged()
    {
        var fault = new InvalidOperationException("hook-failed");
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>(
                    new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
                );
            }
        );
        var logged = new ConcurrentQueue<Exception?>();

        var (problem, events) = await RunOneFaultAsync(
                mapper,
                handler: new HubOperationHookFailingHandler(fault),
                logged: logged
            )
            .ConfigureAwait(false);

        Expect.That(
            problem is { Status: 500, Title: "internal-error" },
            $"hook: {problem.Status} {problem.Title}"
        );
        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            events.Count == 1 && events[0] == (LogLevel.Error, 17),
            $"events: {string.Join(",", events)}"
        );
        Expect.That(
            logged.TryPeek(out var exception) && ReferenceEquals(exception, fault),
            "logged exception"
        );
    }

    [Test]
    public async Task ExplicitMapperTakesPrecedenceOverDi()
    {
        var diCalls = 0;
        var diMapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref diCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var explicitMapper = new ScriptableMapper(
            (_, _, _) =>
                new ValueTask<Problem?>(
                    new Problem(
                        "explicit",
                        [],
                        409,
                        "conflict",
                        "https://app.example/problems/conflict"
                    )
                )
        );

        var (problem, _) = await RunOneFaultAsync(
                explicitMapper,
                services => services.AddSingleton<IOpenTransportExceptionMapper>(diMapper)
            )
            .ConfigureAwait(false);

        Expect.That(
            problem is { Status: 409, Title: "conflict" },
            $"explicit: {problem.Status} {problem.Title}"
        );
        Expect.That(Volatile.Read(ref diCalls) == 0, $"DI mapper calls: {diCalls}");
    }

    [Test]
    public async Task OversizedProblem_IsLoggedAsEventFour()
    {
        var oversized = new Problem(
            new string('x', SessionLimits.ProblemPayload),
            [],
            409,
            "conflict",
            "https://app.example/problems/conflict"
        );

        var (problem, events) = await RunOneFaultAsync(
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>(oversized))
            )
            .ConfigureAwait(false);

        Expect.That(problem.Status == 500, $"status {problem.Status}");
        Expect.That(
            events.Count == 1 && events[0] == (LogLevel.Warning, 4),
            $"events: {string.Join(",", events)}"
        );
    }

    [Test]
    [Arguments(FrameType.Message)]
    [Arguments(FrameType.End)]
    [Arguments(FrameType.Problem)]
    public async Task FailedHandlerWrite_IsLoggedAsItsOwnWarning(FrameType failFrame)
    {
        var (events, mapperCalls) = await RunFailedWriteAsync(
                new WritingHandler(failFrame),
                failFrame,
                MapperCatalog.OpKey
            )
            .ConfigureAwait(false);

        Expect.That(mapperCalls == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            events.Count == 1 && events[0] == (LogLevel.Warning, 5),
            $"events: {string.Join(",", events)}"
        );
    }

    [Test]
    [Arguments(MapperCatalog.OpKey, 1)]
    [Arguments(MapperCatalog.RecordOp, 0)]
    public async Task FailedSessionProblemWrite_IsLoggedAsItsOwnWarning(
        string operationKey,
        int expectedMapperCalls
    )
    {
        // A handler fault the mapper answers, and a record open the hub does not find.
        var (events, mapperCalls) = await RunFailedWriteAsync(
                new ThrowingHandler(),
                FrameType.Problem,
                operationKey
            )
            .ConfigureAwait(false);

        Expect.That(mapperCalls == expectedMapperCalls, $"mapper calls: {mapperCalls}");
        Expect.That(
            events.Count == 1 && events[0] == (LogLevel.Warning, 5),
            $"events: {string.Join(",", events)}"
        );
    }

    [Test]
    [Arguments(FrameType.End)]
    [Arguments(FrameType.Problem)]
    public async Task HandlerEndingThatMissesTheDeadline_IsLoggedAsItsOwnWarning(FrameType held)
    {
        var (events, mapperCalls) = await RunFailedWriteAsync(
                new WritingHandler(held),
                held,
                MapperCatalog.OpKey,
                missDeadline: true
            )
            .ConfigureAwait(false);

        Expect.That(mapperCalls == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            events.Count == 1 && events[0] == (LogLevel.Warning, 5),
            $"events: {string.Join(",", events)}"
        );
    }

    [Test]
    [Arguments(MapperCatalog.OpKey)]
    [Arguments(MapperCatalog.RecordOp)]
    public async Task FailedStopSendingAfterAProblem_IsNotLoggedAsAFailedWrite(string operationKey)
    {
        // A PROBLEM a handler writes, and one the session writes for a record the hub does not find.
        var resets = new ConcurrentQueue<StreamResetCode>();
        var (events, mapperCalls) = await RunFailedWriteAsync(
                new WritingHandler(FrameType.Problem),
                failFrame: null,
                operationKey,
                stopFails: new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ),
                resets: resets
            )
            .ConfigureAwait(false);

        Expect.That(
            events.TrueForAll(entry => entry.EventId != 5),
            $"events: {string.Join(",", events)}"
        );
        Expect.That(
            events.TrueForAll(entry => entry.EventId != 1),
            $"events: {string.Join(",", events)}"
        );
        Expect.That(mapperCalls == 0, $"mapperCalls={mapperCalls}");
        Expect.That(resets.IsEmpty, $"resets after the PROBLEM: {string.Join(",", resets)}");
    }

    private static async Task<(
        List<(LogLevel Level, int EventId)> Events,
        int MapperCalls
    )> RunFailedWriteAsync(
        IOperationHandler handler,
        FrameType? failFrame,
        string operationKey,
        bool missDeadline = false,
        TaskCompletionSource? stopFails = null,
        ConcurrentQueue<StreamResetCode>? resets = null
    )
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>(
                    new Problem(
                        "conflict",
                        [],
                        409,
                        "conflict",
                        "https://app.example/problems/conflict"
                    )
                );
            }
        );
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var held = missDeadline
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        using var logs = new OperationLogs("OpenTransport.Session.WebSocket", operationKey);
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .BuildServiceProvider();
        await using var servicesLifetime = services.ConfigureAwait(false);
        var catalog = new MapperCatalog();
        var options = new SessionOptions { TimeProvider = time, ExceptionMapper = mapper };
        var host = WebSocketSessionHost.Create(
            "desk",
            options,
            new FixtureValidator(),
            catalog,
            handler,
            recordHubs: [new MissingRecordHub()],
            maxSessions: 1
        );
        await using var hostLifetime = host.ConfigureAwait(false);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            new FailingWriteSession(pair.Server, failFrame, held, stopFails, resets),
            host.SessionOptionsFor(services),
            new FixtureValidator(),
            catalog,
            handler,
            [new MissingRecordHub()]
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        OpenParameter[] parameters = string.Equals(
            operationKey,
            MapperCatalog.RecordOp,
            StringComparison.Ordinal
        )
            ? [new OpenParameter("id", SlotValue.NullValue.Instance)]
            : [];
        var stream = await client
            .OpenCallAsync(new Open(operationKey, parameters), CancellationToken.None)
            .ConfigureAwait(false);
        if (string.Equals(operationKey, MapperCatalog.OpKey, StringComparison.Ordinal))
        {
            var end = new ArrayBufferWriter<byte>();
            FrameCodec.Write(end, SessionFrame.End);
            await stream
                .WriteAsync(end.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (held is not null)
        {
            await held.Task.WaitAsync(Wait).ConfigureAwait(false);
            time.Advance(options.TerminalWriteDeadline);
        }

        using var bound = new CancellationTokenSource(Wait);
        while (
            (stopFails is null ? logs.Events().Count == 0 : !stopFails.Task.IsCompleted)
            || server.OpenOperations != 0
        )
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }

        return (logs.Events(), Volatile.Read(ref mapperCalls));
    }

    private static async Task<List<LogLevel>> LogsForOneFaultAsync(
        IOpenTransportExceptionMapper? mapper,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var (problem, events) = await RunOneFaultAsync(mapper, configureServices)
            .ConfigureAwait(false);
        Expect.That(problem.Status == 500, $"status {problem.Status}");
        return events.ConvertAll(entry => entry.Level);
    }

    private static async Task<(
        Problem Problem,
        List<(LogLevel Level, int EventId)> Events
    )> RunOneFaultAsync(
        IOpenTransportExceptionMapper? mapper,
        Action<IServiceCollection>? configureServices = null,
        IOperationHandler? handler = null,
        CallShape shape = CallShape.Unary,
        ConcurrentQueue<Exception?>? logged = null
    )
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var logs = new OperationLogs(
            "OpenTransport.Session.WebSocket",
            MapperCatalog.OpKey,
            logged
        );
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseWebSockets();
        var catalog = new MapperCatalog(shape);
        var host = app.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions { TimeProvider = time, ExceptionMapper = mapper },
            new FixtureValidator(),
            catalog,
            8,
            handler ?? new ThrowingHandler()
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            var port = new Uri(addresses.Addresses.First()).Port;
            var accept = AcceptOneAsync(host);
            var client = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri($"ws://127.0.0.1:{port}/desk-ws"),
                    new SessionClientOptions
                    {
                        TimeProvider = time,
                        CatalogVersion = catalog.Version,
                        EnableAutoRefresh = false,
                    },
                    new NamedTokens("member").Provide,
                    [ProtocolTokens.Json]
                )
                .Bound()
                .ConfigureAwait(false);
            await using (client)
            await using (var server = await accept.Bound().ConfigureAwait(false))
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);
                var problem = await CallProblemAsync(client.Client, MapperCatalog.OpKey)
                    .ConfigureAwait(false);
                return (problem, logs.Events());
            }
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class OperationLogs(
        string category,
        string operationKey,
        ConcurrentQueue<Exception?>? exceptions = null
    ) : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, int EventId)> _events = new();

        public ILogger CreateLogger(string categoryName) =>
            new Logger(this, string.Equals(categoryName, category, StringComparison.Ordinal));

        public void Dispose() { }

        internal List<(LogLevel Level, int EventId)> Events() => [.. _events];

        private sealed class Logger(OperationLogs owner, bool watched) : ILogger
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
                if (
                    watched
                    && formatter(state, exception).Contains(owner.Key, StringComparison.Ordinal)
                )
                {
                    owner._events.Enqueue((logLevel, eventId.Id));
                    owner.Exceptions?.Enqueue(exception);
                }
            }
        }

        private string Key => operationKey;

        private ConcurrentQueue<Exception?>? Exceptions => exceptions;
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(WebSocketSessionHost host)
    {
        await foreach (var session in host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("No session accepted.");
    }

    private static async Task<Problem> CallProblemAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        return await ReadProblemAsync(stream).ConfigureAwait(false);
    }

    private static async Task<Problem> ReadProblemAsync(IDuplexStream stream)
    {
        var bytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            bytes.Span,
            SessionTransportKind.WebSocket,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
    }

    private sealed class MapperCatalog(CallShape shape = CallShape.Unary) : IOperationCatalog
    {
        internal const string OpKey = "v1/items/throw";
        internal const string RecordOp = "v1/boards/open/{id}";

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            if (string.Equals(key, OpKey, StringComparison.Ordinal))
            {
                operation = new OperationDescriptor(OpKey, shape, [], ["member"], problems: [409]);
                return true;
            }

            if (string.Equals(key, RecordOp, StringComparison.Ordinal))
            {
                operation = new OperationDescriptor(
                    RecordOp,
                    CallShape.Duplex,
                    [new ParameterSlot("id", SlotKind.NullableUuid)],
                    ["member"],
                    "v1/boards",
                    recordHub: true,
                    problems: [404]
                );
                return true;
            }

            operation = null;
            return false;
        }
    }

    private sealed class ThrowingHandler : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("ws-boom");
        }
    }

    // What a generated dispatcher does when a hub operation hook throws.
    private sealed class HubOperationHookFailingHandler(Exception fault) : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            await operation
                .WriteHubOperationHookFailureAsync(fault, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // What a generated dispatcher does when a call scope initializer throws.
    private sealed class InitializerFailingHandler(Exception fault) : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            await operation
                .WriteCallScopeInitializerFailureAsync(fault, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class WritingHandler(FrameType frame) : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) =>
            frame switch
            {
                FrameType.Message => operation.WriteMessageAsync(
                    "{}"u8.ToArray(),
                    cancellationToken
                ),
                FrameType.End => operation.WriteEndAsync(cancellationToken),
                _ => operation.WriteProblemAsync(ProblemCodes.InternalError, cancellationToken),
            };
    }

    private sealed class MissingRecordHub : IRecordHub
    {
        public string OperationKey => MapperCatalog.RecordOp;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordOpenResult.NotFound());

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordApplyResult.Snapshot("{}"u8.ToArray()));

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }

    // Writes of one frame type fail, or, with held set, signal it and never finish until cancelled. With stopFails
    // set, StopSendingAsync signals it and fails. With resets set, every reset of the stream is recorded.
    private sealed class FailingWriteStream(
        IDuplexStream inner,
        FrameType? failFrame,
        TaskCompletionSource? held,
        TaskCompletionSource? stopFails,
        ConcurrentQueue<StreamResetCode>? resets
    ) : IDuplexStream
    {
        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            if (failFrame is not { } failing || frame.Span[0] != (byte)failing)
            {
                return inner.WriteAsync(frame, cancellationToken);
            }

            if (held is null)
            {
                return ValueTask.FromException(new IOException("transport write failed"));
            }

            held.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            resets?.Enqueue(code);
            return inner.ResetAsync(code, cancellationToken);
        }

        public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            if (stopFails is null)
            {
                return inner.StopSendingAsync(code, cancellationToken);
            }

            stopFails.TrySetResult();
            return ValueTask.FromException(new IOException("stop sending failed"));
        }
    }

    private sealed class FailingWriteSession(
        IDuplexSession inner,
        FrameType? failFrame,
        TaskCompletionSource? held,
        TaskCompletionSource? stopFails,
        ConcurrentQueue<StreamResetCode>? resets
    ) : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new FailingWriteStream(stream, failFrame, held, stopFails, resets);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;
    }

    private sealed class ScriptableMapper(
        Func<Exception, CallContext, CancellationToken, ValueTask<Problem?>> map
    ) : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        ) => map(exception, context, cancellationToken);
    }
}
