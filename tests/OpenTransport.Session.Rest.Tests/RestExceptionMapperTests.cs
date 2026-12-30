using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestExceptionMapperTests
{
    [Test]
    public async Task ExplicitMapperOverridesDi_AndDiFallbackMapsUnaryStreamAndClientStream()
    {
        using var source = new ActivitySource("OpenTransport.RestExceptionMapperTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var diCalls = 0;
        var explicitCalls = 0;
        string? seenTraceId = null;
        CallContext? seenContext = null;

        var diMapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                Interlocked.Increment(ref diCalls);
                seenTraceId = Activity.Current?.TraceId.ToString();
                seenContext = ctx;
                return ex is InvalidOperationException
                        ? new ValueTask<Problem?>(
                            new Problem(
                                "conflict",
                                [],
                                409,
                                "conflict",
                                "https://app.example/problems/conflict"
                            )
                        )
                    : ex is TaskCanceledException
                        ? new ValueTask<Problem?>(
                            new Problem(
                                "timeout",
                                [],
                                503,
                                "unavailable",
                                "https://app.example/problems/unavailable"
                            )
                        )
                    : new ValueTask<Problem?>((Problem?)null);
            }
        );

        await using var diHost = await StartHostAsync(
                services => services.AddSingleton<IOpenTransportExceptionMapper>(diMapper),
                new RestHostOptions([], new RestValidator())
            )
            .ConfigureAwait(false);

        using (var activity = source.StartActivity("rest-map-test"))
        {
            var unary = await SendAsync(
                    diHost.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            var unaryProblem = RestHttp.ReadProblem(unary.Body);
            Expect.That(
                unary.Status == 409 && unaryProblem.Title == "conflict",
                $"unary: {unary.Status} {unaryProblem.Title}"
            );
            Expect.That(
                seenContext?.Transport == CallTransportKind.Rest
                    && seenContext.OperationKey == "v1/unary/throw"
                    && seenTraceId == activity?.TraceId.ToString(),
                "DI mapper observed CallContext and Activity.Current"
            );
        }

        // Spurious TaskCanceledException maps through DI mapper.
        var spurious = await SendAsync(
                diHost.Client,
                HttpMethod.Get,
                "/v1/unary/cancel",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            spurious.Status == 503 && RestHttp.ReadProblem(spurious.Body).Title == "unavailable",
            $"spurious cancel: {spurious.Status}"
        );

        // Server-stream BEFORE first item returns HTTP 409 Problem.
        var beforeFirst = await SendAsync(
                diHost.Client,
                HttpMethod.Post,
                "/v1/stream/before",
                "application/vnd.opentransport.json-frames"
            )
            .ConfigureAwait(false);
        Expect.That(
            beforeFirst.Status == 409 && RestHttp.ReadProblem(beforeFirst.Body).Title == "conflict",
            $"stream before: {beforeFirst.Status}"
        );

        // Server-stream AFTER first item writes a 409 PROBLEM frame.
        var afterFirst = await SendAsync(
                diHost.Client,
                HttpMethod.Post,
                "/v1/stream/after",
                "application/vnd.opentransport.json-frames"
            )
            .ConfigureAwait(false);
        Expect.That(afterFirst.Status == 200, $"stream after status {afterFirst.Status}");
        var problemFrame = ReadLastFrame(afterFirst.Body);
        Expect.That(problemFrame.Type == FrameType.Problem, "expected trailing PROBLEM frame");
        var frameReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            problemFrame.Payload.Span,
            out var streamProblem
        );
        Expect.That(
            frameReason == WireReason.None && streamProblem is { Status: 409, Title: "conflict" },
            $"stream after problem: {frameReason} {streamProblem?.Status}"
        );

        // Client-stream unhandled throw maps to declared 409.
        var clientStream = await SendFramesAsync(diHost.Client, "/v1/upload/throw")
            .ConfigureAwait(false);
        Expect.That(
            clientStream.Status == 409
                && RestHttp.ReadProblem(clientStream.Body).Title == "conflict",
            $"client stream: {clientStream.Status}"
        );

        // Explicit RestHostOptions.ExceptionMapper takes precedence over DI.
        var explicitMapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref explicitCalls);
                return new ValueTask<Problem?>(
                    new Problem(
                        "explicit",
                        [],
                        503,
                        "unavailable",
                        "https://app.example/problems/unavailable"
                    )
                );
            }
        );
        var diBefore = Volatile.Read(ref diCalls);
        await using var explicitHost = await StartHostAsync(
                services => services.AddSingleton<IOpenTransportExceptionMapper>(diMapper),
                new RestHostOptions([], new RestValidator()) { ExceptionMapper = explicitMapper }
            )
            .ConfigureAwait(false);
        var answer = await SendAsync(
                explicitHost.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            answer.Status == 503
                && Volatile.Read(ref explicitCalls) == 1
                && Volatile.Read(ref diCalls) == diBefore,
            "explicit mapper must take precedence over DI"
        );
    }

    [Test]
    public async Task Disallowed408UndeclaredReservedNullAndThrow_FailClosedTo500InternalError()
    {
        Problem?[] badReturns =
        [
            new Problem("timeout", [], 408, "request-timeout", "https://app.example/problems/408"),
            new Problem(
                "forged",
                [],
                503,
                "connection-lost",
                ProblemCodes.TypePrefix + "connection-lost"
            ),
            null,
        ];

        foreach (var candidate in badReturns)
        {
            await AssertBadReturnFailsClosedAsync(candidate).ConfigureAwait(false);
        }

        await using var undeclaredHost = await StartHostAsync(
                _ => { },
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) =>
                            new ValueTask<Problem?>(
                                new Problem(
                                    "conflict",
                                    [],
                                    409,
                                    "conflict",
                                    "https://app.example/problems/conflict"
                                )
                            )
                    ),
                }
            )
            .ConfigureAwait(false);
        var undeclared = await SendAsync(
                undeclaredHost.Client,
                HttpMethod.Get,
                "/v1/unary/undeclared",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            undeclared.Status == 500
                && RestHttp.ReadProblem(undeclared.Body)
                    is { Title: "internal-error", Detail: null },
            $"undeclared status: {undeclared.Status}"
        );

        await using var throwingHost = await StartHostAsync(
                _ => { },
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) =>
                            ValueTask.FromException<Problem?>(
                                new InvalidOperationException("secret")
                            )
                    ),
                }
            )
            .ConfigureAwait(false);
        var thrown = await SendAsync(
                throwingHost.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            thrown.Status == 500
                && RestHttp.ReadProblem(thrown.Body) is { Title: "internal-error", Detail: null },
            $"throwing mapper: {thrown.Status}"
        );
        await using var thrownDiHost = await StartHostAsync(
                services =>
                    services.AddScoped<IOpenTransportExceptionMapper>(_ =>
                        throw new InvalidOperationException("di-ctor-secret")
                    ),
                new RestHostOptions([], new RestValidator())
            )
            .ConfigureAwait(false);
        var thrownDi = await SendAsync(
                thrownDiHost.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            thrownDi.Status == 500
                && RestHttp.ReadProblem(thrownDi.Body) is { Title: "internal-error", Detail: null },
            $"throwing DI mapper factory: {thrownDi.Status}"
        );
    }

    [Test]
    public async Task RestFallbackLogging_CoversMissingMapperThrowingMapperPreHandler500s_AndWireEncodeForces500()
    {
        // (a) Unhandled exception with no mapper logs Error with operation key and answers 500.
        using var noMapperLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(noMapperLogs),
                    new RestHostOptions([], new RestValidator())
                )
                .ConfigureAwait(false)
        )
        {
            var res = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            Expect.That(res.Status == 500, $"no-mapper status: {res.Status}");
            Expect.That(
                noMapperLogs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
                "expected fallback Error log containing operation key when no mapper is registered"
            );
        }

        // (b) Working mapper emits no duplicate OpenTransport.Session.Rest fallback error log.
        using var mappedLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(mappedLogs),
                    new RestHostOptions([], new RestValidator())
                    {
                        ExceptionMapper = new ScriptableMapper(
                            (_, _, _) =>
                                new ValueTask<Problem?>(
                                    new Problem(
                                        "conflict",
                                        [],
                                        409,
                                        "conflict",
                                        "https://app.example/problems/conflict"
                                    )
                                )
                        ),
                    }
                )
                .ConfigureAwait(false)
        )
        {
            var res = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            Expect.That(res.Status == 409, $"mapped status: {res.Status}");
            Expect.That(
                !mappedLogs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
                "working mapper must not emit duplicate fallback Error log"
            );
        }

        // (c) Throwing mapper logs both mapper failure and original exception with operation key.
        using var throwingMapperLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(throwingMapperLogs),
                    new RestHostOptions([], new RestValidator())
                    {
                        ExceptionMapper = new ScriptableMapper(
                            (_, _, _) =>
                                ValueTask.FromException<Problem?>(
                                    new InvalidOperationException("mapper-boom")
                                )
                        ),
                    }
                )
                .ConfigureAwait(false)
        )
        {
            var res = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            Expect.That(res.Status == 500, $"throwing-mapper status: {res.Status}");
            var errors = throwingMapperLogs.Errors("OpenTransport.Session.Rest", "v1/unary/throw");
            Expect.That(
                errors.Count == 2,
                $"expected mapper + original error logs, got {errors.Count}"
            );
        }

        // (d) Pre-handler 500s (validator, authorizer, rate limiter) log operation key and never leak bearer token.
        const string secretToken = "secret-bearer-token-xyz";
        using var validatorLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(validatorLogs),
                    new RestHostOptions([], new ThrowingCredentialValidator())
                )
                .ConfigureAwait(false)
        )
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/unary/throw");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + secretToken);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await host.Client.SendAsync(req).ConfigureAwait(false);
            Expect.That((int)resp.StatusCode == 500, $"validator throw: {resp.StatusCode}");
            Expect.That(
                validatorLogs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
                "validator throw must log operation key"
            );
            Expect.That(
                !validatorLogs.ContainsText(secretToken),
                "validator throw log must not leak bearer token"
            );
        }

        using var authLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(authLogs),
                    new RestHostOptions(
                        [],
                        new RestValidator(),
                        authorizer: new ThrowingAuthorizer()
                    )
                )
                .ConfigureAwait(false)
        )
        {
            var res = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            Expect.That(res.Status == 500, $"authorizer throw: {res.Status}");
            Expect.That(
                authLogs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
                "authorizer throw must log operation key"
            );
        }

        using var rateLogs = new RecordingLoggerProvider();
        await using (
            var host = await StartHostAsync(
                    services => services.AddSingleton<ILoggerProvider>(rateLogs),
                    new RestHostOptions([], new RestValidator())
                    {
                        RateLimiter = new ThrowingRateLimiter(),
                    }
                )
                .ConfigureAwait(false)
        )
        {
            var res = await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/unary/throw",
                    "application/json"
                )
                .ConfigureAwait(false);
            Expect.That(res.Status == 500, $"rate limiter throw: {res.Status}");
            Expect.That(
                rateLogs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
                "rate limiter throw must log operation key"
            );
        }

        // (e) WireEncodeException from unary and server-stream (before and after first item) invokes mapper and forces 500.
        var seen = new List<(string Key, WireReason Reason)>();
        var encodeMapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                if (ex is WireEncodeException encodeEx)
                {
                    seen.Add((ctx.OperationKey, encodeEx.Reason));
                }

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

        var encodeBuilder = WebApplication.CreateBuilder();
        encodeBuilder.Services.AddOpenTransportRest();
        encodeBuilder.WebHost.UseTestServer(o => o.PreserveExecutionContext = true);
        encodeBuilder.Logging.ClearProviders();
        var encodeApp = encodeBuilder.Build();
        await using var encodeLifetime = encodeApp.ConfigureAwait(false);
        var encodeOptions = new RestHostOptions([], new RestValidator())
        {
            ExceptionMapper = encodeMapper,
        };
        encodeApp.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/encode/unary",
                new OperationDescriptor(
                    "v1/encode/unary",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (_, _) =>
                    ValueTask.FromException(new WireEncodeException(WireReason.NullNotAllowed))
            ),
            RestHost.Start(encodeOptions)
        );
        encodeApp.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/encode/before",
                new OperationDescriptor(
                    "v1/encode/before",
                    CallShape.ServerStream,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (invocation, ct) =>
                {
                    invocation.CompleteServerStream(EncodeFailBeforeFirstAsync(ct));
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(encodeOptions)
        );
        encodeApp.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/encode/after",
                new OperationDescriptor(
                    "v1/encode/after",
                    CallShape.ServerStream,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (invocation, ct) =>
                {
                    invocation.CompleteServerStream(
                        EncodeFailAfterFirstAsync(invocation.Codec, ct)
                    );
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(encodeOptions)
        );
        await encodeApp.StartAsync().ConfigureAwait(false);
        using var encodeClient = encodeApp.GetTestClient();

        var encUnary = await SendAsync(
                encodeClient,
                HttpMethod.Get,
                "/v1/encode/unary",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            encUnary.Status == 500
                && RestHttp.ReadProblem(encUnary.Body) is { Title: "internal-error", Detail: null },
            $"encode unary: {encUnary.Status}"
        );

        var encBefore = await SendAsync(
                encodeClient,
                HttpMethod.Post,
                "/v1/encode/before",
                "application/vnd.opentransport.json-frames"
            )
            .ConfigureAwait(false);
        Expect.That(
            encBefore.Status == 500
                && RestHttp.ReadProblem(encBefore.Body)
                    is { Title: "internal-error", Detail: null },
            $"encode before: {encBefore.Status}"
        );

        var encAfter = await SendAsync(
                encodeClient,
                HttpMethod.Post,
                "/v1/encode/after",
                "application/vnd.opentransport.json-frames"
            )
            .ConfigureAwait(false);
        Expect.That(encAfter.Status == 200, $"encode after status: {encAfter.Status}");
        var last = ReadLastFrame(encAfter.Body);
        Expect.That(last.Type == FrameType.Problem, $"encode after frame: {last.Type}");
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            last.Payload.Span,
            out var afterProblem
        );
        Expect.That(
            problemReason == WireReason.None
                && afterProblem is { Status: 500, Title: "internal-error", Detail: null },
            $"encode after problem: {afterProblem?.Status} {afterProblem?.Title}"
        );

        Expect.That(
            seen.Count == 3
                && seen[0] == ("v1/encode/unary", WireReason.NullNotAllowed)
                && seen[1] == ("v1/encode/before", WireReason.NullNotAllowed)
                && seen[2] == ("v1/encode/after", WireReason.NullNotAllowed),
            $"encode mapper calls: {seen.Count}"
        );
    }

    [Test]
    public async Task CollapsedMapperResult_LogsWarningWithOperationKey()
    {
        var disallowed = new Problem(
            null,
            [],
            408,
            "timeout",
            "https://app.example/problems/timeout"
        );
        using var logs = new RecordingLoggerProvider();
        await using var host = await StartHostAsync(
                services => services.AddSingleton<ILoggerProvider>(logs),
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) => new ValueTask<Problem?>(disallowed)
                    ),
                }
            )
            .ConfigureAwait(false);
        var res = await SendAsync(
                host.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(res.Status == 500, $"collapsed status: {res.Status}");
        Expect.That(
            logs.Count("OpenTransport.Session.Rest", LogLevel.Warning, "v1/unary/throw") == 1,
            "a disallowed non-null mapper result must log one Warning with the operation key"
        );

        using var logOnlyLogs = new RecordingLoggerProvider();
        await using var logOnlyHost = await StartHostAsync(
                services => services.AddSingleton<ILoggerProvider>(logOnlyLogs),
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) => new ValueTask<Problem?>((Problem?)null)
                    ),
                }
            )
            .ConfigureAwait(false);
        var logOnlyRes = await SendAsync(
                logOnlyHost.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(logOnlyRes.Status == 500, $"log-only status: {logOnlyRes.Status}");
        Expect.That(
            logOnlyLogs.Count("OpenTransport.Session.Rest", LogLevel.Warning, "v1/unary/throw")
                == 0,
            "a null (log-only) mapper result must not log a collapsed-result Warning"
        );
    }

    [Test]
    public async Task CredentialValidatorOwnTimeout_LogsAndAnswers500Problem()
    {
        using var logs = new RecordingLoggerProvider();
        await using var host = await StartHostAsync(
                services => services.AddSingleton<ILoggerProvider>(logs),
                new RestHostOptions([], new TimingOutCredentialValidator())
            )
            .ConfigureAwait(false);
        var res = await SendAsync(
                host.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        Expect.That(
            res.Status == 500
                && RestHttp.ReadProblem(res.Body) is { Title: "internal-error", Detail: null },
            $"validator timeout: {res.Status}"
        );
        Expect.That(
            logs.HasError("OpenTransport.Session.Rest", "v1/unary/throw"),
            "validator timeout must be logged"
        );
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MappedInternalErrorCopyIsSilent_AndAnOversizedProblemIsLogged(bool oversized)
    {
        var mapped = oversized
            ? new Problem(
                new string('x', 70_000),
                [],
                409,
                "conflict",
                "https://app.example/problems/conflict"
            )
            : ProblemCodes.Create(500, "internal-error");
        using var logs = new RecordingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/mapped/problem",
                new OperationDescriptor(
                    "v1/mapped/problem",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: oversized ? [409] : []
                ),
                (_, _) => ValueTask.FromException(new InvalidOperationException("boom"))
            ),
            RestHost.Start(
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new FixedMapper(mapped),
                }
            )
        );
        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var res = await SendAsync(client, HttpMethod.Get, "/v1/mapped/problem", "application/json")
            .ConfigureAwait(false);

        Expect.That(
            res.Status == 500
                && RestHttp.ReadProblem(res.Body) is { Title: "internal-error", Detail: null },
            $"status: {res.Status}"
        );
        var warnings = logs.Count(
            "OpenTransport.Session.Rest",
            LogLevel.Warning,
            "v1/mapped/problem"
        );
        Expect.That(warnings == (oversized ? 1 : 0), $"warnings: {warnings}");
    }

    private sealed class FixedMapper(Problem problem) : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        ) => new(problem);
    }

    [Test]
    [Arguments(2, 2, false)]
    [Arguments(1, 2, false)]
    [Arguments(1, 1, false)]
    [Arguments(1, 2, true)]
    public async Task FailedStreamWrite_LogsWarningWithOperationKey(
        int items,
        int failingWrite,
        bool throwAfterItems
    )
    {
        // Two items fail the second MESSAGE write; one item fails the END write or the first
        // MESSAGE; a throw after one item fails the PROBLEM write.
        var aborts = 0;
        using var logs = new RecordingLoggerProvider();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        app.Use(
            (context, next) =>
            {
                context.Features.Set<IHttpRequestLifetimeFeature>(
                    new CountingLifetimeFeature(
                        context.Features.GetRequiredFeature<IHttpRequestLifetimeFeature>(),
                        () => Interlocked.Increment(ref aborts)
                    )
                );
                context.Response.Body = new NthWriteFailsStream(
                    context.Response.Body,
                    failingWrite
                );
                return next(context);
            }
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/write/fail",
                new OperationDescriptor(
                    "v1/write/fail",
                    CallShape.ServerStream,
                    [],
                    ["member"],
                    problems: []
                ),
                (invocation, _) =>
                {
                    invocation.CompleteServerStream(
                        ItemsAsync(invocation.Codec, items, throwAfterItems)
                    );
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(new RestHostOptions([], new RestValidator()))
        );
        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        try
        {
            _ = await SendAsync(
                    client,
                    HttpMethod.Post,
                    "/v1/write/fail",
                    "application/vnd.opentransport.json-frames"
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // The server aborts the response, which the client may see as a failed read.
        }

        Expect.That(
            logs.Count("OpenTransport.Session.Rest", LogLevel.Warning, "v1/write/fail") == 1,
            "a failed stream write must be logged before the abort"
        );
        Expect.That(Volatile.Read(ref aborts) == 1, $"aborts: {aborts}");
    }

    private sealed class CountingLifetimeFeature(IHttpRequestLifetimeFeature inner, Action onAbort)
        : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => inner.RequestAborted;
            set => inner.RequestAborted = value;
        }

        public void Abort()
        {
            onAbort();
            inner.Abort();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThrowAfterCompletion_IsObserved_AndKeepsTheAnswer(bool problemException)
    {
        Exception fault = problemException
            ? new ProblemException(
                new Problem(null, [], 409, "explicit", "https://app.example/problems/explicit")
            )
            : new InvalidOperationException("after-completion");
        var seen = new List<Exception>();
        using var logs = new RecordingLoggerProvider();
        await using var host = await StartSingleAsync(
                new OperationDescriptor(
                    "v1/late/throw",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [409]
                ),
                (invocation, _) =>
                {
                    invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
                    return ValueTask.FromException(fault);
                },
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (ex, _, _) =>
                        {
                            seen.Add(ex);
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
                    ),
                },
                logs
            )
            .ConfigureAwait(false);

        var res = await SendAsync(host.Client, HttpMethod.Get, "/v1/late/throw", "application/json")
            .ConfigureAwait(false);

        Expect.That(
            res.Status == 200
                && res.Body.AsSpan().SequenceEqual(Wires.Tick(SessionCodecKind.Json, 1)),
            $"the completed answer stands: {res.Status}"
        );
        Expect.That(
            seen.Count == (problemException ? 0 : 1)
                && (problemException || ReferenceEquals(seen[0], fault)),
            $"mapper calls: {seen.Count}"
        );
        var errors = logs.Errors("OpenTransport.Session.Rest", "v1/late/throw");
        Expect.That(errors.Count == (problemException ? 1 : 0), $"errors: {errors.Count}");
        Expect.That(
            logs.Count("OpenTransport.Session.Rest", LogLevel.Warning, "v1/late/throw") == 0,
            "an unusable mapper return after completion must not log a collapse warning"
        );
    }

    [Test]
    public async Task MapperThatCancelsAfterCompletion_StillLeavesTheFaultLogged()
    {
        var fault = new InvalidOperationException("after-completion");
        using var logs = new RecordingLoggerProvider();
        _ = await CallWithAbortingMapperAsync("v1/late/cancel", fault, completeFirst: true, logs)
            .ConfigureAwait(false);

        var errors = logs.ErrorExceptions("OpenTransport.Session.Rest", "v1/late/cancel");
        Expect.That(
            errors.Count == 1 && ReferenceEquals(errors[0], fault),
            $"errors: {errors.Count}"
        );
    }

    [Test]
    public async Task MapperThatCancelsBeforeTheResponse_LogsTheFault_AndSendsNoProblem()
    {
        var fault = new InvalidOperationException("before-response");
        using var logs = new RecordingLoggerProvider();
        var answered = await CallWithAbortingMapperAsync(
                "v1/early/cancel",
                fault,
                completeFirst: false,
                logs
            )
            .ConfigureAwait(false);

        Expect.That(!answered, "an aborted request is sent no PROBLEM");
        var errors = logs.ErrorExceptions("OpenTransport.Session.Rest", "v1/early/cancel");
        Expect.That(
            errors.Count == 1 && ReferenceEquals(errors[0], fault),
            $"errors: {errors.Count}"
        );
    }

    // One call whose handler throws and whose mapper aborts the request and then gives up on the
    // cancelled token. True when the client got a response.
    private static async Task<bool> CallWithAbortingMapperAsync(
        string key,
        Exception fault,
        bool completeFirst,
        RecordingLoggerProvider logs
    )
    {
        HttpContext? current = null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        app.Use(
            async (context, next) =>
            {
                current = context;
                try
                {
                    await next(context).ConfigureAwait(false);
                }
                finally
                {
                    finished.TrySetResult();
                }
            }
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                key,
                new OperationDescriptor(key, CallShape.Unary, [], ["member"], problems: []),
                (invocation, _) =>
                {
                    if (completeFirst)
                    {
                        invocation.CompleteUnary(Wires.Tick(invocation.Codec, 1));
                    }

                    return ValueTask.FromException(fault);
                }
            ),
            RestHost.Start(
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        async (_, _, token) =>
                        {
                            current!.Abort();
                            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                            return null;
                        }
                    ),
                }
            )
        );
        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/" + key);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        var answered = false;
        try
        {
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            answered = true;
        }
        catch (Exception ex)
            when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // The server aborted the request.
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return answered;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task InvalidInvocationCompletion_LogsEventSixWithOperationKey(bool clientStream)
    {
        // A client stream completed with a server stream, and a handler that completed nothing.
        using var logs = new RecordingLoggerProvider();
        await using var host = await StartSingleAsync(
                new OperationDescriptor(
                    "v1/invalid/completion",
                    clientStream ? CallShape.ClientStream : CallShape.Unary,
                    [],
                    ["member"],
                    problems: []
                ),
                (invocation, _) =>
                {
                    if (clientStream)
                    {
                        invocation.CompleteServerStream(ItemsAsync(invocation.Codec, 1, false));
                    }

                    return ValueTask.CompletedTask;
                },
                new RestHostOptions([], new RestValidator()),
                logs,
                clientStream ? "POST" : "GET"
            )
            .ConfigureAwait(false);

        var res = clientStream
            ? await SendFramesAsync(host.Client, "/v1/invalid/completion").ConfigureAwait(false)
            : await SendAsync(
                    host.Client,
                    HttpMethod.Get,
                    "/v1/invalid/completion",
                    "application/json"
                )
                .ConfigureAwait(false);

        Expect.That(res.Status == 500, $"status: {res.Status}");
        var events = logs.Events("OpenTransport.Session.Rest", "v1/invalid/completion");
        Expect.That(events.Count == 1 && events[0] == 6, $"events: {string.Join(",", events)}");
    }

    [Test]
    public async Task CallerCancellation_NeverReachesTheMapper()
    {
        var mapperCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        await using var lifetime = app.ConfigureAwait(false);
        app.Use(
            async (context, next) =>
            {
                try
                {
                    await next(context).ConfigureAwait(false);
                }
                finally
                {
                    finished.TrySetResult();
                }
            }
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/caller/cancel",
                new OperationDescriptor(
                    "v1/caller/cancel",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: []
                ),
                async (_, ct) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
            ),
            RestHost.Start(
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) =>
                        {
                            Interlocked.Increment(ref mapperCalls);
                            return new ValueTask<Problem?>((Problem?)null);
                        }
                    ),
                }
            )
        );
        await app.StartAsync().ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();

        async Task SendUntilCanceledAsync()
        {
            using var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/caller/cancel");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            try
            {
                using var response = await client
                    .SendAsync(request, cancel.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The caller gave the request up.
            }
        }

        var sending = SendUntilCanceledAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        finally
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            await sending.ConfigureAwait(false);
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
    }

    [Test]
    public async Task HandlerProblemException_BypassesTheMapper()
    {
        var mapperCalls = 0;
        await using var host = await StartSingleAsync(
                new OperationDescriptor(
                    "v1/explicit/problem",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (_, _) =>
                    ValueTask.FromException(
                        new ProblemException(
                            new Problem(
                                null,
                                [],
                                409,
                                "explicit",
                                "https://app.example/problems/explicit"
                            )
                        )
                    ),
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) =>
                        {
                            Interlocked.Increment(ref mapperCalls);
                            return new ValueTask<Problem?>((Problem?)null);
                        }
                    ),
                }
            )
            .ConfigureAwait(false);

        var res = await SendAsync(
                host.Client,
                HttpMethod.Get,
                "/v1/explicit/problem",
                "application/json"
            )
            .ConfigureAwait(false);

        Expect.That(
            res.Status == 409 && RestHttp.ReadProblem(res.Body).Title == "explicit",
            $"status: {res.Status}"
        );
        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
    }

    private static async Task<HostFixture> StartSingleAsync(
        OperationDescriptor descriptor,
        RestInvoke invoke,
        RestHostOptions options,
        ILoggerProvider? logs = null,
        string method = "GET"
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        var app = builder.Build();
        app.MapOpenTransportRest(
            new RestOperation(method, descriptor.Key, descriptor, invoke),
            RestHost.Start(options)
        );
        await app.StartAsync().ConfigureAwait(false);
        return new HostFixture(app, app.GetTestClient());
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ItemsAsync(
        SessionCodecKind codec,
        int count,
        bool throwAfterItems
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        for (var i = 1; i <= count; i++)
        {
            yield return Wires.Tick(codec, i);
        }

        if (throwAfterItems)
        {
            throw new InvalidOperationException("after-items");
        }
    }

    private sealed class NthWriteFailsStream(Stream inner, int failingWrite) : Stream
    {
        private int _writes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) =>
            Interlocked.Increment(ref _writes) == failingWrite
                ? ValueTask.FromException(new IOException("response write failed"))
                : inner.WriteAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            inner.FlushAsync(cancellationToken);

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class TimingOutCredentialValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromException<CredentialValidation>(
                new TaskCanceledException("key-fetch timeout")
            );
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> EncodeFailBeforeFirstAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            yield break;
        }

        throw new WireEncodeException(WireReason.NullNotAllowed);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> EncodeFailAfterFirstAsync(
        SessionCodecKind codec,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
        throw new WireEncodeException(WireReason.NullNotAllowed);
    }

    private sealed class ThrowingCredentialValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            // A parser exception can carry the raw token in its message.
            ValueTask.FromException<CredentialValidation>(
                new InvalidOperationException($"val:{token}")
            );
    }

    private sealed class ThrowingAuthorizer : IOpenTransportAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        ) => ValueTask.FromException<bool>(new InvalidOperationException("auth"));
    }

    private sealed class ThrowingRateLimiter : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromException<bool>(new InvalidOperationException("rate"));
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly object _gate = new();
        private readonly List<(
            string Category,
            LogLevel Level,
            string Message,
            Exception? Ex,
            int EventId
        )> _entries = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

        public void Dispose() { }

        internal bool HasError(string category, string expectedKey) =>
            Errors(category, expectedKey).Count > 0;

        internal List<string> Errors(string category, string expectedKey)
        {
            lock (_gate)
            {
                var found = new List<string>();
                foreach (var entry in _entries)
                {
                    if (
                        entry.Level == LogLevel.Error
                        && string.Equals(entry.Category, category, StringComparison.Ordinal)
                        && entry.Message.Contains(expectedKey, StringComparison.Ordinal)
                    )
                    {
                        found.Add(entry.Message);
                    }
                }

                return found;
            }
        }

        internal List<Exception?> ErrorExceptions(string category, string expectedKey)
        {
            lock (_gate)
            {
                return _entries
                    .FindAll(entry =>
                        entry.Level == LogLevel.Error
                        && string.Equals(entry.Category, category, StringComparison.Ordinal)
                        && entry.Message.Contains(expectedKey, StringComparison.Ordinal)
                    )
                    .ConvertAll(entry => entry.Ex);
            }
        }

        internal int Count(string category, LogLevel level, string expectedKey)
        {
            lock (_gate)
            {
                return _entries
                    .FindAll(entry =>
                        entry.Level == level
                        && string.Equals(entry.Category, category, StringComparison.Ordinal)
                        && entry.Message.Contains(expectedKey, StringComparison.Ordinal)
                    )
                    .Count;
            }
        }

        internal List<int> Events(string category, string expectedKey)
        {
            lock (_gate)
            {
                return _entries
                    .FindAll(entry =>
                        string.Equals(entry.Category, category, StringComparison.Ordinal)
                        && entry.Message.Contains(expectedKey, StringComparison.Ordinal)
                    )
                    .ConvertAll(entry => entry.EventId);
            }
        }

        internal bool ContainsText(string value)
        {
            lock (_gate)
            {
                foreach (var entry in _entries)
                {
                    if (
                        entry.Message.Contains(value, StringComparison.Ordinal)
                        || entry.Ex?.ToString().Contains(value, StringComparison.Ordinal) == true
                    )
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private void Record(
            string category,
            LogLevel level,
            string message,
            Exception? exception,
            int eventId
        )
        {
            lock (_gate)
            {
                _entries.Add((category, level, message, exception, eventId));
            }
        }

        private sealed class RecordingLogger(RecordingLoggerProvider owner, string category)
            : ILogger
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
            ) =>
                owner.Record(
                    category,
                    logLevel,
                    formatter(state, exception),
                    exception,
                    eventId.Id
                );
        }
    }

    private static async Task AssertBadReturnFailsClosedAsync(Problem? candidate)
    {
        await using var host = await StartHostAsync(
                _ => { },
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper(
                        (_, _, _) => new ValueTask<Problem?>(candidate)
                    ),
                }
            )
            .ConfigureAwait(false);
        var answer = await SendAsync(
                host.Client,
                HttpMethod.Get,
                "/v1/unary/throw",
                "application/json"
            )
            .ConfigureAwait(false);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(
            answer.Status == 500 && problem.Title == "internal-error" && problem.Detail is null,
            $"expected 500 internal-error, got {answer.Status} {problem.Title}"
        );
    }

    private static async Task<HostFixture> StartHostAsync(
        Action<IServiceCollection> configureServices,
        RestHostOptions options
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer(o => o.PreserveExecutionContext = true);
        builder.Logging.ClearProviders();
        configureServices(builder.Services);
        var app = builder.Build();
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/unary/throw",
                new OperationDescriptor(
                    "v1/unary/throw",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [409, 503]
                ),
                static (_, _) =>
                    ValueTask.FromException(new InvalidOperationException("secret-boom"))
            ),
            RestHost.Start(options)
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/unary/cancel",
                new OperationDescriptor(
                    "v1/unary/cancel",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [503]
                ),
                static (_, _) => ValueTask.FromException(new TaskCanceledException("index-wait"))
            ),
            RestHost.Start(options)
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/unary/undeclared",
                new OperationDescriptor(
                    "v1/unary/undeclared",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: []
                ),
                static (_, _) => ValueTask.FromException(new InvalidOperationException("boom"))
            ),
            RestHost.Start(options)
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/stream/before",
                new OperationDescriptor(
                    "v1/stream/before",
                    CallShape.ServerStream,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (invocation, ct) =>
                {
                    invocation.CompleteServerStream(ThrowBeforeFirstAsync(ct));
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(options)
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/stream/after",
                new OperationDescriptor(
                    "v1/stream/after",
                    CallShape.ServerStream,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (invocation, ct) =>
                {
                    invocation.CompleteServerStream(ThrowAfterFirstAsync(invocation.Codec, ct));
                    return ValueTask.CompletedTask;
                }
            ),
            RestHost.Start(options)
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/upload/throw",
                new OperationDescriptor(
                    "v1/upload/throw",
                    CallShape.ClientStream,
                    [],
                    ["member"],
                    problems: [409]
                ),
                static (_, _) => ValueTask.FromException(new InvalidOperationException("upload"))
            ),
            RestHost.Start(options)
        );
        await app.StartAsync().ConfigureAwait(false);
        return new HostFixture(app, app.GetTestClient());
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ThrowBeforeFirstAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            yield break;
        }

        throw new InvalidOperationException("before-first");
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ThrowAfterFirstAsync(
        SessionCodecKind codec,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
        throw new InvalidOperationException("after-first");
    }

    private static async Task<RestAnswer> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string accept
    )
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (method == HttpMethod.Post)
        {
            var content = new ByteArrayContent([]);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            request.Content = content;
        }

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        return new RestAnswer(
            (int)response.StatusCode,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            bytes
        );
    }

    private static async Task<RestAnswer> SendFramesAsync(HttpClient client, string path)
    {
        var writer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(writer, SessionFrame.End);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        var content = new ByteArrayContent(writer.WrittenMemory.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.opentransport.json-frames"
        );
        request.Content = content;
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        return new RestAnswer(
            (int)response.StatusCode,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            bytes
        );
    }

    private static SessionFrame ReadLastFrame(byte[] bytes)
    {
        var offset = 0;
        SessionFrame? last = null;
        while (offset < bytes.Length)
        {
            var reason = FrameCodec.TryRead(
                bytes.AsSpan(offset),
                SessionTransportKind.WebSocket,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(reason == FrameReason.None && frame is not null, "frame reason " + reason);
            last = frame;
            offset += consumed;
        }

        return last ?? throw new InvalidOperationException("No frames written.");
    }

    private sealed class HostFixture(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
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
