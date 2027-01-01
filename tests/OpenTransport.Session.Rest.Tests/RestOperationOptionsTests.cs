// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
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
using OpenTransport.Session.Tests;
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

        var empty = new RestHostOptions(validator);
        Expect.That(empty.RequestTimeout is null, "default RequestTimeout");
        Expect.That(empty.OperationOptions.Count == 0, "default OperationOptions");
        Expect.That(empty.ConfigureEndpoint is null, "default ConfigureEndpoint");

        var withInfinite = new RestHostOptions(validator)
        {
            RequestTimeout = Timeout.InfiniteTimeSpan,
        };
        Expect.That(
            withInfinite.RequestTimeout == Timeout.InfiniteTimeSpan,
            "host infinite timeout"
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(validator) { RequestTimeout = TimeSpan.Zero }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(validator) { RequestTimeout = TimeSpan.FromSeconds(-1) }
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(validator)
            {
                RequestTimeout = RestOperationOptions.MaxRequestTimeout + TimeSpan.FromTicks(1),
            }
        );

        Expect.Throws<ArgumentNullException>(() =>
            _ = new RestHostOptions(validator) { OperationOptions = null! }
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(validator)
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
            _ = new RestHostOptions(validator)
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
            _ = new RestHostOptions(validator)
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
            _ = new RestHostOptions(validator)
            {
                OperationOptions = new DuplicateKeyDictionary("v1/items"),
            }
        );

        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new RestHostOptions(validator, messageLimit: 128)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    ["v1/items"] = new() { MessageLimit = 129 },
                },
            }
        );

        var equalLimit = new RestHostOptions(validator, messageLimit: 128)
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
        var hostOptions = new RestHostOptions(validator) { OperationOptions = source };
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
            new RestValidator(),
            messageLimit: 64,
            clientStreamLimit: 256
        )
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/upload/raised"] = new() { ClientStreamLimit = 1024 },
                ["v1/upload/lowered"] = new() { ClientStreamLimit = 64 },
            },
        };

        await using var host = await StartHostAsync(app =>
            {
                app.MapOpenTransportRest(
                    CreateUploadOperation("v1/upload/raised"),
                    RestHost.Start(options)
                );
                app.MapOpenTransportRest(
                    CreateUploadOperation("v1/upload/lowered"),
                    RestHost.Start(options)
                );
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
                    RestHost.Start(options)
                );
            })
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

        // Unary still enforces MessageLimit = 64 beside the client-stream overrides.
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
                app.MapOpenTransportRest(
                    CreateEchoOperation("v1/unary/tight"),
                    RestHost.Start(options)
                );
                app.MapOpenTransportRest(
                    CreateEchoOperation("v1/unary/default"),
                    RestHost.Start(options)
                );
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
                    RestHost.Start(options)
                );
                app.MapOpenTransportRest(
                    CreateUploadOperation("v1/upload/tight"),
                    RestHost.Start(options)
                );
            })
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

        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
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
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                            invocation.CompleteUnary(Wires.JsonString("never"));
                        }
                    ),
                    RestHost.Start(options)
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
                    RestHost.Start(options)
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
                    RestHost.Start(options)
                );
            })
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
        // Stay under the member token's 300 s lifetime (and MaxCredentialLifetime) so the call
        // is not ended with 401 for credential expiry while proving RequestTimeout is idle.
        var infiniteCall = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/infinite",
            principal: "member"
        );
        await infiniteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromMinutes(4));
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

        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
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
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                            invocation.CompleteUnary(Wires.JsonString("late"));
                        }
                    ),
                    RestHost.Start(options)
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
                        (invocation, cancellation) =>
                        {
                            invocation.CompleteServerStream(
                                SlowServerStreamAsync(
                                    invocation.Codec,
                                    streamFirstYielded,
                                    cancellation
                                )
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    RestHost.Start(options)
                );
            })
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

        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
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

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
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
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(15),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/no-timeout"] = new() { RequestTimeout = Timeout.InfiniteTimeSpan },
                ["v1/timed"] = new() { RequestTimeout = TimeSpan.FromSeconds(5) },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(o =>
            o.AddDefaultPolicy(p => p.WithOrigins("https://app.example"))
        );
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
        app.Use(
            async (context, next) =>
            {
                var feature = context.Features.Get<IHttpRequestTimeoutFeature>();
                observedTokens[context.Request.Path.Value ?? string.Empty] =
                    feature?.RequestTimeoutToken ?? CancellationToken.None;
                await next(context).ConfigureAwait(false);
            }
        );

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
            RestHost.Start(options)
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
            RestHost.Start(options)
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

        // The expiry runs beside the request, which is awaited directly while the client is in scope.
        var expiry = ExpireAsync();
        var timedAnswer = await RestHttp
            .SendAsync(client, "GET", "/v1/timed")
            .ConfigureAwait(false);
        await expiry.ConfigureAwait(false);

        async Task ExpireAsync()
        {
            await timedEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                observedTokens["/v1/timed"] == CancellationToken.None,
                "Finite-timeout route must disable RequestTimeouts middleware to avoid bare 504"
            );
            clock.Advance(TimeSpan.FromSeconds(5));
        }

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
        var options = new RestHostOptions(new RestValidator())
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
                    app.MapOpenTransportRestOperations([opOne, null!], RestHost.Start(options))
                );
                Expect.That(
                    MappedEndpoints(app).Count == 0,
                    "no route must be mapped when pre-validation fails"
                );

                var composite = app.MapOpenTransportRestOperations(
                    [opOne, opTwo],
                    RestHost.Start(options)
                );
                composite.Add(static b => b.Metadata.Add(new ConventionTag("composite:add")));
                composite.Finally(static b =>
                    b.Metadata.Add(new ConventionTag("composite:finally"))
                );
            })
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
        var options = new RestHostOptions(new RestValidator())
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/typo"] = new() { MessageLimit = 1024 },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(o =>
            o.AddDefaultPolicy(p => p.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        Expect.Throws<InvalidOperationException>(() =>
            app.MapOpenTransportRestOperations([opOne], RestHost.Start(options))
        );
        Expect.That(
            MappedEndpoints(app).Count == 0,
            "no route must be mapped when OperationOptions contains an unknown key"
        );
    }

    [Test]
    [Arguments(CallShape.Unary)]
    [Arguments(CallShape.ServerStream)]
    [Arguments(CallShape.FileUpload)]
    [Arguments(CallShape.FileDownload)]
    public async Task ClientStreamLimit_OnAnotherShapeThrowsBeforeMappingAnyRoute(CallShape shape)
    {
        var descriptor = shape is CallShape.FileUpload or CallShape.FileDownload
            ? new OperationDescriptor(
                "v1/other",
                shape,
                [],
                null,
                file: shape == CallShape.FileUpload
                    ? FileContract.ForUpload(
                        ["text/plain"],
                        maxFileBytes: 1_024,
                        maxTotalBytes: 1_024,
                        minFiles: 1,
                        maxFiles: 1
                    )
                    : FileContract.ForDownload(["text/plain"], maxBytes: 1_024)
            )
            : new OperationDescriptor("v1/other", shape, [], null);
        var operation = new RestOperation(
            shape == CallShape.FileUpload ? "POST" : "GET",
            "v1/other",
            descriptor,
            static (_, _) => ValueTask.CompletedTask
        );
        var options = new RestHostOptions(new RestValidator())
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/other"] = new() { ClientStreamLimit = 1024 },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(o =>
            o.AddDefaultPolicy(p => p.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        Expect.Throws<InvalidOperationException>(() =>
            app.MapOpenTransportRest(operation, RestHost.Start(options))
        );
        Expect.Throws<InvalidOperationException>(() =>
            app.MapOpenTransportRestOperations(
                [CreateUploadOperation("v1/upload"), operation],
                RestHost.Start(options)
            )
        );
        Expect.That(MappedEndpoints(app).Count == 0, "no route must be mapped");
    }

    [Test]
    [Arguments(CallShape.Unary)]
    [Arguments(CallShape.ServerStream)]
    public async Task RequestTimeout_AbortsConnectionWhenHandlerProblemWriteStalls(CallShape shape)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var operation = new RestOperation(
            "POST",
            "v1/stalled",
            new OperationDescriptor("v1/stalled", shape, [], null),
            (invocation, _) =>
            {
                if (shape == CallShape.Unary)
                {
                    invocation.CompleteProblem(ProblemCodes.Unavailable);
                }
                else
                {
                    invocation.CompleteServerStream(TickThenProblemAsync(invocation.Codec));
                }

                return ValueTask.CompletedTask;
            }
        );

        // The server stream delivers its MESSAGE frame; the PROBLEM frame is the stalled write.
        using var responseBody = new StalledWriteStream(shape == CallShape.Unary ? 0 : 1);
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var timedHost = RestHost.Start(FiveSecondOptions(clock, shape));
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(
            StalledContext(shape, responseBody, lifetime, services),
            operation,
            timedHost
        );
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!lifetime.Aborted, "no abort before RequestTimeout expires");
        clock.Advance(TimeSpan.FromSeconds(5));
        var cancelled = false;
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        if (shape == CallShape.Unary)
        {
            Expect.That(
                cancelled,
                "unary stalled PROBLEM write must throw OperationCanceledException after Abort"
            );
        }
        else
        {
            Expect.That(
                !cancelled,
                "server-stream PROBLEM frame path returns after Abort instead of throwing"
            );
        }

        Expect.That(lifetime.Aborted, "context.Abort() on RequestTimeout");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    // The PROBLEM frame that reports the expiry gets TerminalWriteDeadline to be taken (OT-SES-825).
    [Test]
    public async Task RequestTimeout_AbortsConnectionWhenExpiryProblemFrameStalls()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var firstYielded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var operation = new RestOperation(
            "POST",
            "v1/stalled",
            new OperationDescriptor("v1/stalled", CallShape.ServerStream, [], null),
            (invocation, cancellation) =>
            {
                invocation.CompleteServerStream(
                    SlowServerStreamAsync(invocation.Codec, firstYielded, cancellation)
                );
                return ValueTask.CompletedTask;
            }
        );

        using var responseBody = new StalledWriteStream(1);
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var timedHost = RestHost.Start(FiveSecondOptions(clock, CallShape.ServerStream));
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(
            StalledContext(CallShape.ServerStream, responseBody, lifetime, services),
            operation,
            timedHost
        );
        await firstYielded.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!lifetime.Aborted, "the expiry PROBLEM frame is offered before any abort");
        clock.Advance(TimeSpan.FromSeconds(5));
        var cancelled = false;
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(
            cancelled,
            "stalled response write must end with OperationCanceledException after Abort"
        );

        Expect.That(lifetime.Aborted, "context.Abort() one TerminalWriteDeadline after expiry");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    // A unary PROBLEM written after RequestTimeout (SetProblemHead path) also gets TerminalWriteDeadline,
    // then Abort when the reader stalls — same ResponseDeadline.WriteProblemAsync as the frame path.
    [Test]
    public async Task RequestTimeout_AbortsConnectionWhenUnaryProblemWriteAfterExpiryStalls()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RestOperation(
            "POST",
            "v1/stalled",
            new OperationDescriptor("v1/stalled", CallShape.Unary, [], null),
            async (_, cancellation) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            }
        );

        using var responseBody = new StalledWriteStream();
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var timedHost = RestHost.Start(FiveSecondOptions(clock));
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(
            StalledContext(CallShape.Unary, responseBody, lifetime, services),
            operation,
            timedHost
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!lifetime.Aborted, "the expiry PROBLEM body is offered before any abort");
        clock.Advance(TimeSpan.FromSeconds(5));
        var cancelled = false;
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(
            cancelled,
            "stalled response write must end with OperationCanceledException after Abort"
        );

        Expect.That(lifetime.Aborted, "context.Abort() one TerminalWriteDeadline after expiry");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    // RunCallAsync stream-fault PROBLEM (:1152) after RequestTimeout: IOException during the spanning
    // read sets Fault to 400 invalid-data; WriteProblemAsync(response:) must stall then Abort.
    // Status 400 distinguishes this from HandleAsync's after-expiry 503 catch.
    [Test]
    public async Task RequestTimeout_AbortsConnectionWhenClientStreamFaultProblemWriteAfterExpiryStalls()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var enteredBody = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseBody = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var operation = new RestOperation(
            "POST",
            "v1/stalled",
            new OperationDescriptor("v1/stalled", CallShape.ClientStream, [], null),
            async (invocation, cancellationToken) =>
            {
                _ = cancellationToken;
                await foreach (var _ in invocation.RequestFrames.ConfigureAwait(false)) { }

                invocation.CompleteUnary(Wires.JsonString("unused"));
            }
        );

        using var requestBody = new HangThenIoExceptionStream(enteredBody, releaseBody);
        using var responseBody = new StalledWriteStream();
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = "POST";
        context.Request.Path = "/v1/stalled";
        context.Request.ContentType = "application/vnd.opentransport.json-frames";
        context.Request.ContentLength = 1;
        context.Request.Body = requestBody;
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = responseBody;

        var timedHost = RestHost.Start(FiveSecondOptions(clock, CallShape.ClientStream));
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(context, operation, timedHost);
        await enteredBody.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        releaseBody.TrySetResult();
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(context.Response.StatusCode == 400, "stream-fault PROBLEM at :1152 is 400");
        Expect.That(!lifetime.Aborted, "the fault PROBLEM body is offered before any abort");
        clock.Advance(TimeSpan.FromSeconds(5));
        var cancelled = false;
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(
            cancelled,
            "stalled stream-fault PROBLEM write must end with OperationCanceledException after Abort"
        );
        Expect.That(
            context.Response.StatusCode == 400,
            "still 400 after Abort (not HandleAsync 503)"
        );
        Expect.That(lifetime.Aborted, "context.Abort() one TerminalWriteDeadline after expiry");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    // Host-wide RequestTimeout covers Unary only (OT-SES-826); other shapes need a per-operation value.
    private static RestHostOptions FiveSecondOptions(
        TimeProvider clock,
        CallShape shape = CallShape.Unary,
        string operationKey = "v1/stalled"
    ) =>
        shape == CallShape.Unary
            ? new(new RestValidator(), timeProvider: clock)
            {
                RequestTimeout = TimeSpan.FromSeconds(5),
            }
            : new(new RestValidator(), timeProvider: clock)
            {
                OperationOptions = new Dictionary<string, RestOperationOptions>(
                    StringComparer.Ordinal
                )
                {
                    [operationKey] = new() { RequestTimeout = TimeSpan.FromSeconds(5) },
                },
            };

    [Test]
    [Arguments(CallShape.ServerStream)]
    [Arguments(CallShape.ClientStream)]
    [Arguments(CallShape.FileDownload)]
    [Arguments(CallShape.FileUpload)]
    public async Task HostWideRequestTimeout_DoesNotTimeOutNonUnaryShapes(CallShape shape)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = "v1/host-wide/" + shape;
        var operation = NonUnaryTimeoutProbe(shape, key, entered, release);
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
        };

        await using var host = await StartHostAsync(app =>
                app.MapOpenTransportRest(operation, RestHost.Start(options))
            )
            .ConfigureAwait(false);

        Expect.That(
            FindEndpoint(host.App, "/" + key).Metadata.GetMetadata<DisableRequestTimeoutAttribute>()
                is null,
            "host-wide RequestTimeout must not DisableRequestTimeout on non-unary shapes"
        );

        var call = SendNonUnaryTimeoutProbe(host.Client, shape, key);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(30));
        Expect.That(!call.IsCompleted, "host-wide RequestTimeout must not cancel non-unary shapes");
        release.TrySetResult();
        var answer = await call.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        if (shape == CallShape.ServerStream)
        {
            var frames = ReadAllFrames(answer.Body);
            Expect.That(
                frames.Count == 3
                    && frames[0].Type == FrameType.Message
                    && frames[1].Type == FrameType.Message
                    && frames[2].Type == FrameType.End,
                $"host-wide ServerStream must complete MESSAGE+MESSAGE+END with no PROBLEM; got {frames.Count} frames"
            );
        }
    }

    [Test]
    [Arguments(CallShape.ServerStream)]
    [Arguments(CallShape.ClientStream)]
    [Arguments(CallShape.FileDownload)]
    [Arguments(CallShape.FileUpload)]
    public async Task PerOperationRequestTimeout_TimesOutNonUnaryShapesWith503(CallShape shape)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = "v1/per-op/" + shape;
        var operation = NonUnaryTimeoutProbe(shape, key, entered, release);
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromMinutes(10),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                [key] = new() { RequestTimeout = TimeSpan.FromSeconds(5) },
            },
        };

        await using var host = await StartHostAsync(app =>
                app.MapOpenTransportRest(operation, RestHost.Start(options))
            )
            .ConfigureAwait(false);

        Expect.That(
            FindEndpoint(host.App, "/" + key).Metadata.GetMetadata<DisableRequestTimeoutAttribute>()
                is not null,
            "per-operation RequestTimeout must DisableRequestTimeout"
        );

        var call = SendNonUnaryTimeoutProbe(host.Client, shape, key);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        var answer = await call.WaitAsync(Wait).ConfigureAwait(false);
        if (shape == CallShape.ServerStream)
        {
            Expect.That(answer.Status == 200, $"expected 200 framed stream, got {answer.Status}");
            var frames = ReadAllFrames(answer.Body);
            Expect.That(frames.Count >= 2, $"expected MESSAGE+PROBLEM, got {frames.Count}");
            Expect.That(frames[0].Type == FrameType.Message, $"frame 0 type {frames[0].Type}");
            Expect.That(frames[^1].Type == FrameType.Problem, $"last frame {frames[^1].Type}");
            var problem = RestHttp.ReadProblem(frames[^1].Payload.ToArray());
            Expect.That(
                problem.Status == 503 && problem.Title == "unavailable",
                $"server-stream PROBLEM {problem.Status} {problem.Title}"
            );
        }
        else
        {
            Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
            Expect.That(RestHttp.ReadProblem(answer.Body).Title == "unavailable", "problem title");
        }
    }

    [Test]
    public async Task PerOperationRequestTimeout_OverridesHostWideOnUnary()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromMinutes(10),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/override-unary"] = new() { RequestTimeout = TimeSpan.FromSeconds(3) },
            },
        };

        await using var host = await StartHostAsync(app =>
                app.MapOpenTransportRest(
                    new RestOperation(
                        "GET",
                        "v1/override-unary",
                        new OperationDescriptor("v1/override-unary", CallShape.Unary, [], null),
                        async (invocation, ct) =>
                        {
                            entered.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                            invocation.CompleteUnary(Wires.JsonString("late"));
                        }
                    ),
                    RestHost.Start(options)
                )
            )
            .ConfigureAwait(false);

        var call = RestHttp.SendAsync(host.Client, "GET", "/v1/override-unary");
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        var answer = await call.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
        Expect.That(RestHttp.ReadProblem(answer.Body).Title == "unavailable", "title");
    }

    // OT-SES-825: post-expiry 503 PROBLEM write window is TerminalWriteDeadline, not RequestTimeout.
    [Test]
    public async Task RequestTimeout_PostExpiryProblemWriteUsesTerminalWriteDeadlineNotRequestTimeout()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RestOperation(
            "GET",
            "v1/late",
            new OperationDescriptor("v1/late", CallShape.Unary, [], null),
            async (invocation, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                invocation.CompleteUnary(Wires.JsonString("late"));
            }
        );
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(1),
        };

        using var responseBody = new StalledWriteStream();
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = "GET";
        context.Request.Path = "/v1/late";
        context.Response.Body = responseBody;

        var timedHost = RestHost.Start(options, terminalWriteDeadline: TimeSpan.FromSeconds(5));
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(context, operation, timedHost);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(1));
        release.TrySetResult();
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(context.Response.StatusCode == 503, "post-expiry answer is 503");
        Expect.That(!lifetime.Aborted, "still writing inside TerminalWriteDeadline");
        clock.Advance(TimeSpan.FromSeconds(2));
        Expect.That(
            !lifetime.Aborted,
            "must not abort at +2s when TerminalWriteDeadline is 5s (not RequestTimeout)"
        );
        clock.Advance(TimeSpan.FromSeconds(3));
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Abort may cancel the stalled write.
        }

        Expect.That(lifetime.Aborted, "abort at TerminalWriteDeadline after expiry");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    private static RestOperation NonUnaryTimeoutProbe(
        CallShape shape,
        string key,
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) =>
        shape switch
        {
            CallShape.ServerStream => new RestOperation(
                "POST",
                key,
                new OperationDescriptor(key, CallShape.ServerStream, [], null),
                (invocation, _) =>
                {
                    invocation.CompleteServerStream(
                        IgnoreCancellationStreamAsync(invocation.Codec, entered, release)
                    );
                    return ValueTask.CompletedTask;
                }
            ),
            CallShape.ClientStream => new RestOperation(
                "POST",
                key,
                new OperationDescriptor(key, CallShape.ClientStream, [], null),
                async (invocation, ct) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                }
            ),
            CallShape.FileUpload => new RestOperation(
                "POST",
                key,
                new OperationDescriptor(
                    key,
                    CallShape.FileUpload,
                    [],
                    null,
                    file: FileContract.ForUpload(
                        ["text/plain"],
                        maxFileBytes: 1_024,
                        maxTotalBytes: 1_024,
                        minFiles: 1,
                        maxFiles: 1
                    )
                ),
                async (invocation, ct) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                }
            ),
            CallShape.FileDownload => new RestOperation(
                "GET",
                key,
                new OperationDescriptor(
                    key,
                    CallShape.FileDownload,
                    [],
                    null,
                    file: FileContract.ForDownload(["application/octet-stream"], maxBytes: 1_024)
                ),
                async (invocation, ct) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(false);
                    invocation.CompleteFileDownload(
                        new TransferFile(
                            new MemoryStream("hi"u8.ToArray()),
                            "application/octet-stream",
                            fileName: "blob.bin"
                        )
                    );
                }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };

    private static Task<RestAnswer> SendNonUnaryTimeoutProbe(
        HttpClient client,
        CallShape shape,
        string key
    ) =>
        shape switch
        {
            CallShape.ServerStream => RestHttp.SendAsync(
                client,
                "POST",
                "/" + key,
                headers: new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/vnd.opentransport.json-frames",
                },
                body: Wires.Empty(SessionCodecKind.Json)
            ),
            CallShape.ClientStream => RestHttp.SendAsync(
                client,
                "POST",
                "/" + key,
                headers: new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                body: Wires.Frames(SessionCodecKind.Json)
            ),
            CallShape.FileUpload => RestHttp.SendAsync(
                client,
                "POST",
                "/" + key,
                headers: new Dictionary<string, string> { ["content-type"] = "text/plain" },
                body: "hi"u8.ToArray()
            ),
            CallShape.FileDownload => RestHttp.SendAsync(
                client,
                "GET",
                "/" + key,
                headers: new Dictionary<string, string> { ["accept"] = "application/octet-stream" }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };

    private static ServiceProvider LoggingServices(EventRecorder logs) =>
        new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .BuildServiceProvider();

    private static DefaultHttpContext StalledContext(
        CallShape shape,
        Stream responseBody,
        IHttpRequestLifetimeFeature lifetime,
        IServiceProvider services
    )
    {
        var body = Wires.Empty(SessionCodecKind.Json);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set(lifetime);
        context.Request.Method = "POST";
        context.Request.Path = "/v1/stalled";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = new MemoryStream(body);
        context.Request.Headers.Accept =
            shape == CallShape.Unary
                ? "application/json"
                : "application/vnd.opentransport.json-frames";
        context.Response.Body = responseBody;
        return context;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> TickThenProblemAsync(
        SessionCodecKind codec
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
        throw new ProblemException(ProblemCodes.Unavailable);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> IgnoreCancellationStreamAsync(
        SessionCodecKind codec,
        TaskCompletionSource firstYielded,
        TaskCompletionSource secondRequested
    )
    {
        yield return Wires.Tick(codec, 1);
        firstYielded.TrySetResult();
        await secondRequested.Task.ConfigureAwait(false);
        // Ignore cancellation: keep yielding after RequestTimeout so the runtime must bound the stream.
        yield return Wires.Tick(codec, 2);
    }

    private sealed class HangingCredentialValidator(TaskCompletionSource entered)
        : ICredentialValidator
    {
        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return CredentialValidation.Accept(
                new SessionPrincipal("s1", RestValidator.Issuer, ["member"], now, null),
                now.AddSeconds(300)
            );
        }
    }

    private sealed class HangThenIoExceptionStream(
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) : Stream
    {
        private bool _released;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            // Ignore cancellation so RequestTimeout can expire during this spanning read.
            _ = cancellationToken;
            if (!_released)
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                _released = true;
            }

            throw new IOException("body read failed after RequestTimeout expiry");
        }
    }

    private sealed class SlowChunkStream(
        TaskCompletionSource firstChunk,
        TaskCompletionSource secondRead
    ) : Stream
    {
        private int _phase;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            if (_phase == 0)
            {
                buffer.Span[0] = 1;
                _phase = 1;
                firstChunk.TrySetResult();
                return 1;
            }

            if (_phase == 1)
            {
                _phase = 2;
                // Ignore cancellation: the runtime must abort mid-body after RequestTimeout.
                _ = cancellationToken;
                await secondRead.Task.ConfigureAwait(false);
                buffer.Span[0] = 2;
                return 1;
            }

            return 0;
        }
    }

    private sealed class EventRecorder : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _events = new();

        internal bool Contains(string eventName) => _events.Contains(eventName);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => _events.Enqueue(eventId.Name ?? string.Empty);

        public void Dispose() { }
    }

    // itemCount selects the stalled server-stream write: 1 stalls MESSAGE, 0 stalls END.
    [Test]
    [Arguments(CallShape.Unary, 0)]
    [Arguments(CallShape.ServerStream, 1)]
    [Arguments(CallShape.ServerStream, 0)]
    public async Task RequestTimeout_AbortsConnectionWhenResponseWriteStalls(
        CallShape shape,
        int itemCount
    )
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var operation = new RestOperation(
            "POST",
            "v1/stalled",
            new OperationDescriptor("v1/stalled", shape, [], null),
            (invocation, _) =>
            {
                if (shape == CallShape.Unary)
                {
                    invocation.CompleteUnary(Wires.JsonString("stalled"));
                }
                else
                {
                    invocation.CompleteServerStream(TicksAsync(invocation.Codec, itemCount));
                }

                return ValueTask.CompletedTask;
            }
        );
        var options = FiveSecondOptions(clock, shape);

        var body = Wires.Empty(SessionCodecKind.Json);
        using var requestBody = new MemoryStream(body);
        using var responseBody = new StalledWriteStream();
        using var lifetime = new RecordingLifetimeFeature();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = "POST";
        context.Request.Path = "/v1/stalled";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = requestBody;
        context.Request.Headers.Accept =
            shape == CallShape.Unary
                ? "application/json"
                : "application/vnd.opentransport.json-frames";
        context.Response.Body = responseBody;

        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        context.RequestServices = services;

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await responseBody.WriteStarted.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!lifetime.Aborted, "no abort before RequestTimeout expires");
        clock.Advance(TimeSpan.FromSeconds(5));
        var cancelled = false;
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(
            cancelled,
            "stalled response write must end with OperationCanceledException after Abort"
        );

        Expect.That(lifetime.Aborted, "context.Abort() on RequestTimeout");
        Expect.That(logs.Contains("ResponseWriteTimedOut"), "the abort is logged");
    }

    [Test]
    public async Task RequestTimeout_AnswersUnaryCompletedAfterExpiryWith503()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RestOperation(
            "GET",
            "v1/late",
            new OperationDescriptor("v1/late", CallShape.Unary, [], null),
            async (invocation, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                invocation.CompleteUnary(Wires.JsonString("late"));
            }
        );
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
        };

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/late";
        context.Response.Body = responseBody;

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await handleTask.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 503,
            $"expected 503, got {context.Response.StatusCode}"
        );
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(problem.Title == "unavailable", problem.Title);
    }

    [Test]
    public async Task RequestTimeout_AnswersAuthenticatedUnaryCompletedAfterExpiryWith503()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RestOperation(
            "GET",
            "v1/late-auth",
            new OperationDescriptor("v1/late-auth", CallShape.Unary, [], ["member"]),
            async (invocation, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                invocation.CompleteUnary(Wires.JsonString("late"));
            }
        );
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
        };

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/late-auth";
        context.Request.Headers.Authorization = "Bearer member";
        context.Response.Body = responseBody;

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await handleTask.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 503,
            $"expected 503, got {context.Response.StatusCode}"
        );
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(problem.Title == "unavailable", problem.Title);
    }

    [Test]
    public async Task RequestTimeout_DuringCredentialValidationReturns503WithoutCredentialValidationFailed()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var operation = new RestOperation(
            "GET",
            "v1/slow-auth",
            new OperationDescriptor("v1/slow-auth", CallShape.Unary, [], ["member"]),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("unreachable"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(
            new HangingCredentialValidator(entered),
            timeProvider: clock
        )
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
        };

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "GET";
        context.Request.Path = "/v1/slow-auth";
        context.Request.Headers.Authorization = "Bearer member";
        context.Response.Body = responseBody;

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await handleTask.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 503,
            $"expected 503, got {context.Response.StatusCode}"
        );
        Expect.That(
            !logs.Contains("CredentialValidationFailed"),
            "RequestTimeout during validation must not log CredentialValidationFailed"
        );
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(problem.Title == "unavailable", problem.Title);
    }

    [Test]
    public async Task RequestTimeout_ServerStreamIgnoringCancellationWritesMessageThen503Problem()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var firstYielded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondRequested = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        await using var host = await StartHostAsync(app =>
            {
                app.MapOpenTransportRest(
                    new RestOperation(
                        "POST",
                        "v1/ignore-ct",
                        new OperationDescriptor("v1/ignore-ct", CallShape.ServerStream, [], null),
                        (invocation, _) =>
                        {
                            invocation.CompleteServerStream(
                                IgnoreCancellationStreamAsync(
                                    invocation.Codec,
                                    firstYielded,
                                    secondRequested
                                )
                            );
                            return ValueTask.CompletedTask;
                        }
                    ),
                    RestHost.Start(FiveSecondOptions(clock, CallShape.ServerStream, "v1/ignore-ct"))
                );
            })
            .ConfigureAwait(false);

        var call = RestHttp.SendAsync(
            host.Client,
            "POST",
            "/v1/ignore-ct",
            headers: new Dictionary<string, string>
            {
                ["content-type"] = "application/json",
                ["accept"] = "application/vnd.opentransport.json-frames",
            },
            body: Wires.Empty(SessionCodecKind.Json)
        );
        await firstYielded.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        secondRequested.TrySetResult();
        var answer = await call.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        var frames = ReadAllFrames(answer.Body);
        Expect.That(frames.Count == 2, $"expected 2 frames, got {frames.Count}");
        Expect.That(frames[0].Type == FrameType.Message, $"frame 0 type {frames[0].Type}");
        Expect.That(frames[1].Type == FrameType.Problem, $"frame 1 type {frames[1].Type}");
        var problem = RestHttp.ReadProblem(frames[1].Payload.ToArray());
        Expect.That(
            problem.Status == 503 && problem.Title == "unavailable",
            $"{problem.Status} {problem.Title}"
        );
    }

    [Test]
    public async Task FileUploadRequestTimeout_Returns503Unavailable()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new RestOperation(
            "POST",
            "v1/files/slow-upload",
            new OperationDescriptor(
                "v1/files/slow-upload",
                CallShape.FileUpload,
                [],
                null,
                file: FileContract.ForUpload(
                    ["text/plain"],
                    maxFileBytes: 1_024,
                    maxTotalBytes: 1_024,
                    minFiles: 1,
                    maxFiles: 1
                )
            ),
            async (invocation, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                invocation.CompleteUnary(Wires.JsonString("ok"));
            }
        );

        await using var host = await StartHostAsync(app =>
            {
                app.MapOpenTransportRest(
                    upload,
                    RestHost.Start(
                        FiveSecondOptions(clock, CallShape.FileUpload, "v1/files/slow-upload")
                    )
                );
            })
            .ConfigureAwait(false);

        var call = RestHttp.SendAsync(
            host.Client,
            "POST",
            "/v1/files/slow-upload",
            headers: new Dictionary<string, string> { ["content-type"] = "text/plain" },
            body: "hi"u8.ToArray()
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        var answer = await call.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
        Expect.That(RestHttp.ReadProblem(answer.Body).Title == "unavailable", "title");
    }

    [Test]
    public async Task FileDownloadRequestTimeout_AbortsMidBody()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var firstChunk = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var download = new RestOperation(
            "GET",
            "v1/files/slow-download",
            new OperationDescriptor(
                "v1/files/slow-download",
                CallShape.FileDownload,
                [],
                null,
                file: FileContract.ForDownload(["application/octet-stream"], maxBytes: 1_024)
            ),
            (invocation, _) =>
            {
                invocation.CompleteFileDownload(
                    new TransferFile(
                        new SlowChunkStream(firstChunk, secondRead),
                        "application/octet-stream",
                        fileName: "blob.bin"
                    )
                );
                return ValueTask.CompletedTask;
            }
        );

        using var responseBody = new MemoryStream();
        using var lifetime = new RecordingLifetimeFeature();
        using var logs = new EventRecorder();
        using var services = LoggingServices(logs);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = "GET";
        context.Request.Path = "/v1/files/slow-download";
        context.Request.Headers.Accept = "application/octet-stream";
        context.Response.Body = responseBody;

        var timedHost = RestHost.Start(
            FiveSecondOptions(clock, CallShape.FileDownload, "v1/files/slow-download")
        );
        await using var timedHostLifetime = timedHost.ConfigureAwait(false);
        var handleTask = RestEndpointRuntime.HandleAsync(context, download, timedHost);
        await firstChunk.Task.WaitAsync(Wait).ConfigureAwait(false);
        // Expire after the first chunk is produced so the download is mid-body when Abort runs.
        clock.Advance(TimeSpan.FromSeconds(5));
        secondRead.TrySetResult();
        try
        {
            await handleTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Abort may cancel an in-flight write.
        }

        Expect.That(lifetime.Aborted, "file download must abort mid-body after RequestTimeout");
    }

    [Test]
    public void FileOperation_PerOperationMessageLimitBelowFloorThrowsAtMapping()
    {
        var download = new RestOperation(
            "GET",
            "v1/files/tight",
            new OperationDescriptor(
                "v1/files/tight",
                CallShape.FileDownload,
                [],
                null,
                file: FileContract.ForDownload(["text/plain"], maxBytes: 1_024)
            ),
            static (_, _) => ValueTask.CompletedTask
        );
        var options = new RestHostOptions(new RestValidator())
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/files/tight"] = new()
                {
                    MessageLimit = SessionLimits.FileMessageLimitFloorBytes - 1,
                },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(o =>
            o.AddDefaultPolicy(p => p.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        using var app = builder.Build();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            app.MapOpenTransportRest(download, RestHost.Start(options))
        );
    }

    [Test]
    public void WithCorsPolicyName_PreservesRequestTimeoutOperationOptionsAndConfigureEndpoint()
    {
        Action<RestOperation, IEndpointConventionBuilder> configure = static (_, _) => { };
        var options = new RestHostOptions(new RestValidator())
        {
            RequestTimeout = TimeSpan.FromSeconds(9),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["v1/one"] = new()
                {
                    MessageLimit = 2048,
                    RequestTimeout = TimeSpan.FromSeconds(3),
                },
            },
            ConfigureEndpoint = configure,
        };

        var copied = options.WithCorsPolicyName("apps");
        Expect.That(copied.CorsPolicyName == "apps", copied.CorsPolicyName ?? "<null>");
        Expect.That(
            copied.RequestTimeout == TimeSpan.FromSeconds(9),
            $"RequestTimeout {copied.RequestTimeout}"
        );
        Expect.That(
            copied.OperationOptions["v1/one"].MessageLimit == 2048,
            "OperationOptions MessageLimit"
        );
        Expect.That(
            copied.OperationOptions["v1/one"].RequestTimeout == TimeSpan.FromSeconds(3),
            "OperationOptions RequestTimeout"
        );
        Expect.That(
            ReferenceEquals(copied.ConfigureEndpoint, configure),
            "ConfigureEndpoint must be preserved"
        );
    }

    [Test]
    public async Task ConfigureEndpoint_WithRequestTimeoutIsRefusedWhenOpenTransportOwnsTimeout()
    {
        var operation = CreateEchoOperation("v1/one");
        var options = new RestHostOptions(new RestValidator())
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
            ConfigureEndpoint = static (_, b) => b.WithRequestTimeout(TimeSpan.FromSeconds(30)),
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(o =>
            o.AddDefaultPolicy(p => p.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapOpenTransportRest(operation, RestHost.Start(options));
        Expect.Throws<InvalidOperationException>(() => _ = MappedEndpoints(app));
    }

    [Test]
    public async Task RequestTimeout_CancelsHangingCallScopeInitializerAndReturns503()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        var mapper = new CountingExceptionMapper();
        using var services = new ServiceCollection()
            .AddSingleton<IOpenTransportCallScopeInitializer>(new HangingInitializer(entered))
            .AddSingleton<IOpenTransportExceptionMapper>(mapper)
            .BuildServiceProvider();
        var operation = new RestOperation(
            "GET",
            "v1/hanging-scope",
            new OperationDescriptor("v1/hanging-scope", CallShape.Unary, [], null),
            (invocation, _) =>
            {
                Interlocked.Increment(ref invocations);
                invocation.CompleteUnary(Wires.JsonString("unreachable"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(new RestValidator(), timeProvider: clock)
        {
            RequestTimeout = TimeSpan.FromSeconds(5),
        };

        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "GET";
        context.Request.Path = "/v1/hanging-scope";
        context.Response.Body = responseBody;

        var handleTask = RestEndpointRuntime.HandleAsync(
            context,
            operation,
            RestHost.Start(options)
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await handleTask.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            context.Response.StatusCode == 503,
            $"expected 503, got {context.Response.StatusCode}"
        );
        var problem = RestHttp.ReadProblem(responseBody.ToArray());
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(Volatile.Read(ref invocations) == 0, $"endpoint invocations: {invocations}");
        Expect.That(mapper.Calls == 0, $"exception mapper calls: {mapper.Calls}");
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> TicksAsync(
        SessionCodecKind codec,
        int count
    )
    {
        for (var i = 0; i < count; i++)
        {
            yield return Wires.Tick(codec, i);
        }

        await Task.CompletedTask.ConfigureAwait(false);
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

    // Reading the builder's sources finalizes their endpoints, which runs the Finally conventions.
    private static List<Endpoint> MappedEndpoints(IEndpointRouteBuilder app) =>
        app.DataSources.SelectMany(source => source.Endpoints).ToList();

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
        builder.Services.AddOpenTransportRest();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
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

    private sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature, IDisposable
    {
        private readonly CancellationTokenSource _aborted = new();

        public RecordingLifetimeFeature() => RequestAborted = _aborted.Token;

        public CancellationToken RequestAborted { get; set; }

        internal bool Aborted => _aborted.IsCancellationRequested;

        public void Abort() => _aborted.Cancel();

        public void Dispose() => _aborted.Dispose();
    }

    private sealed class StalledWriteStream(int delivered = 0) : Stream
    {
        private int _remaining = delivered;

        private readonly TaskCompletionSource _writeStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task WriteStarted => _writeStarted.Task;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_remaining > 0)
            {
                _remaining--;
                return;
            }

            _writeStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class HangingInitializer(TaskCompletionSource entered)
        : IOpenTransportCallScopeInitializer
    {
        public async ValueTask InitializeAsync(
            IServiceProvider services,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CountingExceptionMapper : IOpenTransportExceptionMapper
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return new ValueTask<Problem?>((Problem?)null);
        }
    }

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
}
