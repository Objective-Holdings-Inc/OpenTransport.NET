// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// One process-wide list of allowed browser origins, built by the application's configure function. A refresh starts
/// at most once at a time, and a caller waits at most <see cref="LoadTimeout"/>. A failed or slow load keeps the last
/// good list (with no time limit); with no good list yet, the answer is no list (every browser origin is refused).
/// </summary>
internal sealed partial class OriginListCache
{
    internal static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly Func<
        IServiceProvider,
        CorsPolicyBuilder,
        CancellationToken,
        ValueTask
    > _configure;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationToken _shutdown;

    // Timestamps come from TimeProvider.GetTimestamp, so a wall clock stepped backwards cannot extend a list's life.
    private CorsPolicy? _good;
    private long _goodAt;
    private long? _failedAt;
    private Task<CorsPolicy?>? _inFlight;
    private LoadRun? _inFlightRun;
    private long _failures;

    internal OriginListCache(
        IServiceScopeFactory scopes,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configure,
        TimeSpan refreshInterval,
        TimeProvider time,
        ILogger logger,
        CancellationToken shutdown
    )
    {
        _scopes = scopes;
        _configure = configure;
        _refreshInterval = refreshInterval;
        _time = time;
        _logger = logger;
        _shutdown = shutdown;
    }

    /// <summary>Failed and timed-out loads so far.</summary>
    internal long FailureCount => Interlocked.Read(ref _failures);

