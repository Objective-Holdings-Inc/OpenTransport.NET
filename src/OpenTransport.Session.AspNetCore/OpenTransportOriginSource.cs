// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// The one answer to "is this browser origin allowed": the server's own origin, then the cached database list for the
/// named (or default) policy when configured, else the application's ASP.NET CORS policy.
/// </summary>
internal sealed partial class OpenTransportOriginSource(
    OriginListCache? cache,
    IReadOnlyDictionary<string, OriginListCache> namedCaches,
    IServiceScopeFactory scopes,
    ILogger logger
)
{
    internal OpenTransportOriginSource(
        OriginListCache? cache,
        IServiceScopeFactory scopes,
        ILogger logger
    )
        : this(
            cache,
            new Dictionary<string, OriginListCache>(StringComparer.Ordinal),
            scopes,
            logger
        ) { }

    /// <summary>
    /// The key the application's own <c>ICorsPolicyProvider</c> registration is kept under, so OpenTransport can call it
    /// while the container resolves the OpenTransport wrapper for <c>ICorsPolicyProvider</c>.
    /// </summary>
    internal const string AppProviderKey = "OpenTransport.AppCorsPolicyProvider";

    /// <summary>How long the application's provider may take before the check refuses the origin.</summary>
    private static readonly TimeSpan ProviderTimeout = OriginListCache.LoadTimeout;

    /// <summary>True when the application configured the default database list.</summary>
    internal bool HasConfiguredList => cache is not null;

    /// <summary>True when the application configured a database list for <paramref name="policyName"/>.</summary>
    internal bool HasConfiguredListFor(string? policyName) =>
        policyName is null ? cache is not null : namedCaches.ContainsKey(policyName);

    /// <summary>Creates the scope a WebTransport origin check runs in, so a custom provider gets scoped services.</summary>
    internal IServiceScopeFactory Scopes => scopes;

    /// <summary>
    /// The policy ASP.NET would use for <paramref name="policyName"/>, from the application's own provider. When
    /// <paramref name="enforceTimeout"/> is true, a provider that does not answer within 5 seconds throws
    /// <see cref="TimeoutException"/>, which refuses the origin, and any late fault on the abandoned task is observed.
    /// WebTransport's synthetic-context path sets <paramref name="enforceTimeout"/> to false so <c>OriginWaitGate</c>
    /// holds the place and DI scope until the provider call actually ends.
    /// </summary>
    internal async Task<CorsPolicy?> AppPolicyAsync(
        HttpContext context,
        string? policyName,
        bool enforceTimeout = true,
        CancellationToken cancellationToken = default
    )
    {
        var provider = context.RequestServices.GetRequiredKeyedService<ICorsPolicyProvider>(
            AppProviderKey
        );
        var call = provider.GetPolicyAsync(context, policyName);
        if (!enforceTimeout)
        {
            return await call.ConfigureAwait(false);
        }

        CancellationTokenSource? linked = null;
        var effectiveToken = context.RequestAborted;
        if (cancellationToken.CanBeCanceled && cancellationToken != context.RequestAborted)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                cancellationToken
            );
            effectiveToken = linked.Token;
        }

        try
        {
            return await call.WaitAsync(ProviderTimeout, effectiveToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveFault(call);
            ProviderTimedOut(logger, ProviderTimeout.TotalSeconds);
            throw;
        }
        catch (OperationCanceledException)
        {
            ObserveFault(call);
            throw;
        }
        finally
        {
            linked?.Dispose();
        }
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }

            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// The policy for <paramref name="policyName"/> (or the default policy when null): the cached database list if
    /// configured, else the application's policy from its own provider. Without a configured list the context is
    /// required; WebTransport supplies a synthetic one.
    /// </summary>
    internal async ValueTask<CorsPolicy?> PolicyAsync(
        HttpContext? context,
        string? policyName,
        bool enforceTimeout,
        CancellationToken cancellationToken
    )
    {
        if (policyName is not null && namedCaches.TryGetValue(policyName, out var namedCache))
        {
            return await namedCache.GetAsync(cancellationToken).ConfigureAwait(false);
        }

        if (policyName is null && cache is not null)
        {
            return await cache.GetAsync(cancellationToken).ConfigureAwait(false);
        }

        var requestContext =
            context
            ?? throw new InvalidOperationException("A CORS policy check needs an HttpContext.");
        return await AppPolicyAsync(requestContext, policyName, enforceTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The default policy: the cached database list if configured, else the application's default policy from its own
    /// provider. Without a configured list the context is required; WebTransport supplies a synthetic one.
    /// </summary>
    internal ValueTask<CorsPolicy?> DefaultPolicyAsync(
        HttpContext? context,
        CancellationToken cancellationToken
    ) => PolicyAsync(context, policyName: null, enforceTimeout: true, cancellationToken);

    /// <summary>
    /// Whether a browser origin may use OpenTransport for the default policy.
    /// </summary>
    internal ValueTask<bool> IsOriginAllowedAsync(
        string origin,
        string? ownOrigin,
        HttpContext? context,
        CancellationToken cancellationToken
    ) =>
        IsOriginAllowedAsync(
            origin,
            ownOrigin,
            context,
            policyName: null,
            enforceTimeout: true,
            cancellationToken
        );

    /// <summary>
    /// Whether a browser origin may use OpenTransport for <paramref name="policyName"/> (default policy when null). A
    /// request with no Origin is never refused here; callers decide that. An http or https origin must be in the
    /// canonical form browsers send (lower case, no default port, no path, IDN as xn--): anything else is refused, as
    /// is <c>*</c> or an origin with white space or control characters. Other origins, such as
    /// <c>capacitor://localhost</c> or <c>null</c>, match only exactly. The own origin is allowed without a list entry.
    /// </summary>
    internal async ValueTask<bool> IsOriginAllowedAsync(
        string origin,
        string? ownOrigin,
        HttpContext? context,
        string? policyName,
        bool enforceTimeout,
        CancellationToken cancellationToken
    )
    {
        if (
            origin.Length == 0
            || origin == "*"
            || origin.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))
        )
        {
            return false;
        }

        var httpOrigin =
            origin.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
        if (httpOrigin)
        {
            if (
                !OriginText.TryNormalize(origin, out var canonical)
                || !string.Equals(canonical, origin, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (ownOrigin is not null && string.Equals(origin, ownOrigin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        var policy = await PolicyAsync(context, policyName, enforceTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (policy is null)
        {
            return false;
        }

        return (httpOrigin && policy.AllowAnyOrigin) || policy.IsOriginAllowed(origin);
    }

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Error,
        Message = "The application's CORS policy provider did not answer within {Seconds} seconds; the origin is refused."
    )]
    private static partial void ProviderTimedOut(ILogger logger, double seconds);
}
