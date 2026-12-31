// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTransport.Session.AspNetCore;
using OpenTransport.Session.Rest.Tests;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

/// <summary>The shared origin list: refresh, failure, timeout, single load, and the database rows (design sections 2 and 3).</summary>
internal sealed class OriginListCacheTests
{
    private const string App = "https://app.example";
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
    private static readonly IServiceScopeFactory Scopes = new ServiceCollection()
        .BuildServiceProvider()
        .GetRequiredService<IServiceScopeFactory>();

    [Test]
    public async Task LoadsOnceAndServesTheListWithinTheRefreshInterval()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                loads++;
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(30));
        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(loads == 1, $"loads {loads}");
        Expect.That(
            policy is not null && policy.Origins.Contains(App),
            "the loaded list must be served"
        );
    }

    [Test]
    public async Task ReloadsAfterTheRefreshInterval()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                loads++;
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(61));
        _ = await cache.GetAsync(CancellationToken.None);

        Expect.That(loads == 2, $"loads {loads}");
    }

    [Test]
    public async Task AFailedReloadKeepsTheLastGoodList()
    {
        var time = new ManualTimeProvider(Start);
        var fail = false;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                if (fail)
                {
                    throw new InvalidOperationException("database unavailable");
                }

                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        fail = true;
        time.Advance(TimeSpan.FromSeconds(61));
        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(
            policy is not null && policy.Origins.Contains(App),
            "the last good list must stay in use"
        );
        Expect.That(cache.FailureCount == 1, $"failures {cache.FailureCount}");
    }

    [Test]
    public async Task WithNoGoodListAFailureGivesNoListSoEveryBrowserOriginIsRefused()
    {
        var time = new ManualTimeProvider(Start);
        var cache = Create(
            time,
            (_, _, _) => throw new InvalidOperationException("database unavailable")
        );

        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(policy is null, "without a good list there is no policy");
        Expect.That(cache.FailureCount == 1, $"failures {cache.FailureCount}");
    }

    [Test]
    public async Task ASlowReloadTimesOutAndNoSecondLoadStartsWhileTheFirstRuns()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var stuck = new TaskCompletionSource();
        var reloadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var cache = Create(
            time,
            async (_, policy, _) =>
            {
                loads++;
                if (loads == 1)
                {
                    policy.WithOrigins(App);
                    return;
                }

                // The reload is running. Loads start on the thread pool, so the test waits for this line rather than
                // reading the counter at a point where the reload may not have begun yet.
                reloadStarted.TrySetResult();
                // Ignores cancellation on purpose: the load keeps running after its caller gives up.
                await stuck.Task;
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(61));
        var first = cache.GetAsync(CancellationToken.None).AsTask();
        await reloadStarted.Task;
        time.Advance(TimeSpan.FromSeconds(5));
        var timedOut = await first;
        var second = cache.GetAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromSeconds(5));
        _ = await second;

        Expect.That(
            timedOut is not null && timedOut.Origins.Contains(App),
            "a timed-out caller gets the last good list"
        );
        Expect.That(
            loads == 2,
            $"a second load must not start while the first runs: loads {loads}"
        );
        Expect.That(
            cache.FailureCount == 1,
            $"a timeout is counted once: failures {cache.FailureCount}"
        );
        stuck.SetResult();
    }

    [Test]
    public async Task HostileOriginsDoNotCauseExtraLoads()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                loads++;
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );
        var testCase = new OriginCase(
            new DefaultCorsPolicyProvider(Options.Create(new CorsOptions())),
            cache
        );

        for (var i = 0; i < 1000; i++)
        {
            _ = await testCase.Source.IsOriginAllowedAsync(
                $"https://h{i}.example",
                null,
                null,
                CancellationToken.None
            );
        }

        Expect.That(loads == 1, $"1,000 hostile origins must cause one load: loads {loads}");
    }

    [Test]
    public async Task DatabaseRowsAreReducedToOriginsAndBadRowsAreSkipped()
    {
        var time = new ManualTimeProvider(Start);
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                policy.WithOrigins(
                    "https://App.Example:443/login",
                    "ftp://files.example",
                    "not a url",
                    "https://xn--bcher-kva.example:8443/x"
                );
                return ValueTask.CompletedTask;
            }
        );

        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(policy is not null, "the list must load");
        Expect.That(policy!.Origins.Count == 2, $"kept {policy.Origins.Count}");
        Expect.That(
            policy.Origins.Contains(App),
            "the default port is removed and the host lower-cased"
        );
        Expect.That(
            policy.Origins.Contains("https://xn--bcher-kva.example:8443"),
            "a non-default port is kept"
        );
    }

    // B2: the load function runs on its own thread, so a function that blocks before its first await holds no lock.
    [Test]
    public async Task ASynchronousLoadDoesNotHoldUpOtherCallers()
    {
        var time = new ManualTimeProvider(Start);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                // Blocks the thread before any await, as a synchronous query or EF's first model build does.
                entered.Set();
                release.Wait(CancellationToken.None);
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );
        var first = Task.Run(() => cache.GetAsync(CancellationToken.None).AsTask());
        Task<CorsPolicy?>? other = null;
        try
        {
            Expect.That(entered.Wait(TimeSpan.FromSeconds(5)), "the load must start");
            var timers = time.TimersCreated;
            other = Task.Run(() => cache.GetAsync(CancellationToken.None).AsTask());
            Expect.That(
                await EventuallyAsync(() => time.TimersCreated > timers, TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false),
                "a second caller must reach its wait while the load is blocked"
            );
            time.Advance(TimeSpan.FromSeconds(5));
            Expect.That(
                await CompletesWithin(other, TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                "a second caller must not wait on the cache lock held by the load"
            );
        }
        finally
        {
            release.Set();
            await first.ConfigureAwait(false);
            if (other is not null)
            {
                await other.ConfigureAwait(false);
            }
        }
    }

    // S2: after a load has timed out, a caller gets the last good list at once, not after another 5 seconds.
    [Test]
    public async Task ACallerAfterATimedOutLoadGetsTheLastGoodListAtOnce()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = Create(
            time,
            async (_, policy, _) =>
            {
                loads++;
                if (loads == 1)
                {
                    policy.WithOrigins(App);
                    return;
                }

                started.TrySetResult();
                // Ignores cancellation on purpose: the load keeps running after its caller gives up.
                await stuck.Task.ConfigureAwait(false);
            }
        );

        try
        {
            _ = await cache.GetAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(61));
            var timedOut = cache.GetAsync(CancellationToken.None).AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            time.Advance(TimeSpan.FromSeconds(5));
            var answer = await timedOut.ConfigureAwait(false);
            var next = cache.GetAsync(CancellationToken.None);

            Expect.That(
                answer is not null && answer.Origins.Contains(App),
                "a timed-out caller gets the last good list"
            );
            Expect.That(
                next.IsCompletedSuccessfully,
                "a caller after a timed-out load must not wait another 5 seconds"
            );
        }
        finally
        {
            stuck.TrySetResult();
        }
    }

    // N2: one timeout is one failure, even when the load later ends with the cancellation the timeout caused.
    [Test]
    public async Task ATimedOutLoadThatEndsWithCancellationIsCountedOnce()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = Create(
            time,
            async (_, policy, cancellation) =>
            {
                loads++;
                if (loads == 1)
                {
                    policy.WithOrigins(App);
                    return;
                }

                started.TrySetResult();
                // Honours cancellation: the load ends with OperationCanceledException when the timeout fires.
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(61));
        var timedOut = cache.GetAsync(CancellationToken.None).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(5));
        _ = await timedOut.ConfigureAwait(false);
        // Waits for the timed-out load to end when it still runs, so its outcome is counted before the check.
        _ = await cache.GetAsync(CancellationToken.None);

        Expect.That(
            cache.FailureCount == 1,
            $"a timeout is counted once: failures {cache.FailureCount}"
        );
    }

    // N3: the list's age is measured on a monotonic clock, so a wall clock set backwards cannot extend it.
    [Test]
    public async Task AWallClockSetBackwardsDoesNotExtendTheListsLife()
    {
        var time = new ManualTimeProvider(Start);
        var loads = 0;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                loads++;
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );

        _ = await cache.GetAsync(CancellationToken.None);
        time.StepWallClock(TimeSpan.FromHours(-2));
        time.Advance(TimeSpan.FromSeconds(61));
        _ = await cache.GetAsync(CancellationToken.None);

        Expect.That(loads == 2, $"a backwards wall clock must not stop the refresh: loads {loads}");
    }

    // S7: a database row of a wildcard subdomain is kept, and matches only the subdomains (design section 2).
    [Test]
    public async Task WildcardRowsAreKeptAndOnlyTheirSubdomainsAreAllowed()
    {
        var time = new ManualTimeProvider(Start);
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                policy.SetIsOriginAllowedToAllowWildcardSubdomains();
                policy.WithOrigins("https://*.Example.com", "http://*.dev.example.com:8080");
                return ValueTask.CompletedTask;
            }
        );

        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(policy is not null, "the list must load");
        foreach (
            var origin in new[]
            {
                "https://app.example.com",
                "https://a.b.example.com",
                "https://xn--mnchen-3ya.example.com",
                "http://ui.dev.example.com:8080",
            }
        )
        {
            Expect.That(policy!.IsOriginAllowed(origin), $"a wildcard row must allow {origin}");
        }

        foreach (
            var origin in new[]
            {
                "https://example.com",
                "https://evil-example.com",
                "https://notexample.com",
                "https://example.com.evil.com",
                "http://app.example.com",
                "https://app.example.com:8443",
                "http://ui.dev.example.com",
                "http://dev.example.com:8080",
            }
        )
        {
            Expect.That(
                !policy!.IsOriginAllowed(origin),
                $"a look-alike or apex must be refused: {origin}"
            );
        }
    }

    // S8: a scoped service that is only IAsyncDisposable is disposed asynchronously, so the load still succeeds.
    [Test]
    public async Task AnAsyncDisposableScopedServiceDoesNotFailTheLoad()
    {
        var services = new ServiceCollection();
        services.AddScoped<AsyncOnlyService>();
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var time = new ManualTimeProvider(Start);
        var cache = new OriginListCache(
            scopes,
            (provider, policy, cancellationToken) =>
            {
                _ = provider.GetRequiredService<AsyncOnlyService>();
                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(60),
            time,
            NullLogger.Instance,
            CancellationToken.None
        );

        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(
            policy is not null && policy.Origins.Contains(App),
            "a list that uses an async-only scoped service must load"
        );
        Expect.That(cache.FailureCount == 0, $"failures {cache.FailureCount}");
    }

    [Test]
    public async Task ARecoveredLoadIsServedOnceTheRetryDelayPasses()
    {
        var time = new ManualTimeProvider(Start);
        var fail = true;
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                if (fail)
                {
                    throw new InvalidOperationException("database unavailable");
                }

                policy.WithOrigins(App);
                return ValueTask.CompletedTask;
            }
        );

        Expect.That(
            await cache.GetAsync(CancellationToken.None) is null,
            "without a good list there is no policy"
        );
        fail = false;
        time.Advance(TimeSpan.FromSeconds(4));
        Expect.That(
            await cache.GetAsync(CancellationToken.None) is null,
            "the retry waits for the retry delay"
        );
        time.Advance(TimeSpan.FromSeconds(1));
        var policy = await cache.GetAsync(CancellationToken.None);

        Expect.That(
            policy is not null && policy.Origins.Contains(App),
            "the list must recover once the retry delay has passed"
        );
        Expect.That(cache.FailureCount == 1, $"failures {cache.FailureCount}");
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Created by the service container.")]
    private sealed class AsyncOnlyService : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition, TimeSpan window)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(window.TotalSeconds * Stopwatch.Frequency);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                return false;
            }

            await Task.Delay(1).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task<bool> CompletesWithin(Task task, TimeSpan window)
    {
        var delay = Task.Delay(window);
        if (ReferenceEquals(await Task.WhenAny(task, delay).ConfigureAwait(false), delay))
        {
            return false;
        }

        await task.ConfigureAwait(false);
        return true;
    }

    // B2: a query containing "://*." must not crash TryNormalizeRow with ArgumentOutOfRangeException,
    // and wildcard IPv4/IPv6 rows must be rejected instead of kept.
    [Test]
    public async Task MalformedWildcardRowsAndLiteralStarAreSkippedWithoutCrashingTheLoad()
    {
        var time = new ManualTimeProvider(Start);
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                policy.WithOrigins(
                    "https://a.example/?u=://*.b",
                    "https://*.[::1]",
                    "https://*.127.0.0.1",
                    "*",
                    App
                );
                return ValueTask.CompletedTask;
            }
        );

        var loaded = await cache.GetAsync(CancellationToken.None);

        Expect.That(loaded is not null, "the load must succeed despite malformed wildcard rows");
        // "https://a.example/?u=://*.b" is a valid URL whose origin is "https://a.example" (query is dropped).
        // Wildcard IP literals and literal "*" are skipped.
        Expect.That(
            loaded!.Origins.Count == 2
                && loaded.Origins.Contains("https://a.example")
                && loaded.Origins.Contains(App),
            $"only the valid origins must be kept, got [{string.Join(", ", loaded.Origins)}]"
        );
        Expect.That(cache.FailureCount == 0, $"failures {cache.FailureCount}");
    }

    // B1: a single DB row "*" must be logged and skipped, never turning into AllowAnyOrigin.
    [Test]
    public async Task SingleLiteralStarRowIsSkippedAndAllowsNoOrigins()
    {
        var time = new ManualTimeProvider(Start);
        var cache = Create(
            time,
            (_, policy, _) =>
            {
                policy.WithOrigins("*");
                return ValueTask.CompletedTask;
            }
        );

        var loaded = await cache.GetAsync(CancellationToken.None);

        Expect.That(loaded is not null, "the load must succeed");
        Expect.That(!loaded!.AllowAnyOrigin, "a single DB row '*' must not set AllowAnyOrigin");
        Expect.That(
            loaded.Origins.Count == 0,
            $"expected 0 origins, got [{string.Join(", ", loaded.Origins)}]"
        );
    }

    // S3: OnLoadTimeout must release _gate before calling cancellation.Cancel(), so a registered callback
    // running synchronously on Cancel() cannot deadlock against the cache gate.
    [Test]
    public async Task OnLoadTimeoutReleasesGateBeforeCancelling()
    {
        var time = new ManualTimeProvider(Start);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        OriginListCache? cache = null;
        cache = Create(
            time,
            async (_, policy, ct) =>
            {
                using var reg = ct.Register(() =>
                {
                    // S5/S3: actually contend on _gate by calling GetAsync on another thread inside Cancel().
                    var probe = Task.Run(() => cache!.GetAsync(CancellationToken.None).AsTask());
                    if (probe.Wait(TimeSpan.FromSeconds(2)))
                    {
                        callbackReturned.TrySetResult();
                    }
                });
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                policy.WithOrigins(App);
            }
        );

        var getTask = cache.GetAsync(CancellationToken.None).AsTask();
        Expect.That(
            await CompletesWithin(entered.Task, TimeSpan.FromSeconds(5)),
            "load must start"
        );
        time.Advance(OriginListCache.LoadTimeout);
        var result = await getTask;

        Expect.That(result is null, "first load timed out with no good list");
        Expect.That(callbackReturned.Task.IsCompletedSuccessfully, "timeout callback ran cleanly");
        Expect.That(cache.FailureCount == 1, $"expected 1 failure, got {cache.FailureCount}");
    }

    private static OriginListCache Create(
        ManualTimeProvider time,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configure
    ) =>
        new(
            Scopes,
            configure,
            TimeSpan.FromSeconds(60),
            time,
            NullLogger.Instance,
            CancellationToken.None
        );
}
