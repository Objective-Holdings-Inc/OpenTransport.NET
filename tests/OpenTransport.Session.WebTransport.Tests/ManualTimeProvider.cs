// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>A <see cref="TimeProvider"/> tests advance. Timers fire when <see cref="Advance"/> reaches their due time.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow;

    internal ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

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
        timer.Change(dueTime, period);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>True when a timer that has not fired and is not disposed is due exactly <paramref name="due"/> from now: the test sees that the server armed it.</summary>
    internal bool HasTimerDueIn(TimeSpan due)
    {
        lock (_gate)
        {
            return _timers.Exists(timer => timer.IsDueAt(_utcNow + due));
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

                _due = _provider._utcNow + dueTime;
                return true;
            }
        }

        internal bool IsDueAt(DateTimeOffset moment) => !_disposed && _due == moment;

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
