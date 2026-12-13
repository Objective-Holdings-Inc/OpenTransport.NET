// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>The manual clock that the deadline tests advance.</summary>
internal sealed class ManualTimeProviderTests
{
    [Test]
    public async Task AWaiterThatAdvancesTheClockFiresTheTimerItWaitedFor()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var due = TimeSpan.FromSeconds(30);
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advanced = time.WhenTimerArmed(due)
            .ContinueWith(
                _ => time.Advance(due),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default
            );
        // The thread that creates the timer waits here until the waiter has advanced the clock, so the
        // order of the two is the test's, not the scheduler's.
        time.AfterTimerArmed = () =>
            Expect.That(advanced.Wait(TestBounds.Limit), "the waiter did not advance the clock");
        using var timer = time.CreateTimer(
            _ => fired.TrySetResult(),
            null,
            due,
            Timeout.InfiniteTimeSpan
        );
        await fired.Task.Within("the timer the waiter advanced onto fired").ConfigureAwait(false);
    }
}
