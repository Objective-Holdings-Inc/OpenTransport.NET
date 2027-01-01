// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ControlWriteLockTests
{
    [Test]
    public async Task DoubleReleaseThrowsSemaphoreFullException()
    {
        var gate = new ControlWriteLock();
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        gate.Release();
        SemaphoreFullException? thrown = null;
        try
        {
            gate.Release();
        }
        catch (SemaphoreFullException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "second Release did not throw SemaphoreFullException");
    }

    [Test]
    public async Task AQueuedWaiterGetsTheLockWhenTheHolderReleases()
    {
        var gate = new ControlWriteLock();
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var queued = gate.WaitAsync(CancellationToken.None);
        Expect.That(!queued.IsCompleted, "queued waiter completed under the holder");
        gate.Release();
        await queued.WaitAsync(System.TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        gate.Release();
    }
}
