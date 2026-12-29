// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-225: the session closes <c>auth-expired</c> once the credential's expiry plus grace has passed, whenever the
/// expiry timer fires. A system timer counts whole milliseconds on a monotonic clock and the server reads the wall
/// clock, so the callback can run before the deadline; it must then wait for the remainder and not leave the session
/// open. The fixture credential lives 300 s and the grace is 5 s, so the deadline is 305 s after the start.
/// </summary>
internal sealed class ExpiryTimerTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(305);

    /// <summary>A timer that fires this long before its due time. It is longer than every lead below.</summary>
    private static readonly TimeSpan Earliness = TimeSpan.FromMilliseconds(100);

    [Test]
    [Arguments(305_000)]
    [Arguments(400_000)]
    public async Task OtSes225_ATimerAtOrAfterTheDeadlineClosesAuthExpired(int milliseconds)
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(milliseconds));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    [Arguments(1L)] // one tick
    [Arguments(5_000L)] // half a millisecond
    [Arguments(9_999L)] // a tick under one millisecond
    [Arguments(10_000L)] // one millisecond
    [Arguments(500_000L)] // fifty milliseconds
    public async Task OtSes225_ATimerThatFiresBeforeTheDeadlineStillClosesAuthExpiredAtIt(
        long leadTicks
    )
    {
        var lead = TimeSpan.FromTicks(leadTicks);
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = Earliness;
        harness.Time.Advance(Deadline - lead);
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");

        // One tick short of the deadline: the early timer fires again, the session is still open.
        harness.Time.Advance(lead - TimeSpan.FromTicks(1));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");

        harness.Time.Advance(Round(lead));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_ARefreshStoredWhileAnEarlyTimerDecidesKeepsTheSessionUntilTheNewDeadline()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = Earliness;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeExpiryCommit = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var advancing = Task.Run(() =>
            harness.Time.Advance(Deadline - TimeSpan.FromMilliseconds(0.5))
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        release.TrySetResult();
        await advancing.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Server.BeforeExpiryCommit = null;

        harness.Time.Advance(TimeSpan.FromSeconds(304));
        Expect.That(
            harness.Server.CloseCode is null,
            "the early timer closed the refreshed session"
        );
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_ARefreshAfterAnEarlyFireKeepsTheSessionUntilTheNewDeadline()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = Earliness;
        harness.Time.Advance(Deadline - TimeSpan.FromMilliseconds(0.5));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");

        // The early fire waits for the remainder; a refresh that lands now replaces that wait.
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

        harness.Time.Advance(TimeSpan.FromSeconds(304));
        Expect.That(
            harness.Server.CloseCode is null,
            "the rearmed timer closed the refreshed session"
        );
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// The wait after an early fire is a whole millisecond or more. A system timer drops the fraction of a millisecond,
    /// so a wait of 0.4 ms would be a timer of 0 ms that fires at once, finds the clock still early and arms again,
    /// which repeats until the clock reaches the deadline.
    /// </summary>
    [Test]
    public async Task OtSes225_AnEarlyFireArmsOneTimerOfAWholeMillisecondAndDoesNotSpin()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = TimeSpan.FromMilliseconds(0.5);
        harness.Time.Advance(Deadline - TimeSpan.FromMilliseconds(0.4));
        var created = harness.Time.TimersCreated;
        harness.Time.Advance(TimeSpan.Zero);
        Expect.That(
            harness.Time.TimersCreated == created,
            "the timer armed again with no time passed"
        );
        harness.Time.Advance(TimeSpan.FromMilliseconds(0.1));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
        Expect.That(harness.Time.TimersCreated == created, "the timer armed again early");
        harness.Time.Advance(TimeSpan.FromMilliseconds(0.4));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        Expect.That(harness.Time.TimersCreated == created, "one early fire armed more than once");
    }

    [Test]
    public async Task OtSes225_ManySessionsWhoseTimersFireEarlyAllCloseAuthExpired()
    {
        const int count = 200;
        var harnesses = new List<SessionHarness>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var harness = SessionHarness.StartReady();
                harnesses.Add(harness);
                await harness.HandshakeAsync().ConfigureAwait(false);
                harness.Time.TimerEarliness = Earliness;
            }

            // Each session's timer fires at its own distance (40 ticks apart) before its deadline.
            for (var i = 0; i < count; i++)
            {
                harnesses[i].Time.Advance(Deadline - TimeSpan.FromTicks(1 + i * 40));
            }

            Expect.That(
                harnesses.All(h => h.Server.CloseCode is null),
                "a session closed before the deadline"
            );
            for (var i = 0; i < count; i++)
            {
                harnesses[i].Time.Advance(TimeSpan.FromMilliseconds(1));
            }

            foreach (var harness in harnesses)
            {
                await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var harness in harnesses)
            {
                await harness.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The next whole millisecond: the longest the server waits again, and the shortest that reaches the deadline.</summary>
    private static TimeSpan Round(TimeSpan lead) =>
        TimeSpan.FromTicks(
            (lead.Ticks + TimeSpan.TicksPerMillisecond - 1)
                / TimeSpan.TicksPerMillisecond
                * TimeSpan.TicksPerMillisecond
        );
}
