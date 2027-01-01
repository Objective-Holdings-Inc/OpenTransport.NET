// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// 1:1 executing tests for rest.json OpenTransport#144 rate-limit / drain scenarios.
/// </summary>
internal sealed partial class RestRateLimiterTests
{
    /// <summary>rest.json::rest-rate-limit-after-roles-403-before-429</summary>
    [Test]
    public async Task Scenario_RestRateLimitAfterRoles403Before429()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                mapAudit: true
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/audit", principal: "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 403, $"expected 403, got {answer.Status}");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(limiter.Observed.Count == 0, "roles must run before rate-limit");
    }

    /// <summary>rest.json::rest-rate-limit-denies-429-before-body</summary>
    [Test]
    public async Task Scenario_RestRateLimitDenies429BeforeBody()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                messageLimit: 8
            )
            .ConfigureAwait(false);

        // Oversized malformed body (21 > messageLimit 8): if step 10 runs before OT-SES-317,
        // ReadBodyAsync answers 413 payload-too-large instead of 429 too-many-calls.
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items",
                principal: "member",
                headers: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["content-type"] = "application/json",
                },
                body: "{bad-body-over-limit}"u8.ToArray()
            )
            .ConfigureAwait(false);
        Expect.That(
            answer.Status == 429,
            $"expected 429, got {answer.Status}; body={System.Text.Encoding.UTF8.GetString(answer.Body)}"
        );
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 429 && problem.Title == "too-many-calls", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
        Expect.That(limiter.Observed.Count == 1, "limiter must run once");
    }

    /// <summary>rest.json::rest-rate-limit-fault-allows-by-default</summary>
    [Test]
    public async Task Scenario_RestRateLimitFaultAllowsByDefault()
    {
        var limiter = new DelegateRestRateLimiter(
            (_, _) => throw new InvalidOperationException("sensitive-limiter-failure-details")
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200 fail-open, got {answer.Status}");
        Expect.That(handlerRuns == 1, "handler must run when FailureModeDeny is false");
    }

    /// <summary>rest.json::rest-rate-limit-fault-500-detail-null</summary>
    [Test]
    public async Task Scenario_RestRateLimitFault500DetailNull()
    {
        var limiter = new DelegateRestRateLimiter(
            (_, _) => throw new InvalidOperationException("sensitive-limiter-failure-details")
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                failureModeDeny: true
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 500, $"expected 500, got {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 500 && problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
    }

    /// <summary>rest.json::rest-rate-limit-timeout-allows-by-default</summary>
    [Test]
    public Task Scenario_RestRateLimitTimeoutAllowsByDefault() =>
        RunRateLimitTimeoutCaseAsync(deny: false);

    /// <summary>rest.json::rest-rate-limit-timeout-denies-500-when-failure-mode-deny</summary>
    [Test]
    public Task Scenario_RestRateLimitTimeoutDenies500WhenFailureModeDeny() =>
        RunRateLimitTimeoutCaseAsync(deny: true);

    /// <summary>rest.json::rest-rate-limit-timeout-zero-disables-timeout</summary>
    [Test]
    public async Task Scenario_RestRateLimitTimeoutZeroDisablesTimeout()
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new DelegateRestRateLimiter(
            async (_, ct) =>
            {
                await Task.Yield();
                entered.TrySetResult();
                using var registration = ct.Register(() => cancelled.TrySetResult());
                return await release.Task.ConfigureAwait(false);
            }
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time,
                failureModeDeny: true,
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(5000));
        Expect.That(!cancelled.Task.IsCompleted, "timeout zero must not cancel after 5s");
        release.TrySetResult(true);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        Expect.That(handlerRuns == 1, "handler must run after allow");
    }

    /// <summary>rest.json::rest-rate-limit-client-abort-cancels-and-does-not-invoke-handler</summary>
    [Test]
    public async Task Scenario_RestRateLimitClientAbortCancelsAndDoesNotInvokeHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        // After the client aborts, throw a non-OCE so fail-open cannot treat the abort as a let-through.
        var limiter = new DelegateRestRateLimiter(
            async (_, ct) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw new InvalidOperationException("limiter-after-client-abort");
                }
            }
        );
        var handlerRuns = 0;
        var descriptor = new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null);
        var op = new RestOperation(
            "GET",
            "v1/public/welcome",
            descriptor,
            (invocation, _) =>
            {
                Interlocked.Increment(ref handlerRuns);
                invocation.CompleteUnary(Wires.JsonString("welcome"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(new RestValidator())
        {
            RateLimiter = limiter,
            RateLimitTimeout = TimeSpan.Zero,
        };

        using var cts = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/public/welcome";
        context.RequestAborted = cts.Token;

        var restHost = RestHost.Start(options);
        await using var restHostLifetime = restHost.ConfigureAwait(false);
        var handling = RestEndpointRuntime.HandleAsync(context, op, restHost);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);

        var threwCanceled = false;
        try
        {
            await handling.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threwCanceled = true;
        }

        Expect.That(threwCanceled, "expected OperationCanceledException to propagate");
        Expect.That(cancelled.Task.IsCompleted, "limiter must observe cancellation");
        Expect.That(
            handlerRuns == 0,
            "non-OCE after client abort must not fail-open into the handler"
        );
    }
}
