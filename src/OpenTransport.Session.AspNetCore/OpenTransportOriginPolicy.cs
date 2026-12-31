// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// <see cref="IOpenTransportOriginPolicy"/> over the CORS registration. With a context (REST and WebSocket) the
/// application's provider sees the real request. WebTransport has no HttpContext, so without a configured database list
/// a synthetic request to the server's own origin is built in a scope of its own, and the application's provider
/// answers for it (design section 2).
/// </summary>
internal sealed class OpenTransportOriginPolicy(
    OpenTransportOriginSource source,
    HttpContext? context,
    string? policyName = null
) : IOpenTransportOriginPolicy
{
    public async ValueTask<bool> IsAllowedAsync(
        SessionConnectRequest request,
        CancellationToken cancellationToken
    )
    {
        if (request.Origin is not { } origin)
        {
            return true;
        }

        if (context is not null || source.HasConfiguredListFor(policyName))
        {
            return await source
                .IsOriginAllowedAsync(
                    origin,
                    request.OwnOrigin,
                    context,
                    policyName,
                    enforceTimeout: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var scope = source.Scopes.CreateAsyncScope();
        try
        {
            var synthetic = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                RequestAborted = cancellationToken,
            };
            synthetic.Request.Method = HttpMethods.Get;
            synthetic.Request.Path = request.Path;
            synthetic.Request.Headers["Origin"] = origin;
            if (
                request.OwnOrigin is { } own
                && Uri.TryCreate(own, UriKind.Absolute, out var ownUri)
            )
            {
                synthetic.Request.Scheme = ownUri.Scheme;
                synthetic.Request.Host = new HostString(ownUri.Host, ownUri.Port);
            }

            // On the WebTransport synthetic-context path, OriginWaitGate enforces the timeout and holds the waiter
            // place until this task ends, so the scope stays alive until provider.GetPolicyAsync finishes.
            return await source
                .IsOriginAllowedAsync(
                    origin,
                    request.OwnOrigin,
                    synthetic,
                    policyName,
                    enforceTimeout: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }
}
