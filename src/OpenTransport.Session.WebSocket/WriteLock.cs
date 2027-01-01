// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// The lock that lets one frame at a time on the wire. The duplex may be disposed while a frame write on a transport
/// that ignores the abort still holds the lock, and while a writer still waits for it; each of them releases or
/// leaves after the dispose (#117). Dispose only refuses new waiters; already-queued waiters still get the lock when
/// the holder releases, or leave on their own cancellation.
/// <para>
/// OT-SES-945 / N16: a control-stream frame is the next frame written after the frame currently on the wire, ahead of
/// queued operation data. A priority wait is granted before any non-priority waiter when the holder releases.
/// </para>
/// </summary>
internal sealed class WriteLock : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<Waiter> _priority = new();
    private readonly Queue<Waiter> _normal = new();
    private int _users;
    private bool _held;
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

    /// <summary>
    /// Waits for the lock. Throws <see cref="ObjectDisposedException"/> when the lock was disposed before the call.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="priority">
    /// True for a control-stream frame (OT-SES-945): granted ahead of queued operation writers when the current holder
    /// releases.
    /// </param>
    internal async Task WaitAsync(CancellationToken cancellationToken, bool priority = false)
    {
        Waiter? waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            // Enqueue before exposing the incremented Users count, so a waiter that observes Users knows this caller
            // is already queued ahead of any subsequent WaitAsync. Runs to the first await below, so a caller that
            // starts two waits without yielding still sees both Users before either wait completes.
            _users++;
            if (!_held)
            {
                _held = true;
                return;
            }

            waiter = new Waiter(priority, cancellationToken);
            (priority ? _priority : _normal).Enqueue(waiter);
        }

        // Registration lifetime stays on this stack: DisposeAsync after the wait ends (grant or cancel). Register
        // outside the lock — an already-cancelled token runs the callback synchronously, and CancelWaiter takes the
        // same lock (deadlock if Register ran under _gate).
        var registration = default(CancellationTokenRegistration);
        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.Register(
                    static state =>
                    {
                        var self = ((WriteLock Lock, Waiter Waiter))state!;
                        self.Lock.CancelWaiter(self.Waiter);
                    },
                    (this, waiter)
                );
            }

            await waiter.Ready.Task.ConfigureAwait(false);
        }
        catch
        {
            Leave();
            throw;
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Ready.Task.IsCompleted)
            {
                return;
            }

            Remove(waiter);
            waiter.Ready.TrySetCanceled(waiter.Token);
        }
    }

    private void Remove(Waiter waiter)
    {
        RemoveFrom(waiter.Priority ? _priority : _normal, waiter);
    }

    private static void RemoveFrom(Queue<Waiter> queue, Waiter waiter)
    {
        if (queue.Count == 0)
        {
            return;
        }

        var count = queue.Count;
        for (var i = 0; i < count; i++)
        {
            var next = queue.Dequeue();
            if (ReferenceEquals(next, waiter))
            {
                continue;
            }

            queue.Enqueue(next);
        }
    }

    internal void Release()
    {
        Waiter? next = null;
        lock (_gate)
        {
            if (!_held)
            {
                throw new SemaphoreFullException();
            }

            if (_priority.Count > 0)
            {
                next = _priority.Dequeue();
            }
            else if (_normal.Count > 0)
            {
                next = _normal.Dequeue();
            }
            else
            {
                _held = false;
            }

            // Decrement under the same lock as _held / queue so Completing() and waiters never see a
            // held lock with users already dropped (or the reverse). Wake next before leaving the lock
            // so the granted waiter cannot observe a stale Users count.
            _users--;
            if (next is not null)
            {
                next.Ready.TrySetResult();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            _users--;
        }
    }

    private sealed class Waiter(bool priority, CancellationToken token)
    {
        internal bool Priority { get; } = priority;

        internal CancellationToken Token { get; } = token;

        internal TaskCompletionSource Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
