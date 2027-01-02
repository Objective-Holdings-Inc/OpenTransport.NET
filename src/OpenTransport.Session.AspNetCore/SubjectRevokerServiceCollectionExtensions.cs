// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenTransport.Session;

namespace OpenTransport.Session.AspNetCore;

/// <summary>Dependency-injection registration for cross-server <see cref="SubjectRevoker"/> (#251 R6/R7).</summary>
public static class SubjectRevokerServiceCollectionExtensions
{
    /// <summary>
    /// Registers singleton <see cref="SubjectRevoker"/> / <see cref="ISubjectRevoker"/> and an
    /// <see cref="IHostedService"/> that calls <see cref="SubjectRevoker.StartAsync"/> on startup.
    /// Requires a registered <see cref="IOpenTransportBackplane"/>. Refuses a null callback.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="isRevokedAsync">Required outage-recovery callback (#251 R7).</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddOpenTransportSubjectRevocation(
        this IServiceCollection services,
        SubjectRevocationCheck isRevokedAsync
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(isRevokedAsync);
        services.TryAddSingleton(sp => new SubjectRevoker(
            sp.GetRequiredService<IOpenTransportBackplane>(),
            isRevokedAsync
        ));
        services.TryAddSingleton<ISubjectRevoker>(sp => sp.GetRequiredService<SubjectRevoker>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, SubjectRevokerHostedService>()
        );
        return services;
    }

    /// <summary>
    /// Registers singleton <see cref="SubjectRevoker"/> / <see cref="ISubjectRevoker"/> resolving the
    /// required recovery callback from <paramref name="isRevokedAsyncFactory"/>. The factory must not
    /// return <see langword="null"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="isRevokedAsyncFactory">Builds the required outage-recovery callback.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddOpenTransportSubjectRevocation(
        this IServiceCollection services,
        Func<IServiceProvider, SubjectRevocationCheck> isRevokedAsyncFactory
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(isRevokedAsyncFactory);
        services.TryAddSingleton(sp =>
        {
            var check = isRevokedAsyncFactory(sp);
            ArgumentNullException.ThrowIfNull(check);
            return new SubjectRevoker(sp.GetRequiredService<IOpenTransportBackplane>(), check);
        });
        services.TryAddSingleton<ISubjectRevoker>(sp => sp.GetRequiredService<SubjectRevoker>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, SubjectRevokerHostedService>()
        );
        return services;
    }
}

/// <summary>
/// Starts <see cref="SubjectRevoker"/> with the host. <see cref="StopAsync"/> is a no-op so the DI
/// <see cref="IAsyncDisposable"/> path owns final disposal after Kestrel finishes draining sessions
/// (LIFO hosted-service stop would otherwise dispose the singleton before active calls end).
/// </summary>
internal sealed class SubjectRevokerHostedService(SubjectRevoker revoker) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        revoker.StartAsync(cancellationToken).AsTask();

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
