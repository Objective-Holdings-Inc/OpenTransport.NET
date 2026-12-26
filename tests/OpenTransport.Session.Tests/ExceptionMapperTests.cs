using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ExceptionMapperTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public void SessionOptions_WithHelpers_PreserveRateLimiterAndExceptionMapper()
    {
        var limiter = new NoOpRateLimiter();
        var mapper = new ScriptableMapper((_, _, _) => new ValueTask<Problem?>((Problem?)null));
        var both = new SessionOptions { RateLimiter = limiter, ExceptionMapper = mapper };
        Expect.That(
            ReferenceEquals(both.WithRateLimiter(null).ExceptionMapper, mapper),
            "WithRateLimiter preserves ExceptionMapper"
        );
        Expect.That(
            ReferenceEquals(both.WithExceptionMapper(null).RateLimiter, limiter),
            "WithExceptionMapper preserves RateLimiter"
        );
    }

    [Test]
    public async Task SessionHandler_MapsDeclaredProblems_ObservesContextAndActivity_AndBypassesProblemException()
    {
        using var source = new ActivitySource("OpenTransport.ExceptionMapperTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        Exception? seenException = null;
        CallContext? seenContext = null;
        string? seenTraceId = null;
        var mapperCalls = 0;

        var mapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                seenException = ex;
                seenContext = ctx;
                seenTraceId = Activity.Current?.TraceId.ToString();
                if (ex is InvalidOperationException)
                {
                    return new ValueTask<Problem?>(
                        new Problem(
                            "version conflict",
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    );
                }

                if (ex is TaskCanceledException)
                {
                    return new ValueTask<Problem?>(
                        new Problem(
                            "dependency timed out",
                            [],
                            503,
                            "unavailable",
                            "https://app.example/problems/unavailable"
                        )
                    );
                }

                return new ValueTask<Problem?>((Problem?)null);
            }
        );

        var handler = new ThrowingHandler();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { ExceptionMapper = mapper },
            new FixtureValidator(),
            catalog,
            handler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        var activity = source.StartActivity("session-map-test");
        try
        {
            server.Start();
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            handler.Fault = new InvalidOperationException("concurrency");
            var conflict = await CallProblemAsync(client, MapperCatalog.DeclaredOp)
                .ConfigureAwait(false);
            Expect.That(
                conflict.Status == 409 && conflict.Title == "conflict",
                $"expected 409 conflict, got {conflict.Status} {conflict.Title}"
            );
            Expect.That(
                seenException is InvalidOperationException
                    && seenContext?.OperationKey == MapperCatalog.DeclaredOp
                    && seenContext.Principal?.Subject == "s1"
                    && seenContext.Transport == CallTransportKind.WebTransport
                    && seenContext.Codec == SessionCodecKind.Json
                    && activity is not null
                    && seenTraceId == activity.TraceId.ToString(),
                "mapper observed exception, CallContext, and Activity.Current"
            );
        }
        finally
        {
            activity?.Dispose();
        }

        // Spurious TaskCanceledException not caused by call token IS mapped.
        handler.Fault = new TaskCanceledException("index-wait");
        var timeout = await CallProblemAsync(client, MapperCatalog.DeclaredOp)
            .ConfigureAwait(false);
        Expect.That(
            timeout.Status == 503 && timeout.Title == "unavailable",
            $"expected 503 unavailable, got {timeout.Status} {timeout.Title}"
        );

        // Explicit ProblemException bypasses the mapper.
        var callsBefore = Volatile.Read(ref mapperCalls);
        handler.Fault = new ProblemException(
            new Problem(null, [], 409, "explicit", "https://app.example/problems/explicit")
        );
        var explicitProblem = await CallProblemAsync(client, MapperCatalog.DeclaredOp)
            .ConfigureAwait(false);
        Expect.That(
            explicitProblem.Status == 409 && explicitProblem.Title == "explicit",
            $"explicit problem: {explicitProblem.Status} {explicitProblem.Title}"
        );
        Expect.That(
            Volatile.Read(ref mapperCalls) == callsBefore,
            "ProblemException must bypass mapper"
        );
    }

    [Test]
    public async Task SessionHandler_FailClosedOn408UndeclaredReservedNullAndThrowingMapper()
    {
        Problem?[] badReturns =
        [
            new Problem("timeout", [], 408, "request-timeout", "https://app.example/problems/408"),
            new Problem("conflict", [], 409, "conflict", "https://app.example/problems/conflict"),
            new Problem(
                "forged",
                [],
                503,
                "token-provider-failed",
                ProblemCodes.TypePrefix + "token-provider-failed"
            ),
            null,
        ];

        foreach (var candidate in badReturns)
        {
            var path =
                candidate?.Status == 409 ? MapperCatalog.UndeclaredOp : MapperCatalog.DeclaredOp;
            var problem = await RunSingleFaultAsync(
                    new ScriptableMapper((_, _, _) => new ValueTask<Problem?>(candidate)),
                    path,
                    new InvalidOperationException("secret-internal-text")
                )
                .ConfigureAwait(false);
            Expect.That(
                problem.Status == 500 && problem.Title == "internal-error" && problem.Detail is null,
                $"expected 500 internal-error, got {problem.Status} {problem.Title} ({problem.Detail})"
            );
        }

        // Throwing mapper and spurious OCE from mapper collapse to 500 internal-error.
        Exception[] mapperFaults =
        [
            new InvalidOperationException("mapper-boom"),
            new OperationCanceledException("spurious-mapper-cancel"),
        ];
        foreach (var mapperFault in mapperFaults)
        {
            var problem = await RunSingleFaultAsync(
                    new ScriptableMapper((_, _, _) =>
                        ValueTask.FromException<Problem?>(mapperFault)
                    ),
                    MapperCatalog.DeclaredOp,
                    new InvalidOperationException("handler-boom")
                )
                .ConfigureAwait(false);
            Expect.That(
                problem.Status == 500 && problem.Title == "internal-error" && problem.Detail is null,
                $"mapper fault {mapperFault.GetType().Name} yielded {problem.Status} {problem.Title}"
            );
        }
    }

    [Test]
    public async Task RecordHub_OpenAndApply_RouteUnhandledExceptionsThroughMapper()
    {
        var mapper = new ScriptableMapper(
            (ex, _, _) =>
                ex is InvalidOperationException
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "record conflict",
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    )
                    : new ValueTask<Problem?>((Problem?)null)
        );
        var hub = new ThrowingRecordHub();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { ExceptionMapper = mapper },
            new FixtureValidator(),
            catalog,
            handler: null,
            recordHubs: [hub]
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // OpenAsync throws -> mapped to declared 409.
        hub.ThrowOnOpen = new InvalidOperationException("open-conflict");
        var openStream = await client
            .OpenCallAsync(
                new Open(
                    MapperCatalog.RecordOp,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var openProblem = await ReadProblemAsync(openStream).ConfigureAwait(false);
        Expect.That(
            openProblem.Status == 409 && openProblem.Title == "conflict",
            $"record open: {openProblem.Status} {openProblem.Title}"
        );

        // ApplyAsync throws -> mapped to declared 409.
        hub.ThrowOnOpen = null;
        hub.ThrowOnApply = new InvalidOperationException("apply-conflict");
        var applyStream = await client
            .OpenCallAsync(
                new Open(
                    MapperCatalog.RecordOp,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        // Drain initial snapshot frame.
        _ = await applyStream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var msg = new ArrayBufferWriter<byte>();
        FrameCodec.Write(msg, new SessionFrame(FrameType.Message, "{}"u8.ToArray()));
        await applyStream
            .WriteAsync(msg.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);
        var applyProblem = await ReadProblemAsync(applyStream).ConfigureAwait(false);
        Expect.That(
            applyProblem.Status == 409 && applyProblem.Title == "conflict",
            $"record apply: {applyProblem.Status} {applyProblem.Title}"
        );
    }

    private static async Task<Problem> RunSingleFaultAsync(
        IOpenTransportExceptionMapper mapper,
        string path,
        Exception handlerFault
    )
    {
        var handler = new ThrowingHandler { Fault = handlerFault };
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { ExceptionMapper = mapper },
            new FixtureValidator(),
            catalog,
            handler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        return await CallProblemAsync(client, path).ConfigureAwait(false);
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
            SessionTransportKind.WebTransport,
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

    private sealed class MapperCatalog : IOperationCatalog
    {
        internal const string DeclaredOp = "v1/op/declared";
        internal const string UndeclaredOp = "v1/op/undeclared";
        internal const string RecordOp = "v1/boards/open/{id}";

        private readonly Dictionary<string, OperationDescriptor> _ops = new(StringComparer.Ordinal)
        {
            [DeclaredOp] = new(DeclaredOp, CallShape.Unary, [], ["member"], problems: [409, 503]),
            [UndeclaredOp] = new(UndeclaredOp, CallShape.Unary, [], ["member"], problems: []),
            [RecordOp] = new(
                RecordOp,
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.NullableUuid)],
                ["member"],
                "v1/boards",
                recordHub: true,
                problems: [409, 503]
            ),
        };

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation) =>
            _ops.TryGetValue(key, out operation);
    }

    private sealed class ThrowingHandler : IOperationHandler
    {
        internal Exception Fault { get; set; } = new InvalidOperationException("boom");

        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) =>
            Fault is ProblemException pe
                ? operation.WriteProblemAsync(pe.Problem, cancellationToken)
                : ValueTask.FromException(Fault);
    }

    private sealed class ThrowingRecordHub : IRecordHub
    {
        private static readonly Guid RecordId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        internal Exception? ThrowOnOpen { get; set; }

        internal Exception? ThrowOnApply { get; set; }

        public string OperationKey => MapperCatalog.RecordOp;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) =>
            ThrowOnOpen is not null
                ? ValueTask.FromException<RecordOpenResult>(ThrowOnOpen)
                : new ValueTask<RecordOpenResult>(
                    RecordOpenResult.Opened(RecordId, "{}"u8.ToArray())
                );

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) =>
            ThrowOnApply is not null
                ? ValueTask.FromException<RecordApplyResult>(ThrowOnApply)
                : new ValueTask<RecordApplyResult>(RecordApplyResult.Snapshot("{}"u8.ToArray()));

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }

    private sealed class NoOpRateLimiter : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        ) => new(true);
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
