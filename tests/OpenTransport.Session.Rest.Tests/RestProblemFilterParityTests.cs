using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// Parity and security regression tests for handler problem filtering across REST unary,
/// REST server-stream before the first item, REST server-stream after the first item,
/// REST client-stream, and <see cref="RestInvocation.CompleteProtocolProblem"/>
/// (OT-SES-410, OT-SES-411, OT-SES-412).
/// </summary>
internal sealed class RestProblemFilterParityTests
{
    private const string TokenProviderFailedType =
        "https://opentransport.dev/problems/token-provider-failed";

    private const string ConnectionLostType = "https://opentransport.dev/problems/connection-lost";

    private sealed class FilterHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _disposed;

        internal Problem? NextProblem { get; set; }

        /// <summary>Thrown by the stream routes in place of <see cref="NextProblem"/> when set.</summary>
        internal Exception? NextException { get; set; }

        internal HttpClient Client { get; }

        private FilterHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        internal static async Task<FilterHost> StartAsync(int[] problems)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddOpenTransportRest();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var options = new RestHostOptions(["https://app.example"], new RestValidator());
            FilterHost? holder = null;

            app.MapOpenTransportRest(
                new RestOperation(
                    "GET",
                    "v1/filter/unary",
                    new OperationDescriptor(
                        "v1/filter/unary",
                        CallShape.Unary,
                        [],
                        ["member"],
                        problems: problems
                    ),
                    (_, _) => throw new ProblemException(holder!.NextProblem!)
                ),
                RestHost.Start(options)
            );

            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    "v1/filter/stream-before",
                    new OperationDescriptor(
                        "v1/filter/stream-before",
                        CallShape.ServerStream,
                        [],
                        ["member"],
                        problems: problems
                    ),
                    (invocation, _) =>
                    {
                        invocation.CompleteServerStream(ThrowBeforeFirstAsync(holder!));
                        return ValueTask.CompletedTask;
                    }
                ),
                RestHost.Start(options)
            );

            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    "v1/filter/stream-after",
                    new OperationDescriptor(
                        "v1/filter/stream-after",
                        CallShape.ServerStream,
                        [],
                        ["member"],
                        problems: problems
                    ),
                    (invocation, _) =>
                    {
                        invocation.CompleteServerStream(
                            ThrowAfterFirstAsync(invocation.Codec, holder!)
                        );
                        return ValueTask.CompletedTask;
                    }
                ),
                RestHost.Start(options)
            );

            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    "v1/filter/stream-broken",
                    new OperationDescriptor(
                        "v1/filter/stream-broken",
                        CallShape.ServerStream,
                        [],
                        ["member"],
                        problems: problems
                    ),
                    (invocation, _) =>
                    {
                        invocation.CompleteServerStream(new ThrowingEnumerable(holder!));
                        return ValueTask.CompletedTask;
                    }
                ),
                RestHost.Start(options)
            );

            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    "v1/filter/client-stream",
                    new OperationDescriptor(
                        "v1/filter/client-stream",
                        CallShape.ClientStream,
                        [],
                        ["member"],
                        problems: problems
                    ),
                    async (invocation, cancellation) =>
                    {
                        await foreach (
                            var _ in invocation
                                .RequestFrames.WithCancellation(cancellation)
                                .ConfigureAwait(false)
                        )
                        {
                            throw new ProblemException(holder!.NextProblem!);
                        }
                    }
                ),
                RestHost.Start(options)
            );

            app.MapOpenTransportRest(
                new RestOperation(
                    "GET",
                    "v1/filter/protocol",
                    new OperationDescriptor(
                        "v1/filter/protocol",
                        CallShape.Unary,
                        [],
                        ["member"],
                        problems: []
                    ),
                    (invocation, _) =>
                    {
                        invocation.CompleteProtocolProblem(holder!.NextProblem!);
                        return ValueTask.CompletedTask;
                    }
                ),
                RestHost.Start(options)
            );

            await app.StartAsync().ConfigureAwait(false);
            holder = new FilterHost(app, app.GetTestClient());
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Client.Dispose();
            await _app.DisposeAsync().ConfigureAwait(false);
        }

        private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ThrowBeforeFirstAsync(
            FilterHost host
        )
        {
            await Task.CompletedTask.ConfigureAwait(false);
            if (host.NextException is not null || host.NextProblem is not null)
            {
                throw host.NextException ?? new ProblemException(host.NextProblem!);
            }

            yield break;
        }

        private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ThrowAfterFirstAsync(
            SessionCodecKind codec,
            FilterHost host
        )
        {
            yield return Wires.Tick(codec, 1);
            await Task.CompletedTask.ConfigureAwait(false);
            throw host.NextException ?? new ProblemException(host.NextProblem!);
        }

        private sealed class ThrowingEnumerable(FilterHost host)
            : IAsyncEnumerable<ReadOnlyMemory<byte>>
        {
            public IAsyncEnumerator<ReadOnlyMemory<byte>> GetAsyncEnumerator(
                CancellationToken cancellationToken = default
            ) => throw host.NextException ?? new ProblemException(host.NextProblem!);
        }
    }

    private sealed class CancelingValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) => throw new TaskCanceledException();
    }

    [Test]
    [Arguments("stream-before")]
    [Arguments("stream-after")]
    [Arguments("stream-broken")]
    public async Task HandlerCancellationWithoutAbortBecomes500InternalError(string mode)
    {
        await using var host = await FilterHost.StartAsync([404]).ConfigureAwait(false);

        host.NextException = new OperationCanceledException();
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));

        host.NextException = new TaskCanceledException();
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));
    }

    [Test]
    public async Task ThrowingGetAsyncEnumeratorIsFilteredLikeTheFirstItem()
    {
        await using var host = await FilterHost.StartAsync([404]).ConfigureAwait(false);

        host.NextProblem = new Problem(
            null,
            [],
            404,
            "No such item",
            "https://app.example/problems/no-such-item"
        );
        var listed = await InvokeAndReadProblemAsync(host, "stream-broken").ConfigureAwait(false);
        Expect.That(listed.Status == 404, $"status {listed.Status}");

        host.NextException = new InvalidOperationException("broken");
        AssertInternalError(
            await InvokeAndReadProblemAsync(host, "stream-broken").ConfigureAwait(false)
        );
    }

    [Test]
    public async Task ValidatorCancellationWithoutAbortBecomes500InternalError()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/filter/unary",
                new OperationDescriptor("v1/filter/unary", CallShape.Unary, [], ["member"]),
                (_, _) => ValueTask.CompletedTask
            ),
            RestHost.Start(new RestHostOptions(["https://app.example"], new CancelingValidator()))
        );
        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        AssertInternalError(
            await SendUnaryProblemAsync(client, "/v1/filter/unary").ConfigureAwait(false)
        );
    }

    [Test]
    [Arguments("unary", true)]
    [Arguments("unary", false)]
    [Arguments("stream-before", true)]
    [Arguments("stream-before", false)]
    [Arguments("stream-after", true)]
    [Arguments("stream-after", false)]
    public async Task OversizedOrUnencodableDeclaredProblemBecomes500InternalError(
        string mode,
        bool oversized
    )
    {
        await using var host = await FilterHost.StartAsync([404]).ConfigureAwait(false);
        host.NextProblem = new Problem(
            oversized ? new string('x', SessionLimits.ProblemPayload) : "\ud800",
            [],
            404,
            "unsendable",
            "https://app.example/problems/unsendable"
        );

        // The reader of the answer also checks that the HTTP status is the status of the problem sent.
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));
    }

    [Test]
    [Arguments("unary")]
    [Arguments("stream-before")]
    [Arguments("stream-after")]
    [Arguments("client-stream")]
    public async Task ListedApplicationProblemPassesIdentically(string mode)
    {
        await using var host = await FilterHost.StartAsync([404, 503]).ConfigureAwait(false);
        host.NextProblem = new Problem(
            "missing",
            [],
            404,
            "No such item",
            "https://app.example/problems/no-such-item"
        );

        var actual = await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false);
        Expect.That(actual.Status == 404, $"status {actual.Status}");
        Expect.That(actual.Title == "No such item", actual.Title);
        Expect.That(actual.Type == "https://app.example/problems/no-such-item", actual.Type);
        Expect.That(actual.Detail == "missing", actual.Detail ?? "<null>");
    }

    [Test]
    [Arguments("unary")]
    [Arguments("stream-before")]
    [Arguments("stream-after")]
    [Arguments("client-stream")]
    public async Task UnlistedStatusBecomes500InternalError(string mode)
    {
        await using var host = await FilterHost.StartAsync([404]).ConfigureAwait(false);
        host.NextProblem = new Problem(
            null,
            [],
            409,
            "Conflict",
            "https://app.example/problems/conflict"
        );

        var actual = await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false);
        AssertInternalError(actual);
    }

    [Test]
    [Arguments("unary")]
    [Arguments("stream-before")]
    [Arguments("stream-after")]
    [Arguments("client-stream")]
    public async Task UnlistedProtocolTableAndForgedTypesBecome500InternalError(string mode)
    {
        await using var host = await FilterHost.StartAsync([409]).ConfigureAwait(false);

        host.NextProblem = ProblemCodes.RecordNotFound;
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));

        host.NextProblem = ProblemCodes.Forbidden;
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));

        host.NextProblem = new Problem(
            null,
            [],
            404,
            "anything",
            ProblemCodes.TypePrefix + "anything"
        );
        AssertInternalError(await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false));
    }

    [Test]
    [Arguments("unary", TokenProviderFailedType, "token-provider-failed")]
    [Arguments("unary", ConnectionLostType, "connection-lost")]
    [Arguments("stream-before", TokenProviderFailedType, "token-provider-failed")]
    [Arguments("stream-before", ConnectionLostType, "connection-lost")]
    [Arguments("stream-after", TokenProviderFailedType, "token-provider-failed")]
    [Arguments("stream-after", ConnectionLostType, "connection-lost")]
    [Arguments("client-stream", TokenProviderFailedType, "token-provider-failed")]
    [Arguments("client-stream", ConnectionLostType, "connection-lost")]
    public async Task ReservedLocalTypesBecome500EvenWhen503IsListed(
        string mode,
        string type,
        string title
    )
    {
        await using var host = await FilterHost.StartAsync([404, 503]).ConfigureAwait(false);
        host.NextProblem = new Problem(null, [], 503, title, type);

        var actual = await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false);
        AssertInternalError(actual);
    }

    [Test]
    [Arguments("unary")]
    [Arguments("stream-before")]
    [Arguments("stream-after")]
    [Arguments("client-stream")]
    public async Task StatusOutsideOtSes401Becomes500EvenWhenListed(string mode)
    {
        await using var host = await FilterHost.StartAsync([404, 418]).ConfigureAwait(false);
        host.NextProblem = new Problem(
            null,
            [],
            418,
            "teapot",
            "https://app.example/problems/teapot"
        );

        var actual = await InvokeAndReadProblemAsync(host, mode).ConfigureAwait(false);
        AssertInternalError(actual);
    }

    [Test]
    public async Task CompleteProtocolProblemAllowsExactSection62AndRejectsForgedOrLocal()
    {
        await using var host = await FilterHost.StartAsync([]).ConfigureAwait(false);

        host.NextProblem = ProblemCodes.Create(400, "invalid-data", "range");
        var invalidData = await SendUnaryProblemAsync(host.Client, "/v1/filter/protocol")
            .ConfigureAwait(false);
        Expect.That(invalidData.Status == 400, $"status {invalidData.Status}");
        Expect.That(invalidData.Title == "invalid-data", invalidData.Title);

        host.NextProblem = ProblemCodes.Create(
            422,
            "validation",
            errors: [new ProblemError("bad", "/name")]
        );
        var validation = await SendUnaryProblemAsync(host.Client, "/v1/filter/protocol")
            .ConfigureAwait(false);
        Expect.That(validation.Status == 422, $"status {validation.Status}");
        Expect.That(validation.Title == "validation", validation.Title);
        Expect.That(validation.Errors.Count == 1, "validation errors");

        host.NextProblem = new Problem(
            null,
            [],
            409,
            "anything",
            ProblemCodes.TypePrefix + "anything"
        );
        AssertInternalError(
            await SendUnaryProblemAsync(host.Client, "/v1/filter/protocol").ConfigureAwait(false)
        );

        host.NextProblem = new Problem(
            null,
            [],
            409,
            "invalid-data",
            ProblemCodes.TypePrefix + "invalid-data"
        );
        AssertInternalError(
            await SendUnaryProblemAsync(host.Client, "/v1/filter/protocol").ConfigureAwait(false)
        );

        host.NextProblem = new Problem(
            null,
            [],
            503,
            "token-provider-failed",
            TokenProviderFailedType
        );
        AssertInternalError(
            await SendUnaryProblemAsync(host.Client, "/v1/filter/protocol").ConfigureAwait(false)
        );
    }

    private static async Task<Problem> InvokeAndReadProblemAsync(FilterHost host, string mode)
    {
        if (mode == "unary")
        {
            return await SendUnaryProblemAsync(host.Client, "/v1/filter/unary")
                .ConfigureAwait(false);
        }

        if (mode == "client-stream")
        {
            var framed = new ArrayBufferWriter<byte>();
            FrameCodec.Write(
                framed,
                new SessionFrame(FrameType.Message, Wires.Tick(SessionCodecKind.Json, 1))
            );
            FrameCodec.Write(framed, SessionFrame.End);
            var clientStreamAnswer = await RestHttp
                .SendAsync(
                    host.Client,
                    "POST",
                    "/v1/filter/client-stream",
                    "member",
                    new Dictionary<string, string>
                    {
                        ["content-type"] = "application/vnd.opentransport.json-frames",
                        ["accept"] = "application/json",
                    },
                    framed.WrittenMemory.ToArray()
                )
                .ConfigureAwait(false);
            var clientStreamProblem = RestHttp.ReadProblem(clientStreamAnswer.Body);
            Expect.That(
                clientStreamAnswer.Status == clientStreamProblem.Status,
                $"HTTP status {clientStreamAnswer.Status} != problem {clientStreamProblem.Status}"
            );
            return clientStreamProblem;
        }

        var path = "/v1/filter/" + mode;
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                path,
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/vnd.opentransport.json-frames",
                },
                Wires.Empty(SessionCodecKind.Json)
            )
            .ConfigureAwait(false);

        if (mode is "stream-before" or "stream-broken")
        {
            var problem = RestHttp.ReadProblem(answer.Body);
            Expect.That(
                answer.Status == problem.Status,
                $"HTTP status {answer.Status} != problem {problem.Status}"
            );
            return problem;
        }

        Expect.That(answer.Status == 200, $"stream-after HTTP status {answer.Status}");
        var frames = ReadFrames(answer.Body);
        Expect.That(frames.Count == 2, $"expected 2 frames, got {frames.Count}");
        Expect.That(frames[0].Type == FrameType.Message, $"frame 0 {frames[0].Type}");
        Expect.That(frames[1].Type == FrameType.Problem, $"frame 1 {frames[1].Type}");
        return RestHttp.ReadProblem(frames[1].Payload.ToArray());
    }

    private static async Task<Problem> SendUnaryProblemAsync(HttpClient client, string path)
    {
        var answer = await RestHttp
            .SendAsync(
                client,
                "GET",
                path,
                "member",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(
            answer.Status == problem.Status,
            $"HTTP status {answer.Status} != problem {problem.Status}"
        );
        return problem;
    }

    private static List<SessionFrame> ReadFrames(byte[] body)
    {
        var frames = new List<SessionFrame>();
        var remaining = body.AsSpan();
        while (remaining.Length > 0)
        {
            var reason = FrameCodec.TryRead(
                remaining,
                SessionTransportKind.WebSocket,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(reason == FrameReason.None && frame is not null, $"frame {reason}");
            frames.Add(frame!);
            remaining = remaining[consumed..];
        }

        return frames;
    }

    private static void AssertInternalError(Problem problem)
    {
        Expect.That(problem.Status == 500, $"expected 500, got {problem.Status}");
        Expect.That(
            problem.Title == "internal-error",
            $"expected internal-error, got {problem.Title}"
        );
        Expect.That(
            problem.Type == ProblemCodes.TypePrefix + "internal-error",
            $"expected internal-error type, got {problem.Type}"
        );
        Expect.That(problem.Detail is null, $"expected null detail, got {problem.Detail}");
    }
}
