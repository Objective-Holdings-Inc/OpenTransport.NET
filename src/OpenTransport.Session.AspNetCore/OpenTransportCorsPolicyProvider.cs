// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// Wraps the application's <see cref="ICorsPolicyProvider"/>. For OpenTransport endpoints it returns no policy, so
/// ASP.NET's CORS middleware passes the request on and OpenTransport answers it (OT-SES-832). Other requests get the
/// application's policy, or the cached database list when one is configured.
/// </summary>
internal sealed class OpenTransportCorsPolicyProvider(
    OpenTransportOriginSource source,
    IOptions<CorsOptions> cors
) : ICorsPolicyProvider
{
    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        if (IsOpenTransportRequest(context))
        {
            return null;
        }

        var isDefault =
            policyName is null
            || string.Equals(policyName, cors.Value.DefaultPolicyName, StringComparison.Ordinal);
        if (isDefault && source.HasConfiguredList)
        {
            return await source
                .PolicyAsync(
                    context,
                    policyName: null,
                    enforceTimeout: true,
                    context.RequestAborted
                )
                .ConfigureAwait(false);
        }

        if (policyName is not null && source.HasConfiguredListFor(policyName))
        {
            return await source
                .PolicyAsync(context, policyName, enforceTimeout: true, context.RequestAborted)
                .ConfigureAwait(false);
        }

        return await source
            .AppPolicyAsync(context, policyName, enforceTimeout: true, context.RequestAborted)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// True only for an endpoint that carries <see cref="OpenTransportEndpointMarker"/>, including the mapped fallback. A
    /// request that matched no endpoint is not OpenTransport's: the application's policy answers it, and an unknown path
    /// keeps its 404 from routing.
    /// </summary>
    private static bool IsOpenTransportRequest(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<OpenTransportEndpointMarker>() is not null;
}
