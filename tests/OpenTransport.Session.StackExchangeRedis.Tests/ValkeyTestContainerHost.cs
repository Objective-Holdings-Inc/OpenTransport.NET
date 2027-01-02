// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using TUnit.Core;

namespace OpenTransport.Session.StackExchangeRedis.Tests;

/// <summary>
/// Manages one shared Valkey container for this test assembly and reserves a dedicated database
/// index per test. Fails rather than skipping when Docker is absent or startup fails.
/// </summary>
internal sealed class ValkeyTestContainerHost : IAsyncDisposable
{
    // Pinned by digest (Valkey 8) rather than a movable tag.
    internal const string IMAGE =
        "valkey/valkey@sha256:77155c89fcd7fd7a2c129f308630ca0807dc152b913897c7b03e5cfc29197dc0";
    private const int VALKEY_PORT = 6379;
    private const int DEFAULT_MAX_DATABASES = 512;

    private static readonly ValkeyTestContainerHost Shared = new();

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "DisposeAsync disposes _startLock when this host is torn down."
    )]
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly int _maxDatabases;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "DisposeAsync disposes _container via a local snapshot."
    )]
    private IContainer? _container;
    private int _nextDatabaseIndex = -1;
    private int _disposed;
    private bool _started;

    public ValkeyTestContainerHost(int maxDatabases = DEFAULT_MAX_DATABASES) =>
        _maxDatabases = maxDatabases;

    public static string SharedConnectionString => Shared.GetConnectionString();

    [Before(HookType.Assembly)]
    public static Task StartSharedAsync() => Shared.EnsureStartedAsync(CancellationToken.None);

    [After(HookType.Assembly)]
    public static Task StopSharedAsync() => Shared.DisposeAsync().AsTask();

    public static int ReserveSharedDatabase() => Shared.ReserveDatabase();

    public string GetConnectionString()
    {
        var container = Volatile.Read(ref _container);
        if (!Volatile.Read(ref _started) || container is null)
        {
            throw new InvalidOperationException(
                "Valkey test container has not been started. Start Docker and run the test session hook before connecting."
            );
        }

        return $"{container.Hostname}:{container.GetMappedPublicPort(VALKEY_PORT)}";
    }

    public async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _started))
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started)
            {
                return;
            }

            _container ??= new ContainerBuilder(IMAGE)
                .WithPortBinding(VALKEY_PORT, true)
                .WithCommand(
                    "valkey-server",
                    "--save",
                    "",
                    "--appendonly",
                    "no",
                    "--databases",
                    _maxDatabases.ToString(CultureInfo.InvariantCulture)
                )
                .WithWaitStrategy(
                    Wait.ForUnixContainer()
                        .UntilInternalTcpPortIsAvailable(
                            VALKEY_PORT,
                            strategy => strategy.WithTimeout(TimeSpan.FromSeconds(60))
                        )
                )
                .Build();

            await _container.StartAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _started, true);
        }
        finally
        {
            _startLock.Release();
        }
    }

    public int ReserveDatabase()
    {
        var databaseIndex = Interlocked.Increment(ref _nextDatabaseIndex);
        if (databaseIndex < _maxDatabases)
        {
            return databaseIndex;
        }

        Interlocked.Decrement(ref _nextDatabaseIndex);
        throw new InvalidOperationException(
            $"Valkey test database capacity exhausted. Configured max databases: {_maxDatabases}."
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IContainer? container;
        await _startLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            container = _container;
            _container = null;
            Volatile.Write(ref _started, false);
        }
        finally
        {
            _startLock.Release();
        }

        try
        {
            if (container is not null)
            {
                await container.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _startLock.Dispose();
        }
    }
}