    /// <summary>
    /// The current policy. A caller that needs a reload waits for it, up to <see cref="LoadTimeout"/>, and then gets
    /// the last good policy. Cancelling the caller's token ends only that caller's wait.
    /// </summary>
    internal async ValueTask<CorsPolicy?> GetAsync(CancellationToken cancellationToken)
    {
        Task<CorsPolicy?> load;
        lock (_gate)
        {
            if (_good is not null && _time.GetElapsedTime(_goodAt) < _refreshInterval)
            {
                return _good;
            }

            if (_inFlight is { IsCompleted: true })
            {
                _inFlight = null;
                _inFlightRun = null;
            }

            if (_inFlight is null)
            {
                if (_failedAt is { } failedAt && _time.GetElapsedTime(failedAt) < RetryDelay)
                {
                    return _good;
                }

                var run = new LoadRun();
                _inFlightRun = run;
                _inFlight = Task.Run(() => LoadAsync(run));
            }
            else if (_inFlightRun!.TimedOut)
            {
                // The load already timed out and was counted; callers get the last good list at once.
                return _good;
            }

            load = _inFlight;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = Task.Delay(LoadTimeout, _time, delayCts.Token);
        var finished = await Task.WhenAny(load, timeout).ConfigureAwait(false);
        if (ReferenceEquals(finished, load))
        {
            await delayCts.CancelAsync().ConfigureAwait(false);
            return await load.ConfigureAwait(false);
        }

        // A cancelled caller ends here. A caller whose wait ran out gets the last good list; the load's own timer
        // counts the timeout.
        await timeout.ConfigureAwait(false);
        lock (_gate)
        {
            return _good;
        }
    }

    // The load runs off the gate, so a slow configure function never holds the lock that every caller takes.
    private async Task<CorsPolicy?> LoadAsync(LoadRun run)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
        var timer = _time.CreateTimer(
            _ => OnLoadTimeout(run, cancellation),
            null,
            LoadTimeout,
            Timeout.InfiniteTimeSpan
        );
        try
        {
            var policy = await BuildAsync(cancellation.Token).ConfigureAwait(false);
            KeepUsableOrigins(policy);
            lock (_gate)
            {
                run.Settled = true;
                _good = policy;
                _goodAt = _time.GetTimestamp();
                _failedAt = null;
            }

            return policy;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failed(run, exception);
        }
        catch (OperationCanceledException exception)
        {
            // An OperationCanceledException caused by this load's own timeout is already counted by OnLoadTimeout.
            return Failed(run, exception);
        }
        finally
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The scope is disposed on this load's own await, so the disposal does not capture the caller's context.
    private async Task<CorsPolicy> BuildAsync(CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();
        try
        {
            var builder = new CorsPolicyBuilder();
            await _configure(scope.ServiceProvider, builder, cancellationToken)
                .ConfigureAwait(false);
            return builder.Build();
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Runs once per load: when the load outlives LoadTimeout, the timeout is counted and logged under the gate, then
    // the gate is released before cancellation.Cancel() runs so callbacks cannot deadlock against it.
    private void OnLoadTimeout(LoadRun run, CancellationTokenSource cancellation)
    {
        lock (_gate)
        {
            if (run.Settled)
            {
                return;
            }

            run.Settled = true;
            run.TimedOut = true;
            _failedAt = _time.GetTimestamp();
            Interlocked.Increment(ref _failures);
            LoadTimedOut(_logger, LoadTimeout.TotalSeconds);
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The load finished between releasing the gate and calling Cancel.
        }
        catch (AggregateException exception)
        {
            LoadTimeoutCancelFailed(_logger, exception);
        }
    }

    // A failed load is logged and counted, and the last good list stays in use. It is not hidden: the log line and
    // FailureCount show it. A load that the timer already counted is not counted again.
    private CorsPolicy? Failed(LoadRun run, Exception exception)
    {
        lock (_gate)
        {
            if (run.Settled)
            {
                return _good;
            }

            run.Settled = true;
            _failedAt = _time.GetTimestamp();
            Interlocked.Increment(ref _failures);
            LoadFailed(_logger, exception);
            return _good;
        }
    }

    /// <summary>
    /// Database URLs are reduced to origins; a row that is not an http or https URL (including a literal <c>*</c> row,
    /// even as the sole row) is logged and skipped, so one bad row cannot open the service or lock out every app. A
    /// wildcard row (<c>https://*.example.com</c>) keeps its wildcard.
    /// </summary>
    private void KeepUsableOrigins(CorsPolicy policy)
    {
        var kept = new List<string>(policy.Origins.Count);
        foreach (var origin in policy.Origins)
        {
            if (TryNormalizeRow(origin, out var normalized))
            {
                kept.Add(normalized);
            }
            else
            {
                OriginSkipped(_logger, origin);
            }
        }

        policy.Origins.Clear();
        foreach (var origin in kept)
        {
            policy.Origins.Add(origin);
        }
    }

    private static bool TryNormalizeRow(string row, out string normalized)
    {
        const string HttpWildcard = "http://*.";
        const string HttpsWildcard = "https://*.";
        int schemeLength;
        int wildcardLength;
        if (row.StartsWith(HttpWildcard, StringComparison.OrdinalIgnoreCase))
        {
            schemeLength = 7;
            wildcardLength = HttpWildcard.Length;
        }
        else if (row.StartsWith(HttpsWildcard, StringComparison.OrdinalIgnoreCase))
        {
            schemeLength = 8;
            wildcardLength = HttpsWildcard.Length;
        }
        else
        {
            return OriginText.TryNormalize(row, out normalized);
        }

        var scheme = row[..schemeLength];
        var remainder = row[wildcardLength..];
        var hostEnd = remainder.IndexOfAny(['/', '?', '#', ':']);
        var hostPart = hostEnd < 0 ? remainder : remainder[..hostEnd];
        if (
            hostPart.Length == 0
            || hostPart.Contains('[', StringComparison.Ordinal)
            || hostPart.Contains(']', StringComparison.Ordinal)
            || IPAddress.TryParse(hostPart, out _)
        )
        {
            normalized = string.Empty;
            return false;
        }

        if (!OriginText.TryNormalize(scheme + remainder, out var canonical))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = canonical[..schemeLength] + "*." + canonical[schemeLength..];
        return true;
    }

    private sealed class LoadRun
    {
        // Guarded by the cache's gate. Settled is set by whichever of the load, its timer or a failure ends it first.
        internal bool Settled;
        internal bool TimedOut;
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "The OpenTransport allowed-origin list could not be loaded; the last good list stays in use."
    )]
    private static partial void LoadFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Error,
        Message = "The OpenTransport allowed-origin list did not load within {Seconds} seconds; the last good list stays in use."
    )]
    private static partial void LoadTimedOut(ILogger logger, double seconds);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Skipped an allowed-origin entry that is not an http or https origin: {Origin}"
    )]
    private static partial void OriginSkipped(ILogger logger, string origin);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Error,
        Message = "A callback failed while cancelling a timed-out OpenTransport allowed-origin list load."
    )]
    private static partial void LoadTimeoutCancelFailed(ILogger logger, Exception exception);
}
