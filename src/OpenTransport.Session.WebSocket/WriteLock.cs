// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// The lock that lets one frame at a time on the wire. The duplex may be disposed while a frame write on a transport
/// that ignores the abort still holds the lock, and while a writer still waits for it; each of them releases or
/// leaves after the dispose (#117). The semaphore is therefore disposed by the last of them to leave, never under one.
/// A writer that waited through the dispose gets the lock after the holder and writes to the released socket, which
/// ends that write at once.
/// </summary>
internal sealed class WriteLock : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly object _gate = new();
    private int _users;
    private bool _disposed;

    /// <summary>The holder and the writers that wait for the lock. Tests order a close behind a writer with it.</summary>
    internal int Users
    {
        get
        {
            lock (_gate)
            {
                return _users;
            }
        }
    }

    /// <summary>Waits for the lock. Throws <see cref="ObjectDisposedException"/> when the lock was disposed before the call.</summary>
    internal Task WaitAsync(CancellationToken cancellationToken)
    {
        Task wait;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Enqueue on the semaphore before exposing the incremented Users count, so a waiter that observes Users
            // knows this caller is already queued ahead of any subsequent WaitAsync.
            wait = _semaphore.WaitAsync(cancellationToken);
            _users++;
        }

        return wait.IsCompletedSuccessfully ? Task.CompletedTask : CompleteWaitAsync(wait);
    }

    private async Task CompleteWaitAsync(Task wait)
    {
        try
        {
            await wait.ConfigureAwait(false);
        }
        catch
        {
            Leave();
            throw;
        }
    }

    internal void Release()
    {
        try
        {
            _semaphore.Release();
        }
        finally
        {
            Leave();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_users != 0)
            {
                return;
            }
        }

        _semaphore.Dispose();
    }

    private void Leave()
    {
        bool last;
        lock (_gate)
        {
            _users--;
            last = _disposed && _users == 0;
        }

        if (last)
        {
            _semaphore.Dispose();
        }
    }
}
