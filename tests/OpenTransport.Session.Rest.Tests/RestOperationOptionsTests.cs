using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestOperationOptionsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public void RestOperationOptions_ValidatesClientStreamLimitAndRequestTimeout()
    {
        var defaults = new RestOperationOptions();
        Expect.That(defaults.MessageLimit is null, "default MessageLimit");
        Expect.That(defaults.ClientStreamLimit is null, "default ClientStreamLimit");
        Expect.That(defaults.RequestTimeout is null, "default RequestTimeout");
        Expect.That(defaults.ConfigureEndpoint is null, "default ConfigureEndpoint");

        var minValid = new RestOperationOptions
        {
            MessageLimit = 1,
            ClientStreamLimit = 1,
            RequestTimeout = TimeSpan.FromTicks(1),
        };
        Expect.That(minValid.MessageLimit == 1, "min MessageLimit");
        Expect.That(minValid.ClientStreamLimit == 1, "min ClientStreamLimit");
        Expect.That(minValid.RequestTimeout == TimeSpan.FromTicks(1), "min RequestTimeout");

        var maxValid = new RestOperationOptions
        {
            MessageLimit = SessionLimits.MessagePayload,
            ClientStreamLimit = long.MaxValue - 1,
            RequestTimeout = RestOperationOptions.MaxRequestTimeout,
        };
        Expect.That(maxValid.MessageLimit == SessionLimits.MessagePayload, "max MessageLimit");
        Expect.That(maxValid.ClientStreamLimit == long.MaxValue - 1, "max ClientStreamLimit");
        Expect.That(
            maxValid.RequestTimeout == RestOperationOptions.MaxRequestTimeout,
            "max RequestTimeout"
        );

        var infinite = new RestOperationOptions { RequestTimeout = Timeout.InfiniteTimeSpan };
        Expect.That(infinite.RequestTimeout == Timeout.InfiniteTimeSpan, "infinite RequestTimeout");

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { MessageLimit = 0 }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { MessageLimit = -1 }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { MessageLimit = SessionLimits.MessagePayload + 1 }
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { ClientStreamLimit = 0 }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { ClientStreamLimit = -1 }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { ClientStreamLimit = long.MaxValue }
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { RequestTimeout = TimeSpan.Zero }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions { RequestTimeout = TimeSpan.FromMilliseconds(-2) }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestOperationOptions
            {
                RequestTimeout = RestOperationOptions.MaxRequestTimeout + TimeSpan.FromTicks(1),
            }
        );
    }

    [Test]
    public void RestHostOptions_ValidatesRequestTimeoutAndOperationOptions()
    {
        var validator = new RestValidator();

        var empty = new RestHostOptions(["https://app.example"], validator);
        Expect.That(empty.RequestTimeout is null, "default RequestTimeout");
        Expect.That(empty.OperationOptions.Count == 0, "default OperationOptions");
        Expect.That(empty.ConfigureEndpoint is null, "default ConfigureEndpoint");

        var withInfinite = new RestHostOptions(["https://app.example"], validator)
        {
            RequestTimeout = Timeout.InfiniteTimeSpan,
        };
        Expect.That(
            withInfinite.RequestTimeout == Timeout.InfiniteTimeSpan,
            "host infinite timeout"
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                RequestTimeout = TimeSpan.Zero,
            }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                RequestTimeout = TimeSpan.FromSeconds(-1),
            }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                RequestTimeout = RestOperationOptions.MaxRequestTimeout + TimeSpan.FromTicks(1),
            }
        );

        Expect.Throws<ArgumentNullException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator) { OperationOptions = null! }
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    [""] = new(),
                },
            }
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    ["/v1/items"] = new(),
                },
            }
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    ["v1/items"] = null!,
                },
            }
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator)
            {
                OperationOptions = new DuplicateKeyDictionary("v1/items"),
            }
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator, messageLimit: 128)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    ["v1/items"] = new() { MessageLimit = 129 },
                },
            }
        );

        var equalLimit = new RestHostOptions(["https://app.example"], validator, messageLimit: 128)
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/items"] = new() { MessageLimit = 128 },
            },
        };
        Expect.That(
            equalLimit.OperationOptions["v1/items"].MessageLimit == 128,
            "equal MessageLimit allowed"
        );

        var source = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
        {
            ["v1/items"] = new() { ClientStreamLimit = 1024 },
        };
        var hostOptions = new RestHostOptions(["https://app.example"], validator)
        {
            OperationOptions = source,
        };
        source["v1/other"] = new() { ClientStreamLimit = 2048 };
        source["v1/items"] = new() { ClientStreamLimit = 512 };
        Expect.That(hostOptions.OperationOptions.Count == 1, "defensive copy count");
        Expect.That(
            hostOptions.OperationOptions["v1/items"].ClientStreamLimit == 1024,
            "defensive copy value"
        );
    }

    [Test]
    public async Task PerOperationClientStreamLimit_RaisesAndLowersWithoutWeakeningUnary()
    {
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            messageLimit: 64,
            clientStreamLimit: 256
        )
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/upload/raised"] = new() { ClientStreamLimit = 1024 },
                ["v1/upload/lowered"] = new() { ClientStreamLimit = 64 },
                ["v1/unary/echo"] = new() { ClientStreamLimit = 1024 },
            },
        };

        await using var host = await StartHostAsync(app =>
                {
                    app.MapOpenTransportRest(CreateUploadOperation("v1/upload/raised"), options);
                    app.MapOpenTransportRest(CreateUploadOperation("v1/upload/lowered"), options);
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "POST",
                            "v1/unary/echo",
                            new OperationDescriptor(
                                "v1/unary/echo",
                                CallShape.Unary,
                                [],
                                ["member"],
                                problems: [400, 413]
                            ),
                            static (invocation, _) =>
                            {
                                invocation.CompleteUnary(invocation.RequestBody);
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                }
            )
            .ConfigureAwait(false);

        // Raised: ~400 bytes (> host 256, <= op 1024) succeeds both with Content-Length and chunked.
        var mediumFrames = BuildFrames(new byte[32], 10);
        Expect.That(
            mediumFrames.Length > 256 && mediumFrames.Length <= 1024,
            $"medium length {mediumFrames.Length}"
        );
        var raisedFixed = await SendFramesAsync(
                host.Client,
                "/v1/upload/raised",
                mediumFrames,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(raisedFixed.Status == 200, $"raised fixed status {raisedFixed.Status}");
        var raisedChunked = await SendFramesAsync(
                host.Client,
                "/v1/upload/raised",
                mediumFrames,
                chunked: true
            )
            .ConfigureAwait(false);
        Expect.That(raisedChunked.Status == 200, $"raised chunked status {raisedChunked.Status}");

        // Raised: > 1024 returns 413 both with Content-Length and chunked.
        var hugeFrames = BuildFrames(new byte[32], 40);
        Expect.That(hugeFrames.Length > 1024, $"huge length {hugeFrames.Length}");
        var raisedOverFixed = await SendFramesAsync(
                host.Client,
                "/v1/upload/raised",
                hugeFrames,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            raisedOverFixed.Status == 413
                && RestHttp.ReadProblem(raisedOverFixed.Body).Title == "payload-too-large",
            $"raised over fixed {raisedOverFixed.Status}"
        );
        var raisedOverChunked = await SendFramesAsync(
                host.Client,
                "/v1/upload/raised",
                hugeFrames,
                chunked: true
            )
            .ConfigureAwait(false);
        Expect.That(
            raisedOverChunked.Status == 413
                && RestHttp.ReadProblem(raisedOverChunked.Body).Title == "payload-too-large",
            $"raised over chunked {raisedOverChunked.Status}"
        );

        // Lowered: <= 64 succeeds; ~120 bytes (<= host 256, > op 64) returns 413 both fixed and chunked.
        var smallFrames = BuildFrames(new byte[16], 2);
        Expect.That(smallFrames.Length <= 64, $"small length {smallFrames.Length}");
        var loweredOk = await SendFramesAsync(
                host.Client,
                "/v1/upload/lowered",
                smallFrames,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(loweredOk.Status == 200, $"lowered ok status {loweredOk.Status}");

        var overLoweredFrames = BuildFrames(new byte[24], 5);
        Expect.That(
            overLoweredFrames.Length > 64 && overLoweredFrames.Length <= 256,
            $"over lowered length {overLoweredFrames.Length}"
        );
        var loweredOverFixed = await SendFramesAsync(
                host.Client,
                "/v1/upload/lowered",
                overLoweredFrames,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            loweredOverFixed.Status == 413
                && RestHttp.ReadProblem(loweredOverFixed.Body).Title == "payload-too-large",
            $"lowered over fixed {loweredOverFixed.Status}"
        );
        var loweredOverChunked = await SendFramesAsync(
                host.Client,
                "/v1/upload/lowered",
                overLoweredFrames,
                chunked: true
            )
            .ConfigureAwait(false);
        Expect.That(
            loweredOverChunked.Status == 413
                && RestHttp.ReadProblem(loweredOverChunked.Body).Title == "payload-too-large",
            $"lowered over chunked {loweredOverChunked.Status}"
        );

        // Unary with ClientStreamLimit = 1024 still enforces MessageLimit = 64.
        var unaryOverMessage = new byte[100];
        Array.Fill(unaryOverMessage, (byte)'x');
        var unaryAnswer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/unary/echo",
                principal: "member",
                headers: new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/json",
                },
                body: unaryOverMessage
            )
            .ConfigureAwait(false);
        Expect.That(
            unaryAnswer.Status == 413
                && RestHttp.ReadProblem(unaryAnswer.Body).Title == "payload-too-large",
            $"unary must still enforce MessageLimit, got {unaryAnswer.Status}"
        );
    }

    [Test]
    public async Task PerOperationMessageLimit_TightensUnaryServerStreamAndClientStream()
    {
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            messageLimit: 256,
            clientStreamLimit: 512
        )
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/unary/tight"] = new() { MessageLimit = 64 },
                ["v1/stream/tight"] = new() { MessageLimit = 64 },
                ["v1/upload/tight"] = new() { MessageLimit = 32, ClientStreamLimit = 512 },
            },
        };

        await using var host = await StartHostAsync(app =>
                {
                    app.MapOpenTransportRest(CreateEchoOperation("v1/unary/tight"), options);
                    app.MapOpenTransportRest(CreateEchoOperation("v1/unary/default"), options);
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "POST",
                            "v1/stream/tight",
                            new OperationDescriptor(
                                "v1/stream/tight",
                                CallShape.ServerStream,
                                [],
                                ["member"],
                                problems: [400, 413]
                            ),
                            static (invocation, _) =>
                            {
                                invocation.CompleteServerStream(
                                    SingleTickStreamAsync(invocation.Codec)
                                );
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                    app.MapOpenTransportRest(CreateUploadOperation("v1/upload/tight"), options);
                }
            )
            .ConfigureAwait(false);

        var body64 = new byte[64];
        var body65 = new byte[65];
        var body128 = new byte[128];
        var body257 = new byte[257];
        Array.Fill(body64, (byte)'a');
        Array.Fill(body65, (byte)'b');
        Array.Fill(body128, (byte)'c');
        Array.Fill(body257, (byte)'d');

        // Tightened unary accepts 64 and rejects 65 for both fixed Content-Length and chunked.
        var tightFixedOk = await SendBodyAsync(
                host.Client,
                "/v1/unary/tight",
                body64,
                "application/json",
                "application/json",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(tightFixedOk.Status == 200, $"tight fixed ok {tightFixedOk.Status}");
        var tightChunkedOk = await SendBodyAsync(
                host.Client,
                "/v1/unary/tight",
                body64,
                "application/json",
                "application/json",
                chunked: true
            )
            .ConfigureAwait(false);
        Expect.That(tightChunkedOk.Status == 200, $"tight chunked ok {tightChunkedOk.Status}");

        var tightFixedOver = await SendBodyAsync(
                host.Client,
                "/v1/unary/tight",
                body65,
                "application/json",
                "application/json",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            tightFixedOver.Status == 413
                && RestHttp.ReadProblem(tightFixedOver.Body).Title == "payload-too-large",
            $"tight fixed over {tightFixedOver.Status}"
        );
        var tightChunkedOver = await SendBodyAsync(
                host.Client,
                "/v1/unary/tight",
                body65,
                "application/json",
                "application/json",
                chunked: true
            )
            .ConfigureAwait(false);
        Expect.That(
            tightChunkedOver.Status == 413
                && RestHttp.ReadProblem(tightChunkedOver.Body).Title == "payload-too-large",
            $"tight chunked over {tightChunkedOver.Status}"
        );

        // Sibling unary without override keeps the host ceiling (256).
        var siblingOk = await SendBodyAsync(
                host.Client,
                "/v1/unary/default",
                body128,
                "application/json",
                "application/json",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(siblingOk.Status == 200, $"sibling ok {siblingOk.Status}");
        var siblingOver = await SendBodyAsync(
                host.Client,
                "/v1/unary/default",
                body257,
                "application/json",
                "application/json",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            siblingOver.Status == 413
                && RestHttp.ReadProblem(siblingOver.Body).Title == "payload-too-large",
            $"sibling over {siblingOver.Status}"
        );

        // Tightened server-stream POST accepts 64 and rejects 65.
        var streamOk = await SendBodyAsync(
                host.Client,
                "/v1/stream/tight",
                body64,
                "application/json",
                "application/vnd.opentransport.json-frames",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(streamOk.Status == 200, $"stream ok {streamOk.Status}");
        var streamOver = await SendBodyAsync(
                host.Client,
                "/v1/stream/tight",
                body65,
                "application/json",
                "application/vnd.opentransport.json-frames",
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            streamOver.Status == 413
                && RestHttp.ReadProblem(streamOver.Body).Title == "payload-too-large",
            $"stream over {streamOver.Status}"
        );

        // Tightened client-stream accepts multiple 20-byte frames (total < 512) and rejects a 40-byte frame.
        var validFrames = BuildFrames(new byte[20], 3);
        var framesOk = await SendFramesAsync(
                host.Client,
                "/v1/upload/tight",
                validFrames,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(framesOk.Status == 200, $"client-stream ok {framesOk.Status}");

        var oversizedFrame = BuildFrames(new byte[40], 1);
        var framesOver = await SendFramesAsync(
                host.Client,
                "/v1/upload/tight",
                oversizedFrame,
                chunked: false
            )
            .ConfigureAwait(false);
        Expect.That(
            framesOver.Status == 413
                && RestHttp.ReadProblem(framesOver.Body).Title == "payload-too-large",
            $"client-stream over {framesOver.Status}"
        );
    }

    [Test]
    public async Task HostDefaultTimeout_Returns503WithNoStoreWhenAuthenticated_AndInfiniteDisablesIt()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var defaultEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var infiniteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var infiniteRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            timeProvider: clock
        )
        {
            RequestTimeout = TimeSpan.FromSeconds(10),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/infinite"] = new() { RequestTimeout = Timeout.InfiniteTimeSpan },
                ["v1/override"] = new() { RequestTimeout = TimeSpan.FromSeconds(3) },
            },
        };

        await using var host = await StartHostAsync(app =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/default",
                            new OperationDescriptor("v1/default", CallShape.Unary, [], ["member"]),
                            async (invocation, ct) =>
                            {
                                defaultEntered.TrySetResult();
                                await Task.Delay(Timeout.InfiniteTimeSpan, ct)
                                    .ConfigureAwait(false);
                                invocation.CompleteUnary(Wires.JsonString("never"));
                            }
                        ),
                        options
                    );
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/infinite",
                            new OperationDescriptor("v1/infinite", CallShape.Unary, [], ["member"]),
                            async (invocation, ct) =>
                            {
                                infiniteEntered.TrySetResult();
                                await infiniteRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                                invocation.CompleteUnary(Wires.JsonString("completed"));
                            }
                        ),
                        options
                    );
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/override",
                            new OperationDescriptor("v1/override", CallShape.Unary, [], ["member"]),
                            static (invocation, _) =>
                            {
                                invocation.CompleteUnary(Wires.JsonString("ok"));
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                }
            )
            .ConfigureAwait(false);

        // Verify endpoint metadata disables ASP.NET Core RequestTimeouts for both finite and
        // infinite OpenTransport timeouts so RestEndpointRuntime owns OT-SES-401 503 responses.
        var defaultEndpoint = FindEndpoint(host.App, "/v1/default");
        Expect.That(
            defaultEndpoint.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && defaultEndpoint.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "default endpoint disables RequestTimeouts middleware"
        );

        var infiniteEndpoint = FindEndpoint(host.App, "/v1/infinite");
        Expect.That(
            infiniteEndpoint.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && infiniteEndpoint.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "infinite endpoint DisableRequestTimeoutAttribute"
        );

        var overrideEndpoint = FindEndpoint(host.App, "/v1/override");
        Expect.That(
            overrideEndpoint.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && overrideEndpoint.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "override endpoint disables RequestTimeouts middleware"
        );

        // Host default timeout triggers 503 unavailable + Cache-Control: no-store.
        var defaultCall = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/default",
            principal: "member"
        );
        await defaultEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(10));
        var defaultAnswer = await defaultCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(defaultAnswer.Status == 503, $"expected 503, got {defaultAnswer.Status}");
        Expect.That(
            defaultAnswer.Header("Content-Type") == "application/problem+json",
            defaultAnswer.Header("Content-Type") ?? "<null>"
        );
        Expect.That(defaultAnswer.Header("Cache-Control") == "no-store", "missing no-store");
        var problem = RestHttp.ReadProblem(defaultAnswer.Body);
        Expect.That(
            problem.Status == 503 && problem.Title == "unavailable",
            $"{problem.Status} {problem.Title}"
        );

        // Infinite override disables host default timeout even when clock advances far past it.
        var infiniteCall = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/infinite",
            principal: "member"
        );
        await infiniteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromHours(1));
        Expect.That(!infiniteCall.IsCompleted, "infinite call must not time out");
        infiniteRelease.TrySetResult();
        var infiniteAnswer = await infiniteCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(infiniteAnswer.Status == 200, $"expected 200, got {infiniteAnswer.Status}");
    }

    [Test]
    public async Task PerOperationRequestTimeout_CancelsUnaryBeforeHeadersAndServerStreamMidStream()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var unaryEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var streamFirstYielded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            timeProvider: clock
        )
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/slow-unary"] = new() { RequestTimeout = TimeSpan.FromSeconds(4) },
                ["v1/slow-stream"] = new() { RequestTimeout = TimeSpan.FromSeconds(6) },
            },
        };

        await using var host = await StartHostAsync(app =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/slow-unary",
                            new OperationDescriptor("v1/slow-unary", CallShape.Unary, [], null),
                            async (invocation, ct) =>
                            {
                                unaryEntered.TrySetResult();
                                await Task.Delay(Timeout.InfiniteTimeSpan, ct)
                                    .ConfigureAwait(false);
                                invocation.CompleteUnary(Wires.JsonString("late"));
                            }
                        ),
                        options
                    );
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "POST",
                            "v1/slow-stream",
                            new OperationDescriptor(
                                "v1/slow-stream",
                                CallShape.ServerStream,
                                [],
                                ["member"]
                            ),
                            (invocation, _) =>
                            {
                                invocation.CompleteServerStream(
                                    SlowServerStreamAsync(invocation.Codec, streamFirstYielded)
                                );
                                return ValueTask.CompletedTask;
                            }
                        ),
                        options
                    );
                }
            )
            .ConfigureAwait(false);

        // 1. Unary times out before headers -> 503 unavailable.
        var unaryCall = RestHttp.SendAsync(host.Client, "GET", "/v1/slow-unary");
        await unaryEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(4));
        var unaryAnswer = await unaryCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(unaryAnswer.Status == 503, $"expected 503, got {unaryAnswer.Status}");
        var unaryProblem = RestHttp.ReadProblem(unaryAnswer.Body);
        Expect.That(
            unaryProblem.Status == 503 && unaryProblem.Title == "unavailable",
            $"{unaryProblem.Status} {unaryProblem.Title}"
        );

        // 2. Server-stream times out after first item -> 200 + MESSAGE frame + ONE PROBLEM frame (503 unavailable).
        var streamCall = RestHttp.SendAsync(
            host.Client,
            "POST",
            "/v1/slow-stream",
            principal: "member",
            headers: new Dictionary<string, string>
            {
                ["content-type"] = "application/json",
                ["accept"] = "application/vnd.opentransport.json-frames",
            },
            body: Wires.Empty(SessionCodecKind.Json)
        );
        await streamFirstYielded.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(6));
        var streamAnswer = await streamCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(streamAnswer.Status == 200, $"expected 200, got {streamAnswer.Status}");
        Expect.That(
            streamAnswer.Header("Content-Type") == "application/vnd.opentransport.json-frames",
            streamAnswer.Header("Content-Type") ?? "<null>"
        );

        var frames = ReadAllFrames(streamAnswer.Body);
        Expect.That(frames.Count == 2, $"expected 2 frames, got {frames.Count}");
        Expect.That(frames[0].Type == FrameType.Message, $"frame 0 type {frames[0].Type}");
        Expect.That(
            BytesEqual.Of(frames[0].Payload.ToArray(), Wires.Tick(SessionCodecKind.Json, 1)),
            "first message frame payload"
        );
        Expect.That(frames[1].Type == FrameType.Problem, $"frame 1 type {frames[1].Type}");
        var streamProblem = RestHttp.ReadProblem(frames[1].Payload.ToArray());
        Expect.That(
            streamProblem.Status == 503 && streamProblem.Title == "unavailable",
            $"stream problem: {streamProblem.Status} {streamProblem.Title}"
        );
    }

    [Test]
    public async Task PerOperationRequestTimeout_CancelsSlowClientStreamEvenWhenHandlerPassesCancellationTokenNone()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pipe = new Pipe();
        var readingStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reader = new SignalFirstReadPipeReader(pipe.Reader, readingStarted);

        var operation = new RestOperation(
            "POST",
            "v1/items/upload",
            new OperationDescriptor(
                "v1/items/upload",
                CallShape.ClientStream,
                [],
                ["member"],
                problems: [400, 413]
            ),
            static async (invocation, cancellation) =>
            {
                _ = cancellation;
                await foreach (
                    var _ in invocation
                        .RequestFrames.WithCancellation(CancellationToken.None)
                        .ConfigureAwait(false)
                ) { }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 0));
            }
        );

        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            timeProvider: clock
        )
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/items/upload"] = new() { RequestTimeout = TimeSpan.FromSeconds(5) },
            },
        };

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/v1/items/upload";
        context.Request.Headers.Authorization = "Bearer member";
        context.Request.Headers.ContentType = "application/vnd.opentransport.json-frames";
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Features.Set<IRequestBodyPipeFeature>(new StaticBodyPipeFeature(reader));
        context.Response.Body = responseBody;

        var handleTask = RestEndpointRuntime.HandleAsync(context, operation, options);
        await readingStarted.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await handleTask.WaitAsync(Wait).ConfigureAwait(false);

        await pipe.Writer.CompleteAsync().ConfigureAwait(false);
        await pipe.Reader.CompleteAsync().ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 503,
            $"expected 503, got {context.Response.StatusCode}"
        );
        Expect.That(
            context.Response.ContentType == "application/problem+json",
            context.Response.ContentType ?? "<null>"
        );
        Expect.That(context.Response.Headers.CacheControl == "no-store", "missing no-store");
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(
            problem.Status == 503 && problem.Title == "unavailable",
            $"problem: {problem.Status} {problem.Title}"
        );
    }

    [Test]
    public async Task AspNetCoreUseRequestTimeouts_HonorsDisableAndFiniteTimeoutMetadata()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var timedEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var observedTokens = new Dictionary<string, CancellationToken>(StringComparer.Ordinal);
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            timeProvider: clock
        )
        {
            RequestTimeout = TimeSpan.FromSeconds(15),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/no-timeout"] = new() { RequestTimeout = Timeout.InfiniteTimeSpan },
                ["v1/timed"] = new() { RequestTimeout = TimeSpan.FromSeconds(5) },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddRequestTimeouts(timeoutOptions =>
            timeoutOptions.DefaultPolicy = new RequestTimeoutPolicy
            {
                Timeout = TimeSpan.FromSeconds(30),
            }
        );

        await using var app = builder.Build();
        app.UseRouting();
        app.UseRequestTimeouts();
        app.Use(async (context, next) =>
        {
            var feature = context.Features.Get<IHttpRequestTimeoutFeature>();
            observedTokens[context.Request.Path.Value ?? string.Empty] =
                feature?.RequestTimeoutToken ?? CancellationToken.None;
            await next(context).ConfigureAwait(false);
        });

        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/no-timeout",
                new OperationDescriptor("v1/no-timeout", CallShape.Unary, [], null),
                static (invocation, _) =>
                {
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                    return ValueTask.CompletedTask;
                }
            ),
            options
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/timed",
                new OperationDescriptor("v1/timed", CallShape.Unary, [], null),
                async (invocation, cancellation) =>
                {
                    timedEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                }
            ),
            options
        );

        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var noTimeoutAnswer = await RestHttp
            .SendAsync(client, "GET", "/v1/no-timeout")
            .ConfigureAwait(false);
        Expect.That(noTimeoutAnswer.Status == 200, $"no-timeout status {noTimeoutAnswer.Status}");
        Expect.That(
            observedTokens["/v1/no-timeout"] == CancellationToken.None,
            "DisableRequestTimeout route must have RequestTimeoutToken == CancellationToken.None"
        );

        var timedCall = RestHttp.SendAsync(client, "GET", "/v1/timed");
        await timedEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            observedTokens["/v1/timed"] == CancellationToken.None,
            "Finite-timeout route must disable RequestTimeouts middleware to avoid bare 504"
        );
        clock.Advance(TimeSpan.FromSeconds(5));
        var timedAnswer = await timedCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(timedAnswer.Status == 503, $"expected 503, got {timedAnswer.Status}");
        Expect.That(
            timedAnswer.Header("Content-Type") == "application/problem+json",
            timedAnswer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(timedAnswer.Body);
        Expect.That(
            problem.Status == 503 && problem.Title == "unavailable",
            $"problem: {problem.Status} {problem.Title}"
        );
    }

    [Test]
    public async Task EndpointConventions_ApplyHostOperationAndCompositeAddFinallyInOrderWithoutChangingWire()
    {
        var options = new RestHostOptions(["https://app.example"], new RestValidator())
        {
            ConfigureEndpoint = static (op, builder) =>
                builder.WithMetadata(new ConventionTag("host:" + op.Descriptor.Key)),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/one"] = new()
                {
                    ConfigureEndpoint = static builder =>
                        builder.WithMetadata(new ConventionTag("op:v1/one")),
                },
            },
        };

        var opOne = new RestOperation(
            "GET",
            "v1/one",
            new OperationDescriptor("v1/one", CallShape.Unary, [], null),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("one"));
                return ValueTask.CompletedTask;
            }
        );
        var opTwo = new RestOperation(
            "GET",
            "v1/two",
            new OperationDescriptor("v1/two", CallShape.Unary, [], null),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("two"));
                return ValueTask.CompletedTask;
            }
        );

        await using var host = await StartHostAsync(app =>
                {
                    // Pre-validation: a null element throws before any route is mapped.
                    Expect.Throws<ArgumentException>(() =>
                        app.MapOpenTransportRestOperations([opOne, null!], options)
                    );
                    var dataSourceBefore = app.Services.GetRequiredService<EndpointDataSource>();
                    Expect.That(
                        dataSourceBefore.Endpoints.Count == 0,
                        "no route must be mapped when pre-validation fails"
                    );

                    var composite = app.MapOpenTransportRestOperations([opOne, opTwo], options);
                    composite.Add(static b => b.Metadata.Add(new ConventionTag("composite:add")));
                    composite.Finally(static b =>
                        b.Metadata.Add(new ConventionTag("composite:finally"))
                    );
                }
            )
            .ConfigureAwait(false);

        var epOne = FindEndpoint(host.App, "/v1/one");
        var tagsOne = epOne.Metadata.GetOrderedMetadata<ConventionTag>();
        Expect.That(
            tagsOne.Count == 4
                && tagsOne[0].Value == "host:v1/one"
                && tagsOne[1].Value == "op:v1/one"
                && tagsOne[2].Value == "composite:add"
                && tagsOne[3].Value == "composite:finally",
            "epOne tags: " + string.Join(", ", tagsOne)
        );

        var epTwo = FindEndpoint(host.App, "/v1/two");
        var tagsTwo = epTwo.Metadata.GetOrderedMetadata<ConventionTag>();
        Expect.That(
            tagsTwo.Count == 3
                && tagsTwo[0].Value == "host:v1/two"
                && tagsTwo[1].Value == "composite:add"
                && tagsTwo[2].Value == "composite:finally",
            "epTwo tags: " + string.Join(", ", tagsTwo)
        );

        var oneAnswer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/one")
            .ConfigureAwait(false);
        Expect.That(oneAnswer.Status == 200, $"one status {oneAnswer.Status}");
        Expect.That(
            BytesEqual.Of(oneAnswer.Body, Wires.JsonString("one")),
            "wire payload unchanged for /v1/one"
        );

        var twoAnswer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/two")
            .ConfigureAwait(false);
        Expect.That(twoAnswer.Status == 200, $"two status {twoAnswer.Status}");
        Expect.That(
            BytesEqual.Of(twoAnswer.Body, Wires.JsonString("two")),
            "wire payload unchanged for /v1/two"
        );
    }

    [Test]
    public async Task MapOpenTransportRestOperations_RejectsUnknownOperationOptionsKeyBeforeMappingAnyRoute()
    {
        var opOne = new RestOperation(
            "GET",
            "v1/one",
            new OperationDescriptor("v1/one", CallShape.Unary, [], null),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("one"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(["https://app.example"], new RestValidator())
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/typo"] = new() { MessageLimit = 1024 },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        Expect.Throws<ArgumentException>(() =>
            app.MapOpenTransportRestOperations([opOne], options)
        );
        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        Expect.That(
            dataSource.Endpoints.Count == 0,
            "no route must be mapped when OperationOptions contains an unknown key"
        );
    }

    [Test]
    public async Task MapOpenTransportRest_RejectsRequireAuthorizationMetadata()
    {
        var opOne = new RestOperation(
            "GET",
            "v1/one",
            new OperationDescriptor("v1/one", CallShape.Unary, [], null),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("one"));
                return ValueTask.CompletedTask;
            }
        );

        var builderDirect = WebApplication.CreateBuilder();
        builderDirect.WebHost.UseTestServer();
        builderDirect.Logging.ClearProviders();
        await using var appDirect = builderDirect.Build();
        var directOptions = new RestHostOptions(["https://app.example"], new RestValidator());
        appDirect.MapOpenTransportRest(opOne, directOptions).RequireAuthorization();
        Expect.Throws<InvalidOperationException>(() =>
            _ = appDirect.Services.GetRequiredService<EndpointDataSource>().Endpoints
        );

        var builderHook = WebApplication.CreateBuilder();
        builderHook.WebHost.UseTestServer();
        builderHook.Logging.ClearProviders();
        await using var appHook = builderHook.Build();
        var hookOptions = new RestHostOptions(["https://app.example"], new RestValidator())
        {
            ConfigureEndpoint = static (_, b) => b.RequireAuthorization(),
        };
        appHook.MapOpenTransportRest(opOne, hookOptions);
        Expect.Throws<InvalidOperationException>(() =>
            _ = appHook.Services.GetRequiredService<EndpointDataSource>().Endpoints
        );
    }

    private static RestOperation CreateEchoOperation(string template) =>
        new(
            "POST",
            template,
            new OperationDescriptor(
                template,
                CallShape.Unary,
                [],
                ["member"],
                problems: [400, 413]
            ),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(invocation.RequestBody);
                return ValueTask.CompletedTask;
            }
        );

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SingleTickStreamAsync(
        SessionCodecKind codec
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task<RestAnswer> SendBodyAsync(
        HttpClient client,
        string path,
        byte[] body,
        string contentType,
        string accept,
        bool chunked
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", accept);
        using HttpContent content = chunked
            ? new ChunkedBytesContent(body)
            : new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        request.Content = content;

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        return new RestAnswer((int)response.StatusCode, headers, bytes);
    }

    private static RestOperation CreateUploadOperation(string template) =>
        new(
            "POST",
            template,
            new OperationDescriptor(
                template,
                CallShape.ClientStream,
                [],
                ["member"],
                problems: [400, 413]
            ),
            static async (invocation, cancellation) =>
            {
                long total = 0;
                await foreach (
                    var frame in invocation
                        .RequestFrames.WithCancellation(cancellation)
                        .ConfigureAwait(false)
                )
                {
                    total += frame.Length;
                }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, total));
            }
        );

    private static byte[] BuildFrames(byte[] payload, int count)
    {
        var writer = new ArrayBufferWriter<byte>();
        for (var i = 0; i < count; i++)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, payload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
    }

    private static List<SessionFrame> ReadAllFrames(byte[] bytes)
    {
        var frames = new List<SessionFrame>();
        var offset = 0;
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
            frames.Add(frame!);
            offset += consumed;
        }

        return frames;
    }

    private static async Task<RestAnswer> SendFramesAsync(
        HttpClient client,
        string path,
        byte[] body,
        bool chunked
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using HttpContent content = chunked
            ? new ChunkedBytesContent(body)
            : new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.opentransport.json-frames"
        );
        request.Content = content;

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            headers[header.Key] = string.Join(", ", header.Value);
        }

        return new RestAnswer((int)response.StatusCode, headers, bytes);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> SlowServerStreamAsync(
        SessionCodecKind codec,
        TaskCompletionSource firstYielded,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        yield return Wires.Tick(codec, 1);
        firstYielded.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        yield return Wires.Tick(codec, 2);
    }

    private static RouteEndpoint FindEndpoint(WebApplication app, string rawPattern)
    {
        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        foreach (var endpoint in dataSource.Endpoints)
        {
            if (
                endpoint is RouteEndpoint route
                && string.Equals(route.RoutePattern.RawText, rawPattern, StringComparison.Ordinal)
            )
            {
                return route;
            }
        }

        throw new InvalidOperationException("Endpoint not found: " + rawPattern);
    }

    private static async Task<CustomHost> StartHostAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        HttpClient? client = null;
        try
        {
            map(app);
            await app.StartAsync().ConfigureAwait(false);
            client = app.GetTestClient();
            return new CustomHost(app, client);
        }
        catch
        {
            client?.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class CustomHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal WebApplication App { get; } = app;

        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record ConventionTag(string Value);

    private sealed class ChunkedBytesContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes.AsMemory()).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StaticBodyPipeFeature(PipeReader reader) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = reader;
    }

    private sealed class SignalFirstReadPipeReader(
        PipeReader inner,
        TaskCompletionSource readingStarted
    ) : PipeReader
    {
        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) =>
            inner.AdvanceTo(consumed, examined);

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask<ReadResult> ReadAsync(
            CancellationToken cancellationToken = default
        )
        {
            readingStarted.TrySetResult();
            return inner.ReadAsync(cancellationToken);
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }

    private sealed class DuplicateKeyDictionary(string key)
        : IReadOnlyDictionary<string, RestOperationOptions>
    {
        private readonly KeyValuePair<string, RestOperationOptions>[] _entries =
        [
            new(key, new RestOperationOptions()),
            new(key, new RestOperationOptions()),
        ];

        public RestOperationOptions this[string k] => _entries[0].Value;

        public IEnumerable<string> Keys => [key, key];

        public IEnumerable<RestOperationOptions> Values => [_entries[0].Value, _entries[1].Value];

        public int Count => _entries.Length;

        public bool ContainsKey(string k) => string.Equals(k, key, StringComparison.Ordinal);

        public bool TryGetValue(string k, out RestOperationOptions value)
        {
            if (ContainsKey(k))
            {
                value = _entries[0].Value;
                return true;
            }

            value = null!;
            return false;
        }

        public IEnumerator<KeyValuePair<string, RestOperationOptions>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, RestOperationOptions>>)_entries).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _utcNow.UtcTicks;
            }
        }

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new ManualTimer(this, callback, state);
            try
            {
                timer.Change(dueTime, period);
                lock (_gate)
                {
                    _timers.Add(timer);
                }

                return timer;
            }
            catch
            {
                timer.Dispose();
                throw;
            }
        }

        internal void Advance(TimeSpan delta)
        {
            var fire = new List<(TimerCallback Callback, object? State)>();
            lock (_gate)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_utcNow, fire);
                }
            }

            foreach (var (callback, state) in fire)
            {
                callback(state);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider provider,
            TimerCallback callback,
            object? state
        ) : ITimer
        {
            private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(
                uint.MaxValue - 1
            );
            private DateTimeOffset? _due;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (provider._gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    if (
                        dueTime != Timeout.InfiniteTimeSpan
                        && (dueTime < TimeSpan.Zero || dueTime > LongestWait)
                    )
                    {
                        throw new ArgumentOutOfRangeException(nameof(dueTime));
                    }

                    _period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _due = null;
                        return true;
                    }

                    _due =
                        provider._utcNow
                        + TimeSpan.FromTicks(
                            dueTime.Ticks
                                / TimeSpan.TicksPerMillisecond
                                * TimeSpan.TicksPerMillisecond
                        );
                    return true;
                }
            }

            internal void CollectDue(
                DateTimeOffset now,
                List<(TimerCallback Callback, object? State)> fire
            )
            {
                if (_disposed || _due is not { } due || due > now)
                {
                    return;
                }

                fire.Add((callback, state));
                _due =
                    _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                        ? null
                        : now + _period;
            }

            public void Dispose()
            {
                lock (provider._gate)
                {
                    _disposed = true;
                    _due = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
