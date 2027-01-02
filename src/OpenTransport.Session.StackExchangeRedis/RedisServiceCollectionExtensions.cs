// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTransport.Session;
using StackExchange.Redis;

namespace OpenTransport.Session.StackExchangeRedis;

/// <summary>
/// Dependency-injection registration helpers for <see cref="RedisBackplane"/>.
/// </summary>
public static class RedisServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="RedisBackplane"/> as the singleton <see cref="IOpenTransportBackplane"/>
    /// using <paramref name="configuration"/> as the StackExchange.Redis configuration string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The StackExchange.Redis configuration string.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddOpenTransportStackExchangeRedis(
        this IServiceCollection services,
        string configuration
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(configuration);
        return services.AddOpenTransportStackExchangeRedis(options =>
            options.Configuration = ConfigurationOptions.Parse(configuration)
        );
    }

    /// <summary>
    /// Registers <see cref="RedisBackplane"/> as the singleton <see cref="IOpenTransportBackplane"/>
    /// configured by <paramref name="configure"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the <see cref="RedisOptions"/> instance.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddOpenTransportStackExchangeRedis(
        this IServiceCollection services,
        Action<RedisOptions> configure
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new RedisOptions();
        configure(options);
        services.Replace(
            ServiceDescriptor.Singleton<IOpenTransportBackplane>(_ => new RedisBackplane(options))
        );
        return services;
    }
}
