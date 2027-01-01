// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed partial class RestFileScenarioTests
{
    private static readonly DateTimeOffset ExpiryStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ExpiryPatience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FiveSeconds = TimeSpan.FromSeconds(5);

    // The scenarios that need RestHost's clock and revocation (OT-SES-822 to 824, 225, 834). Each runs in process:
    // a held exchange stands in for a peer that does not read, and the manual clock is the scenario's own.
    [Test]
    [Arguments("refresh.json", "rest-file-download-aborted-at-expiry")]
    [Arguments("refresh.json", "rest-file-download-aborted-at-the-capped-expiry")]
    [Arguments("refresh.json", "rest-file-download-aborted-on-revocation")]
    [Arguments(
        "refresh.json",
        "rest-file-download-anonymous-operation-with-a-token-aborted-at-expiry"
    )]
    [Arguments("rest.json", "rest-file-download-error-response-being-written-completes-at-expiry")]
    [Arguments(
        "rest.json",
        "rest-file-download-error-response-being-written-is-aborted-after-expiry"
    )]
    [Arguments("rest.json", "rest-file-download-expires-before-the-status")]
    [Arguments("rest.json", "rest-file-download-revoked-before-the-status")]
    [Arguments("rest.json", "rest-file-upload-expires-before-the-status")]
    [Arguments("rest.json", "rest-file-upload-response-being-written-completes-at-expiry")]
    [Arguments("rest.json", "rest-file-upload-response-being-written-is-aborted-after-expiry")]
    public async Task ExpiryScenario(string file, string id)
    {
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", file)
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var steps = document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(scenario => scenario.GetProperty("id").GetString() == id)
            .GetProperty("steps")
            .EnumerateArray()
            .ToList();

        using var run = new ExpiryRun();
        foreach (var step in steps)
        {
            var actor = step.GetProperty("actor").GetString();
            switch (actor)
            {
                case "app":
                    await run.ApplyAppStepAsync(step).ConfigureAwait(false);
                    break;
                case "clock":
                    run.Advance(step.GetProperty("advanceMs").GetInt64());
                    break;
                case "client":
                    run.Send(step.GetProperty("http"));
                    break;
                case "server":
                    await run.ExpectResponseAsync(step.GetProperty("httpResponse"), id)
                        .ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("unknown actor: " + actor);
            }
        }

        await run.FinishAsync().ConfigureAwait(false);
    }

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TransferFile DownloadOf(
        JsonElement file,
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks
    ) =>
        ChunkedTransfer.Of(
            file.TryGetProperty("contentLength", out var len)
            && len.ValueKind == JsonValueKind.Number
                ? len.GetInt64()
                : null,
            file.GetProperty("contentType").GetString()!,
            file.TryGetProperty("fileName", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null,
            chunks
        );

    /// <summary>One operation's handler: it starts, then waits for the scenario to complete it or the call to end.</summary>
    private sealed class ExpiryOperation
    {
        internal ExpiryOperation()
        {
            Held = Started;
        }

        internal TaskCompletionSource Started { get; } = Signal();

        /// <summary>What <c>expect-held</c> waits for: the handler's start, or a held file's first chunk written.</summary>
        internal TaskCompletionSource Held { get; set; }

        internal TaskCompletionSource Cancelled { get; } = Signal();

        /// <summary>The response the handler gives when the scenario completes it.</summary>
        internal TaskCompletionSource<Action<RestInvocation>> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async ValueTask InvokeAsync(
            RestInvocation invocation,
            CancellationToken cancellation
        )
        {
            Started.TrySetResult();
            try
            {
                var complete = await Completion.Task.WaitAsync(cancellation).ConfigureAwait(false);
                complete(invocation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
    }

    /// <summary>One host with a manual clock, its three file operations, and the held exchanges the scenario sends.</summary>
    private sealed class ExpiryRun : IDisposable
    {
        private readonly List<(string Prefix, RestOperation Operation)> _routes = [];
        private readonly Dictionary<string, ExpiryOperation> _operations = new(
            StringComparer.Ordinal
        );
        private readonly List<HeldExchange> _exchanges = [];
        private readonly List<Task> _serving = [];

        internal ExpiryRun()
        {
            Clock = new ManualTimeProvider(ExpiryStart);
            Host = RestHost.Start(new RestHostOptions(new RestValidator(), Clock));
            Add(
                "GET",
                "v1/files/get/{id}",
                new OperationDescriptor(
                    "v1/files/get/{id}",
                    CallShape.FileDownload,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["member"],
                    problems: [404],
                    file: FileContract.ForDownload(["application/pdf", "image/png"], maxBytes: 1024)
                )
            );
            Add(
                "GET",
                "v1/files/shared/{token}",
                new OperationDescriptor(
                    "v1/files/shared/{token}",
                    CallShape.FileDownload,
                    [new ParameterSlot("token", SlotKind.String)],
                    roles: null,
                    problems: [404],
                    file: FileContract.ForDownload(["application/pdf"], maxBytes: 1024)
                )
            );
            Add(
                "POST",
                "v1/files/upload/{id}",
                new OperationDescriptor(
                    "v1/files/upload/{id}",
                    CallShape.FileUpload,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["member"],
                    problems: [400, 413],
                    file: FileContract.ForUpload(
                        ["application/pdf", "text/plain"],
                        maxFileBytes: 8,
                        maxTotalBytes: 12,
                        minFiles: 2,
                        maxFiles: 2
                    )
                )
            );
        }

        internal ManualTimeProvider Clock { get; }

        internal RestHost Host { get; }

        private HeldExchange Current =>
            _exchanges.Count > 0
                ? _exchanges[_exchanges.Count - 1]
                : throw new InvalidOperationException("no request was sent");

        public void Dispose()
        {
            foreach (var exchange in _exchanges)
            {
                exchange.Dispose();
            }
        }

        internal async Task ApplyAppStepAsync(JsonElement step)
        {
            var action = step.GetProperty("do").GetString()!;
            switch (action)
            {
                case "hold":
                    // The handler waits from its start until a later step completes it.
                    _ = Operation(step);
                    break;
                case "hold-file":
                {
                    var file = step.GetProperty("file");
                    var held = new HeldFile();
                    var operation = Operation(step);
                    operation.Held = held.Entered;
                    operation.Completion.TrySetResult(invocation =>
                        invocation.CompleteFileDownload(
                            DownloadOf(file, held.StreamAsync(FileScenarioState.ReadChunks(file)))
                        )
                    );
                    break;
                }
                case "expect-held":
                    await Operation(step).Held.Task.WaitAsync(ExpiryPatience).ConfigureAwait(false);
                    break;
                case "fail":
                {
                    var p = step.GetProperty("problem");
                    var problem = new Problem(
                        p.TryGetProperty("detail", out var detail) ? detail.GetString() : null,
                        [],
                        p.GetProperty("status").GetInt32(),
                        p.GetProperty("title").GetString()!,
                        p.GetProperty("type").GetString()!
                    );
                    Operation(step)
                        .Completion.TrySetResult(invocation => invocation.CompleteProblem(problem));
                    break;
                }
                case "return":
                {
                    var body = CompactJson(step.GetProperty("value"));
                    Operation(step)
                        .Completion.TrySetResult(invocation => invocation.CompleteUnary(body));
                    break;
                }
                case "hold-writes":
                    Current.Hold();
                    break;
                case "expect-write-held":
                    await Current.WriteHeld.Task.WaitAsync(ExpiryPatience).ConfigureAwait(false);
                    break;
                case "release-writes":
                    Current.Release();
                    break;
                case "expect-cancelled":
                    await Operation(step)
                        .Cancelled.Task.WaitAsync(ExpiryPatience)
                        .ConfigureAwait(false);
                    break;
                case "revoke":
                    _ = await Host.RevokeBySubjectAsync("s1", RestValidator.Issuer)
                        .ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("unknown app step: " + action);
            }
        }

        internal void Advance(long milliseconds) =>
            Clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

        internal void Send(JsonElement http)
        {
            var method = http.GetProperty("method").GetString()!;
            var target = http.GetProperty("target").GetString()!;
            var token = http.TryGetProperty("principal", out var principal)
                ? RestHttp.Token(principal.GetString()!)
                : null;
            var exchange = new HeldExchange(method, target, token);
            // The spec's request is the whole request: an absent Accept stays absent (OT-SES-813), so the
            // HeldExchange default for Accept is cleared before the spec's headers are applied.
            exchange.Context.Request.Headers.Remove("Accept");
            if (http.TryGetProperty("headers", out var headers))
            {
                foreach (var header in headers.EnumerateObject())
                {
                    if (
                        string.Equals(
                            header.Name,
                            "content-type",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        exchange.Context.Request.ContentType = header.Value.GetString();
                    }
                    else
                    {
                        exchange.Context.Request.Headers[header.Name] = header.Value.GetString();
                    }
                }
            }

            if (http.TryGetProperty("body", out var body))
            {
                var ct = exchange.Context.Request.ContentType;
                var bytes = EncodeBody(body, ref ct);
                exchange.Context.Request.ContentType = ct;
                exchange.Context.Request.Body = new MemoryStream(bytes);
                exchange.Context.Request.ContentLength = bytes.Length;
            }

            _exchanges.Add(exchange);
            var route = _routes.Single(r =>
                target.StartsWith("/" + r.Prefix, StringComparison.Ordinal)
            );
            _serving.Add(RestEndpointRuntime.HandleAsync(exchange.Context, route.Operation, Host));
        }

        internal async Task ExpectResponseAsync(JsonElement expected, string id)
        {
            var exchange = Current;
            await exchange.Over.WaitAsync(ExpiryPatience).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in exchange.Context.Response.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value.ToArray());
            }

            ExpectResponse(
                expected,
                new RestFileAnswer(
                    exchange.StatusCode,
                    headers,
                    exchange.Taken,
                    exchange.Truncated
                ),
                id
            );
        }

        /// <summary>An ended call that answered is held until its client has had the deadline to take the response.</summary>
        internal async Task FinishAsync()
        {
            Clock.Advance(FiveSeconds);
            foreach (var serving in _serving)
            {
                await serving.WaitAsync(ExpiryPatience).ConfigureAwait(false);
            }
        }

        private void Add(string method, string template, OperationDescriptor descriptor)
        {
            var operation = new ExpiryOperation();
            _operations[template] = operation;
            var prefix = template[..template.IndexOf('{', StringComparison.Ordinal)];
            _routes.Add(
                (
                    prefix,
                    new RestOperation(
                        method,
                        template,
                        descriptor,
                        (invocation, cancellation) =>
                            operation.InvokeAsync(invocation, cancellation)
                    )
                )
            );
        }

        private ExpiryOperation Operation(JsonElement step) =>
            _operations[step.GetProperty("operation").GetString()!];
    }
}
