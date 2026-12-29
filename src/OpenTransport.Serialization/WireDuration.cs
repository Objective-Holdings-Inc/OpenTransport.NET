// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The duration kind is an int64 count of microseconds (OT-WIRE-416). These conversions bridge it to host
/// duration types that count finer units: they refuse a value with a sub-microsecond part instead of
/// rounding or truncating it (OT-WIRE-415).
/// </summary>
public static class WireDuration
{
    private const long TICKS_PER_MICROSECOND = TimeSpan.TicksPerMillisecond / 1000;

    /// <summary>Converts a <see cref="TimeSpan"/> to microseconds.</summary>
    /// <param name="value">The duration; it must be a whole number of microseconds.</param>
    /// <param name="microseconds">The count of microseconds.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> when the ticks are not a multiple of 10.</returns>
    public static WireReason TryFromTimeSpan(TimeSpan value, out long microseconds)
    {
        microseconds = 0;
        if (value.Ticks % TICKS_PER_MICROSECOND != 0)
        {
            return WireReason.SubMicrosecond;
        }

        microseconds = value.Ticks / TICKS_PER_MICROSECOND;
        return WireReason.None;
    }

    /// <summary>Converts a count of nanoseconds, the unit of hosts such as Java, to microseconds.</summary>
    /// <param name="nanoseconds">The duration; it must be a whole number of microseconds.</param>
    /// <param name="microseconds">The count of microseconds.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.SubMicrosecond"/> when it is not a multiple of 1000, or <see cref="WireReason.Range"/> when the microseconds do not fit an int64.</returns>
    public static WireReason TryFromNanoseconds(Int128 nanoseconds, out long microseconds)
    {
        microseconds = 0;
        if (nanoseconds % 1000 != 0)
        {
            return WireReason.SubMicrosecond;
        }

        var count = nanoseconds / 1000;
        if (count < long.MinValue || count > long.MaxValue)
        {
            return WireReason.Range;
        }

        microseconds = (long)count;
        return WireReason.None;
    }

    /// <summary>Converts microseconds to a <see cref="TimeSpan"/>.</summary>
    /// <param name="microseconds">The count of microseconds.</param>
    /// <param name="value">The duration.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the count is beyond what a <see cref="TimeSpan"/> holds (about 29,000 years).</returns>
    public static WireReason TryToTimeSpan(long microseconds, out TimeSpan value)
    {
        value = default;
        if (
            microseconds < TimeSpan.MinValue.Ticks / TICKS_PER_MICROSECOND
            || microseconds > TimeSpan.MaxValue.Ticks / TICKS_PER_MICROSECOND
        )
        {
            return WireReason.Range;
        }

        value = new TimeSpan(microseconds * TICKS_PER_MICROSECOND);
        return WireReason.None;
    }
}
