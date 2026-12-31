// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenTransport.Session.AspNetCore.Tests;

/// <summary>
/// One origin source over the application's provider, registered the way <c>AddOpenTransportCors</c> registers it: under
/// the OpenTransport key, resolved from each request's services.
/// </summary>
internal sealed class OriginCase
{
    internal OriginCase(ICorsPolicyProvider appProvider, OriginListCache? cache = null)
    {
        Services = new ServiceCollection()
            .AddKeyedSingleton<ICorsPolicyProvider>(
                OpenTransportOriginSource.AppProviderKey,
                appProvider
            )
            .BuildServiceProvider();
        Source = new OpenTransportOriginSource(
            cache,
            Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenTransportOriginSource>.Instance
        );
    }

    internal IServiceProvider Services { get; }

    internal OpenTransportOriginSource Source { get; }

    /// <summary>A request whose services carry the application's provider.</summary>
    internal HttpContext Context() => new DefaultHttpContext { RequestServices = Services };
}
