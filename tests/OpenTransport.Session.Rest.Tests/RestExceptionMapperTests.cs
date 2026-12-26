using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
            beforeFirst.Status == 409
                && RestHttp.ReadProblem(beforeFirst.Body).Title == "conflict",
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
            frameReason == WireReason.None
                && streamProblem is { Status: 409, Title: "conflict" },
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
            await using var host = await StartHostAsync(
                    _ => { },
                    new RestHostOptions([], new RestValidator())
                    {
                        ExceptionMapper = new ScriptableMapper((_, _, _) =>
                            new ValueTask<Problem?>(candidate)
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
                answer.Status == 500
                    && problem.Title == "internal-error"
                    && problem.Detail is null,
                $"expected 500 internal-error, got {answer.Status} {problem.Title}"
            );
        }

        await using var undeclaredHost = await StartHostAsync(
                _ => { },
                new RestHostOptions([], new RestValidator())
                {
                    ExceptionMapper = new ScriptableMapper((_, _, _) =>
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
                    ExceptionMapper = new ScriptableMapper((_, _, _) =>
                        ValueTask.FromException<Problem?>(new InvalidOperationException("secret"))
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
                && RestHttp.ReadProblem(thrownDi.Body)
                    is { Title: "internal-error", Detail: null },
            $"throwing DI mapper factory: {thrownDi.Status}"
        );
    }

    private static async Task<HostFixture> StartHostAsync(
        Action<IServiceCollection> configureServices,
        RestHostOptions options
    )
    {
        var builder = WebApplication.CreateBuilder();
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
            options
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
            options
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
            options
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
                static (invocation, _) =>
                {
                    invocation.CompleteServerStream(ThrowBeforeFirstAsync());
                    return ValueTask.CompletedTask;
                }
            ),
            options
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
                static (invocation, _) =>
                {
                    invocation.CompleteServerStream(ThrowAfterFirstAsync(invocation.Codec));
                    return ValueTask.CompletedTask;
                }
            ),
            options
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
            options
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
