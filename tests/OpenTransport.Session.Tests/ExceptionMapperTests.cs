using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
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
            static (_, _) => new ValueTask<string?>("member")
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
                problem is { Status: 500, Title: "internal-error", Detail: null },
                $"expected 500, got {problem.Status} {problem.Title} ({problem.Detail})"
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
                    new ScriptableMapper(
                        (_, _, _) => ValueTask.FromException<Problem?>(mapperFault)
                    ),
                    MapperCatalog.DeclaredOp,
                    new InvalidOperationException("handler-boom")
                )
                .ConfigureAwait(false);
            Expect.That(
                problem is { Status: 500, Title: "internal-error", Detail: null },
                $"fault {mapperFault.GetType().Name}: {problem.Status} {problem.Title}"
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
            static (_, _) => new ValueTask<string?>("member")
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

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordHub_ProblemException_BypassesTheMapper(bool onApply)
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reports = 0;
        var fault = new ProblemException(
            new Problem(null, [], 409, "explicit", "https://app.example/problems/explicit")
        );
        var hub = new ThrowingRecordHub
        {
            ThrowOnOpen = onApply ? null : fault,
            ThrowOnApply = onApply ? fault : null,
        };
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, _) => Interlocked.Increment(ref reports),
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(
                new Open(
                    MapperCatalog.RecordOp,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        if (onApply)
        {
            // Drain the initial snapshot frame.
            _ = await stream
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var message = new ArrayBufferWriter<byte>();
            FrameCodec.Write(message, new SessionFrame(FrameType.Message, "{}"u8.ToArray()));
            await stream
                .WriteAsync(message.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var problem = await ReadProblemAsync(stream).ConfigureAwait(false);
        Expect.That(
            problem is { Status: 409, Title: "explicit" },
            $"record problem: {problem.Status} {problem.Title}"
        );
        Expect.That(
            Volatile.Read(ref mapperCalls) == 0 && Volatile.Read(ref reports) == 0,
            $"ProblemException must bypass the mapper: {mapperCalls} {reports}"
        );
    }

    [Test]
    public async Task EqualCopyOfInternalError_IsNotACollapse_WhenUndeclared()
    {
        var operation = new OperationDescriptor(
            "v1/op/copy",
            CallShape.Unary,
            [],
            ["member"],
            problems: []
        );
        var outcome = await ExceptionMapping
            .MapWithOutcomeAsync(
                () =>
                    new ScriptableMapper(
                        (_, _, _) =>
                            new ValueTask<Problem?>(ProblemCodes.Create(500, "internal-error"))
                    ),
                operation,
                new CallContext(operation.Key, null, CallTransportKind.Rest, SessionCodecKind.Json),
                new InvalidOperationException("boom"),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(
            outcome.Problem.Status == 500 && !outcome.ResultCollapsed && !outcome.ShouldReport,
            $"copy of internal-error: collapsed={outcome.ResultCollapsed}"
        );
    }

    [Test]
    public async Task MappedProblemOverThePayloadLimit_IsDowngradedAndReported()
    {
        var oversized = new Problem(
            new string('x', SessionLimits.ProblemPayload),
            [],
            409,
            "conflict",
            "https://app.example/problems/conflict"
        );
        var downgraded = new List<string>();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = new ScriptableMapper(
                    (_, _, _) => new ValueTask<Problem?>(oversized)
                ),
                OnProblemDowngraded = downgraded.Add,
            },
            new FixtureValidator(),
            catalog,
            new ThrowingHandler()
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var problem = await CallProblemAsync(client, MapperCatalog.DeclaredOp)
            .ConfigureAwait(false);

        Expect.That(
            problem is { Status: 500, Title: "internal-error", Detail: null },
            $"downgraded: {problem.Status} {problem.Title}"
        );
        Expect.That(
            downgraded.Count == 1 && downgraded[0] == MapperCatalog.DeclaredOp,
            $"downgrade report: {string.Join(",", downgraded)}"
        );
    }

    [Test]
    public async Task PeerDisconnectDuringAWrite_IsNeitherMappedNorReported()
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reports = 0;
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var handler = new WritingHandler(catches: true);
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                () =>
                {
                    pair.Server.ObservePeerClose(SessionCloseCode.GoingAway);
                    return new OperationCanceledException("peer disconnected");
                }
            ),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, _) => Interlocked.Increment(ref reports),
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await handler.Returned.Task.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            Volatile.Read(ref mapperCalls) == 0 && Volatile.Read(ref reports) == 0,
            $"a disconnect is no handler failure: {mapperCalls} {reports}"
        );
    }

    [Test]
    public async Task WireEncodeException_RejectsNone_AndForces500EvenWhenMapperReturnsDeclaredStatus()
    {
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new WireEncodeException(WireReason.None)
        );

        Exception? seenException = null;
        string? seenKey = null;
        var mapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                seenException = ex;
                seenKey = ctx.OperationKey;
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

        var problem = await RunSingleFaultAsync(
                mapper,
                MapperCatalog.DeclaredOp,
                new WireEncodeException(WireReason.SubMicrosecond)
            )
            .ConfigureAwait(false);
        Expect.That(
            seenException is WireEncodeException { Reason: WireReason.SubMicrosecond }
                && seenKey == MapperCatalog.DeclaredOp,
            $"mapper saw {seenException?.GetType().Name} / {seenKey}"
        );
        Expect.That(
            problem.Status == 500 && problem.Title == "internal-error" && problem.Detail is null,
            $"expected forced 500 internal-error, got {problem.Status} {problem.Title} ({problem.Detail})"
        );
    }

    [Test]
    public async Task MappedPayloadTooLarge_IsAnsweredWithAnEqualCopy_AndIsNotACollapse()
    {
        var operation = new OperationDescriptor(
            "v1/op/large",
            CallShape.Unary,
            [],
            ["member"],
            problems: [413]
        );
        var outcome = await ExceptionMapping
            .MapWithOutcomeAsync(
                () =>
                    new ScriptableMapper(
                        (_, _, _) => new ValueTask<Problem?>(ProblemCodes.PayloadTooLarge)
                    ),
                operation,
                new CallContext(operation.Key, null, CallTransportKind.Rest, SessionCodecKind.Json),
                new InvalidOperationException("boom"),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        // The shared instance would stop the client's sending with too-large; a mapped one stops it with cancel.
        Expect.That(
            outcome.Problem.Status == 413
                && outcome.Problem.Type == ProblemCodes.PayloadTooLarge.Type
                && !ReferenceEquals(outcome.Problem, ProblemCodes.PayloadTooLarge)
                && !outcome.ResultCollapsed,
            $"mapped payload-too-large: {outcome.Problem.Status} collapsed={outcome.ResultCollapsed}"
        );
    }

    [Test]
    public async Task MissingThrowingAndCollapsedMappers_AreReported_AcceptedResultIsNot()
    {
        var conflict = new Problem(
            "conflict",
            [],
            409,
            "conflict",
            "https://app.example/problems/conflict"
        );
        var disallowed = new Problem(
            null,
            [],
            408,
            "timeout",
            "https://app.example/problems/timeout"
        );
        var mapperBoom = new InvalidOperationException("mapper-boom");
        (IOpenTransportExceptionMapper? Mapper, bool Found, bool Threw, bool Collapsed)[] cases =
        [
            (null, false, false, false),
            (
                new ScriptableMapper((_, _, _) => ValueTask.FromException<Problem?>(mapperBoom)),
                true,
                true,
                false
            ),
            (
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>(disallowed)),
                true,
                false,
                true
            ),
        ];

        foreach (var (mapper, found, threw, collapsed) in cases)
        {
            var reports =
                new List<(CallContext Context, Exception Ex, ExceptionMappingOutcome Out)>();
            var fault = new InvalidOperationException("handler-boom");
            var problem = await RunSingleFaultAsync(
                    mapper,
                    MapperCatalog.DeclaredOp,
                    fault,
                    (context, ex, outcome) => reports.Add((context, ex, outcome))
                )
                .ConfigureAwait(false);
            Expect.That(problem.Status == 500, $"status {problem.Status}");
            Expect.That(
                reports.Count == 1
                    && reports[0].Context.OperationKey == MapperCatalog.DeclaredOp
                    && ReferenceEquals(reports[0].Ex, fault)
                    && reports[0].Out.MapperFound == found
                    && (reports[0].Out.MapperException is not null) == threw
                    && reports[0].Out.ResultCollapsed == collapsed,
                $"report for found={found} threw={threw} collapsed={collapsed}: {reports.Count}"
            );
        }

        var logOnlyReports = 0;
        var logOnly = await RunSingleFaultAsync(
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>((Problem?)null)),
                MapperCatalog.DeclaredOp,
                new InvalidOperationException("handler-boom"),
                (_, _, _) => Interlocked.Increment(ref logOnlyReports)
            )
            .ConfigureAwait(false);
        Expect.That(
            logOnly.Status == 500 && Volatile.Read(ref logOnlyReports) == 0,
            $"null (log-only) mapper result must not be reported: {logOnly.Status} {logOnlyReports}"
        );

        var accepted = 0;
        var mapped = await RunSingleFaultAsync(
                new ScriptableMapper((_, _, _) => new ValueTask<Problem?>(conflict)),
                MapperCatalog.DeclaredOp,
                new InvalidOperationException("handler-boom"),
                (_, _, _) => Interlocked.Increment(ref accepted)
            )
            .ConfigureAwait(false);
        Expect.That(
            mapped.Status == 409 && Volatile.Read(ref accepted) == 0,
            $"accepted result must not be reported: {mapped.Status} {accepted}"
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedMessageWrite_IsNotOfferedToTheMapper(bool handlerCatches)
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reports = new List<(Exception Ex, ExceptionMappingOutcome Out)>();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                static () => new IOException("transport write failed")
            ),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, ex, outcome) => reports.Add((ex, outcome)),
            },
            new FixtureValidator(),
            catalog,
            new WritingHandler(handlerCatches)
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var problem = await CallProblemAsync(client, MapperCatalog.DeclaredOp)
            .ConfigureAwait(false);

        Expect.That(problem.Status == 500, $"status {problem.Status}");
        Expect.That(
            Volatile.Read(ref mapperCalls) == 0,
            "a write failure must not reach the mapper"
        );
        Expect.That(
            reports.Count == 1 && reports[0].Ex is IOException && !reports[0].Out.MapperFound,
            $"the write failure is reported: {reports.Count}"
        );
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(0, true)]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task ThrowAfterTheEnding_IsObserved_AndWritesNoSecondEnding(
        int ending,
        bool problemException
    )
    {
        Exception fault = problemException
            ? new ProblemException(
                new Problem(null, [], 409, "explicit", "https://app.example/problems/explicit")
            )
            : new InvalidOperationException("after-end");
        var mapperCalls = 0;
        var reports = 0;
        var observed = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ExceptionMappingOutcome? lastOutcome = null;
        var mapper = new ScriptableMapper(
            (ex, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                observed.TrySetResult(ex);
                return new ValueTask<Problem?>(
                    new Problem(
                        "timeout",
                        [],
                        408,
                        "request-timeout",
                        "https://app.example/problems/408"
                    )
                );
            }
        );
        var written = new ConcurrentQueue<FrameType>();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(pair.Server, fault: null, written),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, ex, outcome) =>
                {
                    Interlocked.Increment(ref reports);
                    lastOutcome = outcome;
                    observed.TrySetResult(ex);
                },
            },
            new FixtureValidator(),
            catalog,
            new EndThenThrowHandler(ending, fault)
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        var seen = await observed.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(ReferenceEquals(seen, fault), $"observed {seen.GetType().Name}");
        Expect.That(
            Volatile.Read(ref mapperCalls) == (problemException ? 0 : 1),
            $"mapper calls: {mapperCalls}"
        );
        Expect.That(
            Volatile.Read(ref reports) == (problemException ? 1 : 0)
                && (
                    !problemException
                    || lastOutcome is { MapperFound: false, ResultCollapsed: false }
                ),
            $"reports: {reports}, collapsed: {lastOutcome?.ResultCollapsed}"
        );
        Expect.That(
            string.Join(",", written) == nameof(FrameType.End),
            $"frames written: {string.Join(",", written)}"
        );
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task SessionClosedInsideTheMapper_WritesNoProblem(int path)
    {
        // 0: IRecordHub.OpenAsync throws. 1: a handler cancellation of its own. 2: a handler fault.
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        var written = new ConcurrentQueue<FrameType>();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var mapper = new ScriptableMapper(
            async (_, _, _) =>
            {
                await opened.Task.ConfigureAwait(false);
                await pair
                    .Client.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                    .ConfigureAwait(false);
                entered.TrySetResult();
                // 408 is a collapse, which would be reported if the outcome were kept.
                return path == 1
                    ? new Problem(null, [], 408, "timeout", "https://app.example/problems/408")
                    : new Problem(null, [], 409, "conflict", "https://app.example/problems/c");
            }
        );
        var handler = new ThrowingHandler
        {
            Fault =
                path == 1
                    ? new OperationCanceledException("own")
                    : new InvalidOperationException("boom"),
        };
        var hub = new ThrowingRecordHub { ThrowOnOpen = new InvalidOperationException("open") };
        await using var server = new SessionServer(
            new FailingMessageSession(pair.Server, fault: null, written),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, _) => Interlocked.Increment(ref reports),
            },
            new FixtureValidator(),
            catalog,
            handler,
            recordHubs: [hub]
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var open =
            path == 0
                ? new Open(
                    MapperCatalog.RecordOp,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                )
                : new Open(MapperCatalog.DeclaredOp, []);
        _ = await client.OpenCallAsync(open, CancellationToken.None).ConfigureAwait(false);
        opened.TrySetResult();
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(written.IsEmpty, $"frames written: {string.Join(",", written)}");
        Expect.That(Volatile.Read(ref reports) == 0, $"reports: {reports}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordHub_SpuriousCancellation_IsMapped(bool onApply)
    {
        var fault = new TaskCanceledException("index-wait");
        var mapper = new ScriptableMapper(
            (ex, _, _) =>
                ReferenceEquals(ex, fault)
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "dependency timed out",
                            [],
                            503,
                            "unavailable",
                            "https://app.example/problems/unavailable"
                        )
                    )
                    : new ValueTask<Problem?>((Problem?)null)
        );
        var hub = new ThrowingRecordHub
        {
            ThrowOnOpen = onApply ? null : fault,
            ThrowOnApply = onApply ? fault : null,
        };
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await OpenRecordAsync(client, onApply).ConfigureAwait(false);
        var problem = await ReadProblemAsync(stream).ConfigureAwait(false);

        Expect.That(
            problem is { Status: 503, Title: "unavailable" },
            $"spurious cancellation: {problem.Status} {problem.Title}"
        );
    }

    [Test]
    public async Task RecordApplyFaultOverThePayloadLimit_IsDowngradedAndReported()
    {
        var downgraded = new ConcurrentQueue<string>();
        var hub = new ThrowingRecordHub
        {
            Applied = RecordApplyResult.Fault(
                new Problem(
                    new string('x', SessionLimits.ProblemPayload),
                    [],
                    409,
                    "conflict",
                    "https://app.example/problems/conflict"
                )
            ),
        };
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { OnProblemDowngraded = downgraded.Enqueue },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await OpenRecordAsync(client, apply: true).ConfigureAwait(false);
        var problem = await ReadProblemAsync(stream).ConfigureAwait(false);

        Expect.That(
            problem is { Status: 500, Title: "internal-error", Detail: null },
            $"downgraded: {problem.Status} {problem.Title}"
        );
        Expect.That(
            string.Join(",", downgraded) == MapperCatalog.RecordOp,
            $"downgrade report: {string.Join(",", downgraded)}"
        );
    }

    [Test]
    public async Task FailedEndWrite_IsTreatedAsTransportWriteFault()
    {
        var mapperCalls = 0;
        var reported = new TaskCompletionSource<ExceptionMappingOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                static () => new InvalidOperationException("end-write-boom"),
                written: null,
                failFrame: FrameType.End
            ),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, outcome) => reported.TrySetResult(outcome),
            },
            new FixtureValidator(),
            catalog,
            new WriteEndOnlyHandler()
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        var outcome = await reported.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            outcome.TransportWriteFault,
            "failed WriteEndAsync must be TransportWriteFault"
        );
    }

    [Test]
    public async Task ThrowAfterTheHandlersReset_IsObserved_WithoutACollapseReport()
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                observed.TrySetResult();
                return new ValueTask<Problem?>(
                    new Problem(
                        "timeout",
                        [],
                        408,
                        "request-timeout",
                        "https://app.example/problems/408"
                    )
                );
            }
        );
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, _) => Interlocked.Increment(ref reports),
            },
            new FixtureValidator(),
            catalog,
            new ResetThenThrowHandler()
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        await observed.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(Volatile.Read(ref reports) == 0, $"reports: {reports}");
    }

    [Test]
    public async Task FailedProblemWrite_IsNotOfferedToTheMapper()
    {
        var (mapperCalls, fault, outcome) = await RunFailedWriteAsync(
                new WriteProblemOnlyHandler(),
                FrameType.Problem
            )
            .ConfigureAwait(false);

        Expect.That(mapperCalls == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            fault is IOException && outcome.TransportWriteFault,
            $"failed WriteProblemAsync: {fault.GetType().Name} {outcome.TransportWriteFault}"
        );
    }

    [Test]
    public async Task FailedMessageWriteRethrownAfterAFailedEnding_IsNotOfferedToTheMapper()
    {
        var handler = new RethrowFirstWriteFaultHandler();
        var (mapperCalls, fault, outcome) = await RunFailedWriteAsync(
                handler,
                FrameType.Message,
                alsoFail: FrameType.End
            )
            .ConfigureAwait(false);

        Expect.That(mapperCalls == 0, $"mapper calls: {mapperCalls}");
        Expect.That(
            ReferenceEquals(fault, handler.First) && outcome.TransportWriteFault,
            $"rethrown MESSAGE fault: {fault.Message} {outcome.TransportWriteFault}"
        );
    }

    private static async Task<(
        int MapperCalls,
        Exception Fault,
        ExceptionMappingOutcome Outcome
    )> RunFailedWriteAsync(
        IOperationHandler handler,
        FrameType failFrame,
        FrameType? alsoFail = null
    )
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reported = new TaskCompletionSource<(Exception, ExceptionMappingOutcome)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                static () => new IOException("transport write failed"),
                written: null,
                failFrame,
                alsoFail
            ),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, ex, outcome) => reported.TrySetResult((ex, outcome)),
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        var (fault, outcome) = await reported.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);
        return (Volatile.Read(ref mapperCalls), fault, outcome);
    }

    [Test]
    public async Task SwallowedWriteFault_IsCollectable_WhileTheCallIsStillHeld()
    {
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var catalog = new MapperCatalog();
        Expect.That(catalog.TryGet(MapperCatalog.DeclaredOp, out var descriptor), "descriptor");
        var call = new OperationCall(
            descriptor!,
            new Open(MapperCatalog.DeclaredOp, []),
            principal: null,
            new FailingMessageStream(
                pair.Server.Control,
                static () => new IOException("transport write failed"),
                written: null
            ),
            SessionCodecKind.Json,
            SessionTransportKind.WebTransport,
            _ => true,
            _ => { }
        );

        var fault = SwallowFailedMessageWrite(call);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Expect.That(!fault.IsAlive, "the call keeps a swallowed write fault alive");
        GC.KeepAlive(call);
    }

    // The write fails synchronously, and a thread of its own leaves nothing of it on the test's thread.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SwallowFailedMessageWrite(OperationCall call)
    {
        WeakReference? fault = null;
        var thread = new Thread(() =>
        {
            var write = call.WriteMessageAsync("{}"u8.ToArray(), CancellationToken.None).AsTask();
            if (write.Exception?.InnerException is IOException failure)
            {
                fault = new WeakReference(failure);
            }
        });
        thread.Start();
        thread.Join();
        Expect.That(fault is not null, "the MESSAGE write did not fail");
        return fault!;
    }

    [Test]
    [Arguments(FrameType.Problem)]
    [Arguments(FrameType.End)]
    public async Task FailedSessionEnding_IsResetBeforeItIsReported(FrameType failFrame)
    {
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        IOperationHandler handler =
            failFrame == FrameType.Problem ? new ThrowingHandler() : new WritingHandler(false);
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                static () => new IOException("transport write failed"),
                written: null,
                failFrame
            ),
            new SessionOptions
            {
                OnExceptionMapped = (_, _, outcome) =>
                {
                    if (outcome.TransportWriteFault)
                    {
                        throw new InvalidOperationException("report-boom");
                    }
                },
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        while (
            (
                await stream
                    .ReadAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(Wait)
                    .ConfigureAwait(false)
            ).Length > 0
        ) { }

        Expect.That(
            stream.PeerReset == StreamResetCode.InternalError,
            $"reset: {stream.PeerReset}"
        );
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MapperThatCancelsAfterTheEnding_StillLeavesTheFaultReported(bool throughCall)
    {
        var mapper = new ScriptableMapper(
            (_, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reported = new TaskCompletionSource<(Exception, ExceptionMappingOutcome)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handler = new ResetThenThrowHandler(throughCall);
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, ex, outcome) => reported.TrySetResult((ex, outcome)),
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        var (fault, outcome) = await reported.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(
            ReferenceEquals(fault, handler.Fault) && !outcome.TransportWriteFault,
            $"reported: {fault.GetType().Name} {outcome.TransportWriteFault}"
        );
    }

    [Test]
    public async Task PeerResetOfTheCallStreamDuringAWrite_IsNeitherMappedNorReported()
    {
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reports = 0;
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var handler = new ResetThenWriteHandler();
        await using var server = new SessionServer(
            new FailingMessageSession(
                pair.Server,
                static () => new OperationCanceledException("stream reset"),
                written: null
            ),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, _) => Interlocked.Increment(ref reports),
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        handler.ClientStream.TrySetResult(stream);
        await handler.Returned.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(handler.SeenReset == StreamResetCode.Cancel, $"reset: {handler.SeenReset}");
        Expect.That(server.CloseCode is null, $"session closed: {server.CloseCode}");
        Expect.That(
            Volatile.Read(ref mapperCalls) == 0 && Volatile.Read(ref reports) == 0,
            $"a peer reset is no handler failure: {mapperCalls} {reports}"
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PostFrameStopFault_IsNeitherAWriteFaultNorMapped(bool problem)
    {
        var catalog = new MapperCatalog();
        Expect.That(catalog.TryGet(MapperCatalog.DeclaredOp, out var descriptor), "descriptor");
        var mapperCalls = 0;
        var stream = new StopFaultTerminalStream();
        var call = new OperationCall(
            descriptor!,
            new Open(MapperCatalog.DeclaredOp, []),
            principal: null,
            stream,
            SessionCodecKind.Json,
            SessionTransportKind.WebTransport,
            _ => true,
            _ => { },
            mapUnhandledException: (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem>(ProblemCodes.InternalError);
            }
        );

        Exception? caught = null;
        try
        {
            var write = problem
                ? call.WriteProblemAsync(ProblemCodes.InternalError, CancellationToken.None)
                : call.WriteEndAsync(CancellationToken.None);
            await write.ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            caught = ex;
        }

        Expect.That(caught is not null, "the stop after the terminal frame did not fail");
        Expect.That(!call.IsTransportWriteFault(caught!), "a stop fault is no write fault");
        await call.WriteUnhandledExceptionAsync(caught!, CancellationToken.None)
            .ConfigureAwait(false);

        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
        Expect.That(stream.Writes == 1, $"writes: {stream.Writes}");
    }

    [Test]
    public async Task MapperCancelledBeforeTheEnding_ReportsTheFault_AndWritesNoProblem()
    {
        var clientStream = new TaskCompletionSource<IDuplexStream>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new ConcurrentQueue<Exception>();
        var written = new ConcurrentQueue<FrameType>();
        var fault = new InvalidOperationException("before-end");
        var mapper = new ScriptableMapper(
            async (_, _, token) =>
            {
                var peer = await clientStream.Task.ConfigureAwait(false);
                await peer.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                    .ConfigureAwait(false);
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return null;
            }
        );
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(pair.Server, fault: null, written, observeResets: true),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, ex, _) =>
                {
                    reports.Enqueue(ex);
                    reported.TrySetResult();
                },
            },
            new FixtureValidator(),
            catalog,
            new ThrowingHandler { Fault = fault }
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        clientStream.TrySetResult(stream);
        await reported.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(
            reports.Count == 1 && reports.TryPeek(out var seen) && ReferenceEquals(seen, fault),
            $"reports: {reports.Count}"
        );
        Expect.That(written.IsEmpty, $"frames written: {string.Join(",", written)}");
    }

    [Test]
    public async Task EndWrittenOnTheStreamWhileTheMapperRuns_GetsNoProblem()
    {
        var handler = new CapturingReportThroughCallHandler();
        var writeFaults = 0;
        var mapper = new ScriptableMapper(
            async (_, _, token) =>
            {
                var end = new ArrayBufferWriter<byte>();
                FrameCodec.Write(end, SessionFrame.End);
                await handler
                    .Operation!.Stream.WriteAsync(end.WrittenMemory, token)
                    .ConfigureAwait(false);
                return new Problem(
                    "conflict",
                    [],
                    409,
                    "conflict",
                    "https://app.example/problems/conflict"
                );
            }
        );
        var written = new ConcurrentQueue<FrameType>();
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            new FailingMessageSession(pair.Server, fault: null, written),
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (_, _, outcome) =>
                {
                    if (outcome.TransportWriteFault)
                    {
                        Interlocked.Increment(ref writeFaults);
                    }
                },
            },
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await client
            .OpenCallAsync(new Open(MapperCatalog.DeclaredOp, []), CancellationToken.None)
            .ConfigureAwait(false);
        await handler.Returned.Task.WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => server.OpenOperations == 0).ConfigureAwait(false);

        Expect.That(
            string.Join(",", written) == nameof(FrameType.End),
            $"frames written: {string.Join(",", written)}"
        );
        Expect.That(Volatile.Read(ref writeFaults) == 0, $"write faults: {writeFaults}");
    }

    [Test]
    public async Task FailedRejudge403Write_OfARecordCreate_ResetsTheStream_AndIsNotReported()
    {
        var reports = 0;
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            onExceptionMapped: (_, _, _) => Interlocked.Increment(ref reports)
        );
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var create = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await hub.OpenEntered!.Task.WaitAsync(Wait).ConfigureAwait(false);

        // As in RecordCreateRejudgeTests: the admin channel's end shows the re-judge has passed the create.
        var admin = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.LiveCount == 2).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        var adminEnd = await harness.ReadStreamAsync(admin).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(adminEnd is { Type: FrameType.Problem }, $"got {adminEnd?.Type}");
        await WaitUntilAsync(() => harness.Server.OpenOperations == 1).ConfigureAwait(false);

        // The next operation write is the create's 403.
        hub.DenyRead = true;
        harness.FailFirstAcceptedOperationWrite = new IOException("transport write failed");
        hub.OpenGate.SetResult();

        await harness
            .WaitPeerResetAsync(create, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref reports) == 0, $"reports: {reports}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OpenRefusal_WhoseStopSendingMissesTheDeadline_IsNeitherResetNorReported()
    {
        var reports = 0;
        await using var harness = SessionHarness.StartReady(
            onExceptionMapped: (_, _, _) => Interlocked.Increment(ref reports)
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        harness.HoldNextStopSending = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HeldStopSendingEntered = entered;

        var stream = await harness.OpenOperationAsync("v1/unknown").ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var refusal = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refusal is { Type: FrameType.Problem }, $"got {refusal?.Type}");

        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds));

        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(harness.OperationResetCount == 0, $"resets: {harness.OperationResetCount}");
        Expect.That(Volatile.Read(ref reports) == 0, $"reports: {reports}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    private static async Task<IDuplexStream> OpenRecordAsync(SessionClient client, bool apply)
    {
        var stream = await client
            .OpenCallAsync(
                new Open(
                    MapperCatalog.RecordOp,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        if (apply)
        {
            // Drain the initial snapshot frame.
            _ = await stream
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var message = new ArrayBufferWriter<byte>();
            FrameCodec.Write(message, new SessionFrame(FrameType.Message, "{}"u8.ToArray()));
            await stream
                .WriteAsync(message.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return stream;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    private static async Task<Problem> RunSingleFaultAsync(
        IOpenTransportExceptionMapper? mapper,
        string path,
        Exception handlerFault,
        Action<CallContext, Exception, ExceptionMappingOutcome>? report = null
    )
    {
        var handler = new ThrowingHandler { Fault = handlerFault };
        var catalog = new MapperCatalog();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { ExceptionMapper = mapper, OnExceptionMapped = report },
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
            static (_, _) => new ValueTask<string?>("member")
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
        ) => ValueTask.FromException(Fault);
    }

    private sealed class ThrowingRecordHub : IRecordHub
    {
        private static readonly Guid RecordId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        internal Exception? ThrowOnOpen { get; set; }

        internal Exception? ThrowOnApply { get; set; }

        internal RecordApplyResult? Applied { get; set; }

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
                : new ValueTask<RecordApplyResult>(
                    Applied ?? RecordApplyResult.Snapshot("{}"u8.ToArray())
                );

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }

    private sealed class WritingHandler(bool catches) : IOperationHandler
    {
        internal TaskCompletionSource Returned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await operation
                    .WriteMessageAsync("{}"u8.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (catches)
            {
                // The shape of a generated dispatcher: the failure goes to the call.
                await operation
                    .WriteUnhandledExceptionAsync(ex, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Returned.TrySetResult();
            }
        }
    }

    private sealed class EndThenThrowHandler(int ending, Exception fault) : IOperationHandler
    {
        // 0: WriteEndAsync, then throw. 1: WriteEndAsync, then report through the call.
        // 2: END written on the stream itself, then throw.
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (ending == 2)
            {
                var end = new ArrayBufferWriter<byte>();
                FrameCodec.Write(end, SessionFrame.End);
                await operation
                    .Stream.WriteAsync(end.WrittenMemory, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            }

            if (ending == 1)
            {
                await operation
                    .WriteUnhandledExceptionAsync(fault, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            throw fault;
        }
    }

    private sealed class ResetThenWriteHandler : IOperationHandler
    {
        internal TaskCompletionSource<IDuplexStream> ClientStream { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Returned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal StreamResetCode? SeenReset { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var peer = await ClientStream.Task.ConfigureAwait(false);
            await peer.ResetAsync(StreamResetCode.Cancel, cancellationToken).ConfigureAwait(false);
            SeenReset = operation.Stream.PeerReset;
            try
            {
                await operation
                    .WriteMessageAsync("{}"u8.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                await operation
                    .WriteUnhandledExceptionAsync(ex, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Returned.TrySetResult();
            }
        }
    }

    private sealed class WriteEndOnlyHandler : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => operation.WriteEndAsync(cancellationToken);
    }

    private sealed class ResetThenThrowHandler(bool throughCall = false) : IOperationHandler
    {
        internal InvalidOperationException Fault { get; } = new("after-reset");

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.ResetAsync(StreamResetCode.InternalError, cancellationToken)
                .ConfigureAwait(false);
            if (throughCall)
            {
                await operation
                    .WriteUnhandledExceptionAsync(Fault, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            throw Fault;
        }
    }

    private sealed class WriteProblemOnlyHandler : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => operation.WriteProblemAsync(ProblemCodes.InternalError, cancellationToken);
    }

    private sealed class RethrowFirstWriteFaultHandler : IOperationHandler
    {
        internal Exception? First { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await operation
                    .WriteMessageAsync("{}"u8.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (IOException first)
            {
                First = first;
                try
                {
                    await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The point of the test: the second failure must not displace the first.
                }

                throw;
            }
        }
    }

    private sealed class CapturingReportThroughCallHandler : IOperationHandler
    {
        internal OperationCall? Operation { get; private set; }

        internal TaskCompletionSource Returned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            Operation = operation;
            try
            {
                await operation
                    .WriteUnhandledExceptionAsync(
                        new InvalidOperationException("boom"),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                Returned.TrySetResult();
            }
        }
    }

    // Each terminal write sends its frame and then fails, as a failed stop of the peer's sending does.
    private sealed class StopFaultTerminalStream : IDuplexStream, ITerminalStream
    {
        internal int Writes { get; private set; }

        public StreamResetCode? PeerReset => null;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            Writes++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            new(ReadOnlyMemory<byte>.Empty);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask WriteTerminalAsync(
            ReadOnlyMemory<byte> frame,
            Action? frameWritten,
            CancellationToken cancellationToken
        ) => WriteThenFail(frameWritten);

        public ValueTask WriteProblemTerminalAsync(
            ReadOnlyMemory<byte> frame,
            StreamResetCode stopSending,
            Action? frameWritten,
            CancellationToken cancellationToken
        ) => WriteThenFail(frameWritten);

        private ValueTask WriteThenFail(Action? frameWritten)
        {
            Writes++;
            frameWritten?.Invoke();
            return ValueTask.FromException(new IOException("stop sending failed"));
        }
    }

    private sealed class FailingMessageStream(
        IDuplexStream inner,
        Func<Exception>? fault,
        ConcurrentQueue<FrameType>? written,
        FrameType failFrame = FrameType.Message,
        FrameType? alsoFail = null,
        bool observeResets = false
    ) : IDuplexStream, IResetObservable
    {
        // With observeResets the session hears the peer's reset of the inner stream, as it does unwrapped.
        public event Action<StreamResetCode> ResetObserved
        {
            add
            {
                if (observeResets)
                {
                    ((IResetObservable)inner).ResetObserved += value;
                }
            }
            remove
            {
                if (observeResets)
                {
                    ((IResetObservable)inner).ResetObserved -= value;
                }
            }
        }

        private bool Fails(ReadOnlyMemory<byte> frame) =>
            frame.Span[0] == (byte)failFrame
            || (alsoFail is { } other && frame.Span[0] == (byte)other);

        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            written?.Enqueue((FrameType)frame.Span[0]);
            return fault is not null && Fails(frame)
                ? ValueTask.FromException(fault())
                : inner.WriteAsync(frame, cancellationToken);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private sealed class FailingMessageSession(
        IDuplexSession inner,
        Func<Exception>? fault,
        ConcurrentQueue<FrameType>? written = null,
        FrameType failFrame = FrameType.Message,
        FrameType? alsoFail = null,
        bool observeResets = false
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
                yield return new FailingMessageStream(
                    stream,
                    fault,
                    written,
                    failFrame,
                    alsoFail,
                    observeResets
                );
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
