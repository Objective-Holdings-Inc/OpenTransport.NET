using System;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using StackExchange.Redis;

namespace OpenTransport.Redis;

/// <summary>
/// Dependency-injection registration helpers for <see cref="RedisSessionBackplane"/>.
/// </summary>
public static class RedisSessionBackplaneServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="RedisSessionBackplane"/> and <see cref="ISessionBackplane"/> as singletons
    /// resolving <see cref="IConnectionMultiplexer"/> from the service provider with default options.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddOpenTransportRedisBackplane(
        this IServiceCollection services
    ) => AddOpenTransportRedisBackplane(services, new RedisSessionBackplaneOptions());

    /// <summary>
    /// Registers <see cref="RedisSessionBackplane"/> and <see cref="ISessionBackplane"/> as singletons
    /// resolving <see cref="IConnectionMultiplexer"/> from the service provider with <paramref name="options"/>.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <param name="options">Validated Redis backplane options.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddOpenTransportRedisBackplane(
        this IServiceCollection services,
        RedisSessionBackplaneOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _ = services.AddSingleton(sp => new RedisSessionBackplane(
            sp.GetRequiredService<IConnectionMultiplexer>(),
            options
        ));
        _ = services.AddSingleton<ISessionBackplane>(sp =>
            sp.GetRequiredService<RedisSessionBackplane>()
        );
        return services;
    }

    /// <summary>
    /// Registers <see cref="RedisSessionBackplane"/> and <see cref="ISessionBackplane"/> as singletons
    /// backed by <paramref name="multiplexer"/> with default options.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <param name="multiplexer">Shared Redis connection multiplexer.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddOpenTransportRedisBackplane(
        this IServiceCollection services,
        IConnectionMultiplexer multiplexer
    ) => AddOpenTransportRedisBackplane(services, multiplexer, new RedisSessionBackplaneOptions());

    /// <summary>
    /// Registers <see cref="RedisSessionBackplane"/> and <see cref="ISessionBackplane"/> as singletons
    /// backed by <paramref name="multiplexer"/> and <paramref name="options"/>.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <param name="multiplexer">Shared Redis connection multiplexer.</param>
    /// <param name="options">Validated Redis backplane options.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddOpenTransportRedisBackplane(
        this IServiceCollection services,
        IConnectionMultiplexer multiplexer,
        RedisSessionBackplaneOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _ = services.AddSingleton(_ => new RedisSessionBackplane(multiplexer, options));
        _ = services.AddSingleton<ISessionBackplane>(sp =>
            sp.GetRequiredService<RedisSessionBackplane>()
        );
        return services;
    }
}
