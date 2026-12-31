// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTransport.Session;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// Registers the allowed browser origin lists that REST, WebSocket and WebTransport use. ASP.NET's CORS policy is the
/// list: a static list comes from <c>AddCors</c>, and a database list from the configure overloads.
/// </summary>
public static class OpenTransportCorsServiceCollectionExtensions
{
    /// <summary>
    /// Uses the application's ASP.NET CORS configuration (<c>AddCors</c>) as the list. The generated
    /// <c>Add{Service}</c> calls this, so applications normally do not.
    /// </summary>
    public static IServiceCollection AddOpenTransportCors(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return Register(services, policyName: null, configurePolicy: null, refreshInterval: null);
    }

    /// <summary>
    /// Builds the default list from <paramref name="configurePolicy"/>, which runs in its own service scope, is
    /// disposed when it returns, and can use any registered service. The list is cached per process and refreshed every
    /// 60 seconds. A load that fails or takes more than 5 seconds keeps the last good list. Configuring this and a
    /// static default CORS policy is a startup error. Database-loaded origins are normalized and literal <c>*</c> rows
    /// are logged and skipped; use static <c>AddCors</c> or <c>SetIsOriginAllowed</c> for programmatic allow-all.
    /// </summary>
    public static IServiceCollection AddOpenTransportCors(
        this IServiceCollection services,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configurePolicy
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configurePolicy);
        return Register(services, policyName: null, configurePolicy, refreshInterval: null);
    }

    /// <summary>
    /// Builds the default list from <paramref name="configurePolicy"/>, which runs in its own service scope, is
    /// disposed when it returns, and can use any registered service. The list is cached per process and refreshed every
    /// <paramref name="refreshInterval"/>. A load that fails or takes more than 5 seconds keeps the last good list.
    /// Configuring this and a static default CORS policy is a startup error.
    /// </summary>
    public static IServiceCollection AddOpenTransportCors(
        this IServiceCollection services,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configurePolicy,
        TimeSpan refreshInterval
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configurePolicy);
        ValidateRefreshInterval(refreshInterval);
        return Register(services, policyName: null, configurePolicy, refreshInterval);
    }

    /// <summary>
    /// Builds a named allowed-origin list from <paramref name="configurePolicy"/> with its own cache and the default
    /// 60-second refresh schedule, independent of the default policy and other named policies. Configuring the same
    /// <paramref name="policyName"/> twice throws <see cref="InvalidOperationException"/>; configuring it alongside a
    /// static CORS policy of the same name is a startup error.
    /// </summary>
    public static IServiceCollection AddOpenTransportCors(
        this IServiceCollection services,
        string policyName,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configurePolicy
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        ArgumentNullException.ThrowIfNull(configurePolicy);
        return Register(services, policyName, configurePolicy, refreshInterval: null);
    }

    /// <summary>
    /// Builds a named allowed-origin list from <paramref name="configurePolicy"/> with its own cache and
    /// <paramref name="refreshInterval"/>, independent of the default policy and other named policies. Configuring the
    /// same <paramref name="policyName"/> twice throws <see cref="InvalidOperationException"/>; configuring it
    /// alongside a static CORS policy of the same name is a startup error.
    /// </summary>
    public static IServiceCollection AddOpenTransportCors(
        this IServiceCollection services,
        string policyName,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configurePolicy,
        TimeSpan refreshInterval
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        ArgumentNullException.ThrowIfNull(configurePolicy);
        ValidateRefreshInterval(refreshInterval);
        return Register(services, policyName, configurePolicy, refreshInterval);
    }

    /// <summary>
    /// Binds an OpenTransport service (identified by <paramref name="serviceId"/>) to the named CORS policy
    /// <paramref name="policyName"/>. Binding the same service twice with different policy names throws
    /// <see cref="InvalidOperationException"/>. When no custom <see cref="ICorsPolicyProvider"/> is registered, an
    /// unknown <paramref name="policyName"/> fails fast at startup.
    /// </summary>
    public static IServiceCollection BindOpenTransportCorsPolicy(
        this IServiceCollection services,
        string serviceId,
        string policyName
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        var registration = EnsureRegistered(services);
        if (
            registration.ServicePolicyNames.TryGetValue(serviceId, out var existing)
            && !string.Equals(existing, policyName, StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Service '{serviceId}' is already bound to CORS policy '{existing}' and cannot also be bound to '{policyName}'."
            );
        }

        registration.ServicePolicyNames[serviceId] = policyName;
        registration.BoundPolicyNames.TryAdd(policyName, 0);
        return services;
    }

    /// <summary>
    /// Returns the CORS policy name bound to <paramref name="serviceId"/> via
    /// <see cref="BindOpenTransportCorsPolicy"/>, or <see langword="null"/> when none is bound.
    /// </summary>
    public static string? GetOpenTransportCorsPolicyName(
        this IServiceProvider services,
        string serviceId
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        var registration = services.GetService<OpenTransportCorsRegistration>();
        return
            registration is not null
            && registration.ServicePolicyNames.TryGetValue(serviceId, out var policyName)
            ? policyName
            : null;
    }

    /// <summary>
    /// Returns an <see cref="IOpenTransportOriginPolicy"/> for <paramref name="policyName"/> (the default policy when
    /// <see langword="null"/>), or <see langword="null"/> when <paramref name="policyName"/> is <see langword="null"/>
    /// and OpenTransport CORS is not registered. When <paramref name="policyName"/> is non-null, throws
    /// <see cref="ArgumentException"/> if blank, throws <see cref="InvalidOperationException"/> if
    /// <c>AddOpenTransportCors</c> was not registered, and throws <see cref="InvalidOperationException"/> if the named
    /// policy is unknown and no custom <see cref="ICorsPolicyProvider"/> is registered.
    /// </summary>
    public static IOpenTransportOriginPolicy? GetOpenTransportOriginPolicy(
        this IServiceProvider services,
        string? policyName = null
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        if (policyName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        }

        var source = services.GetService<OpenTransportOriginSource>();
        if (source is null)
        {
            if (policyName is not null)
            {
                throw new InvalidOperationException(
                    $"Cannot resolve CORS policy '{policyName}' because AddOpenTransportCors() has not been called."
                );
            }

            return null;
        }

        if (policyName is null)
        {
            return services.GetService<IOpenTransportOriginPolicy>()
                ?? new OpenTransportOriginPolicy(source, context: null);
        }

        var registration = services.GetService<OpenTransportCorsRegistration>();
        var corsOptions = services.GetService<IOptions<CorsOptions>>()?.Value;
        if (registration is not null && corsOptions is not null)
        {
            OpenTransportCorsStartupCheck.ValidatePolicyName(corsOptions, registration, policyName);
        }

        RecordBoundPolicyName(services, policyName);
        return new OpenTransportOriginPolicy(source, context: null, policyName);
    }

    internal static void RecordBoundPolicyName(IServiceProvider services, string policyName)
    {
        var registration = services.GetService<OpenTransportCorsRegistration>();
        registration?.BoundPolicyNames.TryAdd(policyName, 0);
    }

    private static void ValidateRefreshInterval(TimeSpan? refreshInterval)
    {
        if (refreshInterval is { } interval && interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(refreshInterval),
                "The refresh interval must be positive."
            );
        }
    }

    private static OpenTransportCorsRegistration EnsureRegistered(IServiceCollection services)
    {
        var registration = services
            .Select(static d => d.ImplementationInstance)
            .OfType<OpenTransportCorsRegistration>()
            .FirstOrDefault();
        if (registration is null)
        {
            registration = new OpenTransportCorsRegistration();
            services.AddCors();
            // The origin list and its refusal logs use ILoggerFactory, and AddCors' own services need ILogger<T>.
            services.AddLogging();
            services.AddSingleton(registration);
            WireServices(services, registration);
            services.AddHostedService<OpenTransportCorsStartupCheck>();
        }

        return registration;
    }

    private static IServiceCollection Register(
        IServiceCollection services,
        string? policyName,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask>? configurePolicy,
        TimeSpan? refreshInterval
    )
    {
        var registration = EnsureRegistered(services);
        if (configurePolicy is not null)
        {
            if (policyName is not null)
            {
                if (
                    !registration.NamedPolicies.TryAdd(
                        policyName,
                        (configurePolicy, refreshInterval ?? TimeSpan.FromSeconds(60))
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"AddOpenTransportCors(\"{policyName}\", configurePolicy) was already called."
                    );
                }
            }
            else
            {
                if (registration.ConfigurePolicy is not null)
                {
                    throw new InvalidOperationException(
                        "AddOpenTransportCors(configurePolicy) was already called."
                    );
                }

                registration.ConfigurePolicy = configurePolicy;
                registration.RefreshInterval = refreshInterval ?? registration.RefreshInterval;
            }
        }
        else if (refreshInterval is not null)
        {
            throw new ArgumentException(
                "A refresh interval needs a configure function.",
                nameof(refreshInterval)
            );
        }

        return services;
    }

    private static void WireServices(
        IServiceCollection services,
        OpenTransportCorsRegistration registration
    )
    {
        // The application's provider (AddCors registers the default one) is kept under a key, so OpenTransport can call
        // it. The wrapper registered below is the one ICorsPolicyProvider resolves to. A provider registered after
        // AddOpenTransportCors is the one that resolves, and the startup check refuses it.
        var appDescriptor = services.Last(static d =>
            !d.IsKeyedService && d.ServiceType == typeof(ICorsPolicyProvider)
        );
        registration.HasCustomAppProvider =
            appDescriptor.ImplementationType != typeof(DefaultCorsPolicyProvider)
            || appDescriptor.ImplementationInstance is not null
            || appDescriptor.ImplementationFactory is not null;
        services.Add(KeyedAppProviderDescriptor(appDescriptor));

        services.AddSingleton<OpenTransportOriginSource>(sp =>
        {
            var namedCaches = new Dictionary<string, OriginListCache>(
                registration.NamedPolicies.Count,
                StringComparer.Ordinal
            );
            foreach (var (name, entry) in registration.NamedPolicies)
            {
                namedCaches[name] = CreateCache(sp, entry.Configure, entry.RefreshInterval);
            }

            return new OpenTransportOriginSource(
                registration.ConfigurePolicy is null
                    ? null
                    : CreateCache(sp, registration.ConfigurePolicy, registration.RefreshInterval),
                namedCaches,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<OpenTransportOriginSource>()
            );
        });
        services.AddSingleton<ICorsPolicyProvider>(sp => new OpenTransportCorsPolicyProvider(
            sp.GetRequiredService<OpenTransportOriginSource>(),
            sp.GetRequiredService<IOptions<CorsOptions>>()
        ));
        services.TryAddSingleton<IOpenTransportOriginPolicy>(sp => new OpenTransportOriginPolicy(
            sp.GetRequiredService<OpenTransportOriginSource>(),
            context: null
        ));
    }

    // Same lifetime and the same way of creating the provider as the application's registration.
    private static ServiceDescriptor KeyedAppProviderDescriptor(ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is { } instance)
        {
            return ServiceDescriptor.KeyedSingleton(
                typeof(ICorsPolicyProvider),
                OpenTransportOriginSource.AppProviderKey,
                instance
            );
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return ServiceDescriptor.DescribeKeyed(
                typeof(ICorsPolicyProvider),
                OpenTransportOriginSource.AppProviderKey,
                (sp, _) => factory(sp),
                descriptor.Lifetime
            );
        }

        return ServiceDescriptor.DescribeKeyed(
            typeof(ICorsPolicyProvider),
            OpenTransportOriginSource.AppProviderKey,
            descriptor.ImplementationType ?? typeof(DefaultCorsPolicyProvider),
            descriptor.Lifetime
        );
    }

    private static OriginListCache CreateCache(
        IServiceProvider sp,
        Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> configure,
        TimeSpan refreshInterval
    ) =>
        new(
            sp.GetRequiredService<IServiceScopeFactory>(),
            configure,
            refreshInterval,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<OriginListCache>(),
            sp.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None
        );
}
