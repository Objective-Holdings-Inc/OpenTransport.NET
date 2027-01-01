// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A one-at-a-time async gate for session control-stream writes. Not <see cref="IDisposable"/>: an abandoned
/// HELLO (or other control) write may still <see cref="Release"/> after <c>DisposeAsync</c>, and a
/// <c>DrainAsync</c> waiting on the gate must not hang on <see cref="ObjectDisposedException"/>.
/// </summary>
internal sealed class ControlWriteLock
{
    private readonly object _gate = new();
    private readonly Queue<TaskCompletionSource> _waiters = new();
    private bool _held;

    /// <summary>Waits until this caller holds the gate.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_held)
            {
                _held = true;
                return;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter);
        }

        var registration = default(CancellationTokenRegistration);
        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.Register(
                    static state =>
                    {
                        var (w, token) = ((TaskCompletionSource, CancellationToken))state!;
                        w.TrySetCanceled(token);
                    },
                    (waiter, cancellationToken)
                );
            }

            await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Releases the gate to the next waiter, if any.</summary>
    internal void Release()
    {
        TaskCompletionSource? next;
        lock (_gate)
        {
            if (!_held)
            {
                throw new SemaphoreFullException();
            }

            while (_waiters.Count > 0)
            {
                next = _waiters.Dequeue();
                if (next.TrySetResult())
                {
                    return;
                }
            }

            _held = false;
        }
    }
}
