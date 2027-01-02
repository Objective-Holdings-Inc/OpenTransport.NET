// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>A <see cref="TimeProvider"/> tests advance. Timers fire when <see cref="Advance"/> reaches their due time.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(
        DateTimeOffset Due,
        Func<object?, bool>? State,
        TaskCompletionSource Armed
    )> _waiters = [];
    private DateTimeOffset _utcNow;

    internal ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    /// <summary>
    /// Runs on the thread that created a timer, after the timer has been armed and its waiters completed
    /// and before <see cref="CreateTimer"/> returns. A test holds that thread here to fix the order of
    /// the creation and of whatever the waiter does.
    /// </summary>
    internal Action? AfterTimerArmed { get; set; }

    /// <summary>
    /// Completes when a timer is created or changed to fire <paramref name="dueTime"/> after the clock's
    /// current time. Call it before the action that arms the timer: the clock cannot reach the due time
    /// until <see cref="Advance"/> runs, so a test that advances after this task completes advances onto
    /// an armed timer and never past a timer the code under test has not created yet. The match is on the
    /// due time and, when <paramref name="state"/> is given, on the timer's state: without it a test uses it
    /// only where no other timer on this clock can have that due time before the one it waits for, since a
    /// second timer with the same due time would complete the wait early.
    /// </summary>
    internal Task WhenTimerArmed(TimeSpan dueTime, Func<object?, bool>? state = null)
    {
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _waiters.Add((_utcNow + dueTime, state, armed));
        }

        return armed.Task;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>The clock a test moves, in ticks, so the server's monotonic deadline follows <see cref="Advance"/>.</summary>
    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _utcNow.UtcTicks;
        }
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        // One acquisition: a waiter that wakes on this timer finds it in _timers, so an Advance that
        // follows the wake-up fires it.
        lock (_gate)
        {
            _timers.Add(timer);
            timer.ChangeLocked(dueTime, period);
        }

        AfterTimerArmed?.Invoke();
        return timer;
    }

    /// <summary>
    /// True when a live timer is due exactly <paramref name="due"/> from now: the test sees that the code under
    /// test has armed it (for example OT-SES-942's close-frame bound after <c>CloseCode</c> is claimed).
    /// </summary>
    internal bool HasTimerDueIn(TimeSpan due)
    {
        lock (_gate)
        {
            var target = _utcNow + due;
            return _timers.Exists(timer => timer.IsDueAt(target));
        }
    }

    internal void Advance(TimeSpan delta)
    {
        var fire = new List<(TimerCallback Callback, object? State)>();
        lock (_gate)
        {
            _utcNow += delta;
            foreach (var timer in _timers)
            {
                timer.CollectDue(_utcNow, fire);
            }
        }

        foreach (var (callback, state) in fire)
        {
            callback(state);
        }
    }

    /// <summary>
    /// Advances the clock by <paramref name="delta"/> only if at least one live timer is due at or before
    /// <c>_utcNow + delta</c>, firing all due timers. Returns <see langword="true"/> when advanced.
    /// </summary>
    internal bool AdvanceIfTimerDueWithin(TimeSpan delta)
    {
        var fire = new List<(TimerCallback Callback, object? State)>();
        lock (_gate)
        {
            var target = _utcNow + delta;
            var any = false;
            foreach (var timer in _timers)
            {
                if (timer.IsDueAtOrBefore(target))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return false;
            }

            _utcNow = target;
            foreach (var timer in _timers)
            {
                timer.CollectDue(_utcNow, fire);
            }
        }

        foreach (var (callback, state) in fire)
        {
            callback(state);
        }

        return true;
    }

    /// <summary>
    /// Fires only the most recently armed timer due at <c>_utcNow + dueTime</c> without advancing the clock,
    /// simulating timer jitter where a second concurrent deadline fires before an earlier one with the same span.
    /// </summary>
    internal bool FireLastTimerDueIn(TimeSpan dueTime)
    {
        (TimerCallback Callback, object? State)? fired = null;
        lock (_gate)
        {
            var target = _utcNow + dueTime;
            for (var i = _timers.Count - 1; i >= 0; i--)
            {
                if (_timers[i].TryCollectExactDue(target, out var match))
                {
                    fired = match;
                    break;
                }
            }
        }

        if (fired is not { } hit)
        {
            return false;
        }

        hit.Callback(hit.State);
        return true;
    }

    /// <summary>Completes the waiters for <paramref name="due"/>. The caller holds <c>_gate</c>.</summary>
    private void CompleteWaiters(DateTimeOffset due, object? state)
    {
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            if (_waiters[i].Due == due && (_waiters[i].State?.Invoke(state) ?? true))
            {
                _waiters[i].Armed.TrySetResult();
                _waiters.RemoveAt(i);
            }
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private DateTimeOffset? _due;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private bool _disposed;

        internal ManualTimer(ManualTimeProvider provider, TimerCallback callback, object? state)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_provider._gate)
            {
                return ChangeLocked(dueTime, period);
            }
        }

        /// <summary>The caller holds the provider's gate.</summary>
        internal bool ChangeLocked(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed)
            {
                return false;
            }

            _period = period;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                _due = null;
                return true;
            }

            var due = _provider._utcNow + dueTime;
            _due = due;
            _provider.CompleteWaiters(due, _state);
            return true;
        }

        internal bool IsDueAt(DateTimeOffset moment) => !_disposed && _due == moment;

        internal bool IsDueAtOrBefore(DateTimeOffset target) =>
            !_disposed && _due is { } due && due <= target;

        internal bool TryCollectExactDue(
            DateTimeOffset target,
            out (TimerCallback Callback, object? State) entry
        )
        {
            if (_disposed || _due is not { } due || due != target)
            {
                entry = default;
                return false;
            }

            entry = (_callback, _state);
            if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
            {
                _due = null;
            }
            else
            {
                _due = target + _period;
            }

            return true;
        }

        internal void CollectDue(
            DateTimeOffset now,
            List<(TimerCallback Callback, object? State)> fire
        )
        {
            if (_disposed || _due is not { } due || due > now)
            {
                return;
            }

            fire.Add((_callback, _state));
            if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
            {
                _due = null;
            }
            else
            {
                _due = now + _period;
            }
        }

        public void Dispose()
        {
            lock (_provider._gate)
            {
                _disposed = true;
                _due = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
