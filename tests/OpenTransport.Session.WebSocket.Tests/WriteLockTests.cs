// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// The write lock is disposed with the duplex while a frame write holds it or a writer waits for it (#117): each of
/// them still releases or leaves after the dispose, and the last one disposes the semaphore.
/// </summary>
internal sealed class WriteLockTests
{
    [Test]
    public async Task AWriterQueuedBeforeTheDisposeGetsTheLockWhenTheHolderLeaves()
    {
        var gate = new WriteLock();
        await gate.WaitAsync(CancellationToken.None).Within("the holder").ConfigureAwait(false);
        var queued = gate.WaitAsync(CancellationToken.None);

        gate.Dispose();
        Expect.That(!queued.IsCompleted, "the queued writer got the lock under the holder");
        gate.Release();
        await queued.Within("the queued writer").ConfigureAwait(false);
        gate.Release();

        Expect.That(
            await ThrowsDisposedAsync(gate).ConfigureAwait(false),
            "a wait after the last release"
        );
    }

    [Test]
    public async Task AWriterCancelledAfterTheDisposeLeavesTheHolderItsLock()
    {
        var gate = new WriteLock();
        await gate.WaitAsync(CancellationToken.None).Within("the holder").ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();
        var queued = gate.WaitAsync(cancel.Token);

        gate.Dispose();
        await cancel.CancelAsync().ConfigureAwait(false);
        var cancelled = false;
        try
        {
            await queued.Within("the cancelled writer").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "the queued writer was not cancelled");
        gate.Release();

        Expect.That(
            await ThrowsDisposedAsync(gate).ConfigureAwait(false),
            "a wait after the last release"
        );
    }

    private static async Task<bool> ThrowsDisposedAsync(WriteLock gate)
    {
        try
        {
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }

        return false;
    }
}
