// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// Refuses to start when a configured policy conflicts with a static CORS policy of the same name, when an unknown
/// named CORS policy is bound without a custom <see cref="ICorsPolicyProvider"/>, when a CORS policy provider is
/// registered after <c>AddOpenTransportCors</c> (it would replace the OpenTransport wrapper), or when an OpenTransport
/// endpoint carries a CORS policy (RequireCors, EnableCors or DisableCors).
/// </summary>
internal sealed class OpenTransportCorsStartupCheck(
    IOptions<CorsOptions> cors,
    OpenTransportCorsRegistration registration,
    IServiceScopeFactory scopes,
    IEnumerable<EndpointDataSource> endpoints
) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            var provider = scope.ServiceProvider.GetRequiredService<ICorsPolicyProvider>();
            if (provider is not OpenTransportCorsPolicyProvider)
            {
                throw new InvalidOperationException(
                    "An ICorsPolicyProvider is registered after AddOpenTransportCors and replaces the OpenTransport provider. "
                        + "Register the application's provider before AddOpenTransportCors; it is still used for other requests."
                );
            }
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }

        if (registration.ConfigurePolicy is not null)
        {
            var name = cors.Value.DefaultPolicyName;
            if (!string.IsNullOrEmpty(name) && cors.Value.GetPolicy(name) is not null)
            {
                throw new InvalidOperationException(
                    "AddOpenTransportCors(configurePolicy) and a static default CORS policy are both configured. "
                        + "Use one: move the fixed origins into the configure function."
                );
            }

            if (!string.IsNullOrEmpty(name) && registration.NamedPolicies.ContainsKey(name))
            {
                throw new InvalidOperationException(
                    $"AddOpenTransportCors(configurePolicy) and AddOpenTransportCors(\"{name}\", configurePolicy) both target the default CORS policy name '{name}'. "
                        + "Use one, or choose a different policy name."
                );
            }
        }

        foreach (var named in registration.NamedPolicies.Keys)
        {
            if (cors.Value.GetPolicy(named) is not null)
            {
                throw new InvalidOperationException(
                    $"AddOpenTransportCors(\"{named}\", configurePolicy) and a static CORS policy named '{named}' are both configured. "
                        + "Use one: move the fixed origins into the configure function."
                );
            }
        }

        ValidateBoundPolicyNames(cors.Value, registration);
    }

    internal static void ValidatePolicyName(
        CorsOptions corsOptions,
        OpenTransportCorsRegistration registration,
        string policyName
    )
    {
        if (registration.HasCustomAppProvider)
        {
            return;
        }

        if (
            !registration.NamedPolicies.ContainsKey(policyName)
            && corsOptions.GetPolicy(policyName) is null
        )
        {
            throw new InvalidOperationException(
                $"The CORS policy '{policyName}' bound to an OpenTransport service is not registered. "
                    + "Register it with AddOpenTransportCors(policyName, configurePolicy) or AddCors(o => o.AddPolicy(policyName, ...))."
            );
        }
    }

    internal static void ValidateBoundPolicyNames(
        CorsOptions corsOptions,
        OpenTransportCorsRegistration registration
    )
    {
        if (registration.HasCustomAppProvider)
        {
            return;
        }

        foreach (var policyName in registration.BoundPolicyNames.Keys)
        {
            ValidatePolicyName(corsOptions, registration, policyName);
        }
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        ValidateBoundPolicyNames(cors.Value, registration);
        foreach (var endpoint in endpoints.SelectMany(static source => source.Endpoints))
        {
            if (
                endpoint.Metadata.GetMetadata<OpenTransportEndpointMarker>() is not null
                && endpoint.Metadata.GetMetadata<ICorsMetadata>() is not null
            )
            {
                throw new InvalidOperationException(
                    $"A CORS policy (RequireCors, EnableCors or DisableCors) is set on the OpenTransport endpoint '{endpoint.DisplayName}'. "
                        + "OpenTransport answers browser origins from the one list; remove the CORS policy from that endpoint."
                );
            }
        }

        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
