// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.Tests;

/// <summary>A <see cref="TimeProvider"/> tests advance. Timers fire when <see cref="Advance"/> reaches their due time.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow;
    private TimeSpan _wallStep;

    internal ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    /// <summary>
    /// How far the clock moves after each read of it, so that two reads of one code path differ the way they do on a
    /// real clock. Zero (the default) leaves the clock where a test put it. No timer fires on this movement: only
    /// <see cref="Advance"/> fires timers.
    /// </summary>
    internal TimeSpan ReadStep { get; set; }

    /// <summary>
    /// How long before its due time a timer fires, as a system timer does: it counts whole milliseconds on a monotonic
    /// clock while the code under test reads the wall clock. Zero (the default) fires a timer when the clock reaches
    /// its due time.
    /// </summary>
    internal TimeSpan TimerEarliness { get; set; }

    /// <summary>How many timers the code under test has created, for a test that counts the re-arms of a timer.</summary>
    internal int TimersCreated { get; private set; }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            var now = _utcNow + _wallStep;
            _utcNow += ReadStep;
            return now;
        }
    }

    /// <summary>
    /// Moves the wall clock alone, as an operator or a time service does: the monotonic clock
    /// (<see cref="GetTimestamp"/>) and the timers stay where they are. A negative step puts the wall clock back.
    /// </summary>
    internal void StepWallClock(TimeSpan step)
    {
        lock (_gate)
        {
            _wallStep += step;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>The clock a test moves, in ticks, so <see cref="TimeProvider.GetElapsedTime(long)"/> follows <see cref="Advance"/>.</summary>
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
            TimersCreated++;
        }

        return timer;
    }

    internal void Advance(TimeSpan delta)
    {
        var fire = new List<(TimerCallback Callback, object? State)>();
        lock (_gate)
        {
            _utcNow += delta;
            foreach (var timer in _timers)
            {
                timer.CollectDue(_utcNow + TimerEarliness, fire);
            }
        }

        foreach (var (callback, state) in fire)
        {
            callback(state);
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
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

                // The limits of the system timer: a test clock that took a longer wait would hide a fault the
                // product meets in production (OpenTransport.NET-archive#88).
                if (
                    dueTime != Timeout.InfiniteTimeSpan
                    && (dueTime < TimeSpan.Zero || dueTime > LongestWait)
                )
                {
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                }

                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _due = null;
                    return true;
                }

                // A system timer takes the whole milliseconds of the wait and drops the rest.
                _due =
                    _provider._utcNow
                    + TimeSpan.FromTicks(
                        dueTime.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond
                    );
                return true;
            }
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
