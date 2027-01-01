// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-945 / N16: a control-stream frame is the next frame after the one on the wire, ahead of queued operation data.
/// </summary>
internal sealed class WriteLockPriorityTests
{
    [Test]
    public async Task ControlWaitIsGrantedAheadOfQueuedOperationWaiters()
    {
        using var gate = new WriteLock();
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);

        // WaitAsync enqueues synchronously: no Task.Run / Yield, so Users is deterministic.
        var operation = gate.WaitAsync(CancellationToken.None, priority: false);
        var control = gate.WaitAsync(CancellationToken.None, priority: true);
        Expect.That(gate.Users == 3, $"expected holder + 2 waiters, got {gate.Users}");

        var order = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = control.ContinueWith(
            static (task, state) =>
            {
                ((TaskCompletionSource<string>)state!).TrySetResult("control");
            },
            order,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        _ = operation.ContinueWith(
            static (task, state) =>
            {
                var tcs = (TaskCompletionSource<string>)state!;
                // Only record operation if control has not already won.
                tcs.TrySetResult("operation");
            },
            order,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        gate.Release();
        var first = await order.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(first == "control", $"expected control ahead of operation, got {first}");
        await control.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        gate.Release();
        await operation.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        gate.Release();
    }

    [Test]
    public async Task DoubleReleaseThrowsSemaphoreFullException()
    {
        using var gate = new WriteLock();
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
}
