// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The text of the <c>date</c>, <c>time</c> and <c>datetime</c> kinds (<c>spec/number-text.md</c> section 7). The
/// text is the same on both wires (a MessagePack <c>str</c> and a JSON string) and in URL paths, so the formatters
/// and the strict parsers are static. A parser accepts a text only when the formatter would write exactly that
/// text for the value it denotes; nothing allocates.
/// </summary>
public static class WireTimes
{
    /// <summary>The length of a date text, <c>yyyy-MM-dd</c>, in bytes.</summary>
    public const int DateLength = 10;

    /// <summary>The length of a time text, <c>HH:mm:ss.ffffff</c>, in bytes.</summary>
    public const int TimeLength = 15;

    /// <summary>The longest datetime text, with a numeric offset, in bytes; a text with <c>Z</c> is 27 bytes.</summary>
    public const int DateTimeMaxLength = 32;

    private const int DATETIME_UTC_LENGTH = 27;
    private const long TICKS_PER_MICROSECOND = TimeSpan.TicksPerMillisecond / 1000;

    /// <summary>Writes the text of a date.</summary>
    /// <param name="value">The date.</param>
    /// <param name="destination">At least <see cref="DateLength"/> bytes.</param>
    /// <returns>The bytes written, always <see cref="DateLength"/>.</returns>
    public static int FormatDate(DateOnly value, Span<byte> destination)
    {
        RequireLength(destination, DateLength);
        WriteDate(value.Year, value.Month, value.Day, destination);
        return DateLength;
    }

    /// <summary>Writes the text of a time of day, refusing a value finer than a microsecond (OT-WIRE-415).</summary>
    /// <param name="value">The time.</param>
    /// <param name="destination">At least <see cref="TimeLength"/> bytes.</param>
    /// <param name="written">The bytes written, <see cref="TimeLength"/>; zero on a refusal.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written.</returns>
    public static WireReason FormatTime(TimeOnly value, Span<byte> destination, out int written)
    {
        RequireLength(destination, TimeLength);
        written = 0;
        if (value.Ticks % TICKS_PER_MICROSECOND != 0)
        {
            return WireReason.SubMicrosecond;
        }

        WriteTime(
            value.Hour,
            value.Minute,
            value.Second,
            (int)(value.Ticks % TimeSpan.TicksPerSecond / TICKS_PER_MICROSECOND),
            destination
        );
        written = TimeLength;
        return WireReason.None;
    }

    /// <summary>
    /// Writes the text of a date and time with its offset: <c>Z</c> for a zero offset, else <c>+hh:mm</c> or
    /// <c>-hh:mm</c>. A value finer than a microsecond is refused (OT-WIRE-415).
    /// </summary>
    /// <param name="value">The date and time. A <see cref="DateTimeOffset"/> already holds a whole-minute offset up to 14 hours and a UTC instant in years 1 to 9999.</param>
    /// <param name="destination">At least <see cref="DateTimeMaxLength"/> bytes.</param>
    /// <param name="written">The bytes written (27 for <c>Z</c>, 32 otherwise); zero on a refusal.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written.</returns>
    public static WireReason FormatDateTime(
        DateTimeOffset value,
        Span<byte> destination,
        out int written
    )
    {
        RequireLength(destination, DateTimeMaxLength);
        written = 0;
        if (value.Ticks % TICKS_PER_MICROSECOND != 0)
        {
            return WireReason.SubMicrosecond;
        }

        var local = value.DateTime;
        WriteDate(local.Year, local.Month, local.Day, destination);
        destination[DateLength] = (byte)'T';
        WriteTime(
            local.Hour,
            local.Minute,
            local.Second,
            (int)(local.Ticks % TimeSpan.TicksPerSecond / TICKS_PER_MICROSECOND),
            destination[(DateLength + 1)..]
        );
        var offsetMinutes = (int)value.Offset.TotalMinutes;
        if (offsetMinutes == 0)
        {
            destination[DATETIME_UTC_LENGTH - 1] = (byte)'Z';
            written = DATETIME_UTC_LENGTH;
            return WireReason.None;
        }

        var magnitude = Math.Abs(offsetMinutes);
        destination[DATETIME_UTC_LENGTH - 1] = offsetMinutes < 0 ? (byte)'-' : (byte)'+';
        WriteTwo(magnitude / 60, destination[DATETIME_UTC_LENGTH..]);
        destination[DATETIME_UTC_LENGTH + 2] = (byte)':';
        WriteTwo(magnitude % 60, destination[(DATETIME_UTC_LENGTH + 3)..]);
        written = DateTimeMaxLength;
        return WireReason.None;
    }

    /// <summary>Reads a date from the exact bytes of its text.</summary>
    /// <param name="text">The text, <c>yyyy-MM-dd</c>, year 0001 to 9999, an existing day of the proleptic Gregorian calendar.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonCanonicalText"/>.</returns>
    public static WireReason ParseDate(ReadOnlySpan<byte> text, out DateOnly value)
    {
        value = default;
        if (text.Length != DateLength || !ReadDate(text, out var year, out var month, out var day))
        {
            return WireReason.NonCanonicalText;
        }

        value = new DateOnly(year, month, day);
        return WireReason.None;
    }

    /// <summary>Reads a time of day from the exact bytes of its text.</summary>
    /// <param name="text">The text, <c>HH:mm:ss.ffffff</c>, exactly six fraction digits, no offset.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonCanonicalText"/>.</returns>
    public static WireReason ParseTime(ReadOnlySpan<byte> text, out TimeOnly value)
    {
        value = default;
        if (text.Length != TimeLength || !ReadTime(text, out var ticks))
        {
            return WireReason.NonCanonicalText;
        }

        value = new TimeOnly(ticks);
        return WireReason.None;
    }

    /// <summary>Reads a date and time with its offset from the exact bytes of its text.</summary>
    /// <param name="text">The text: <c>yyyy-MM-ddTHH:mm:ss.ffffff</c> then <c>Z</c> or <c>+hh:mm</c> or <c>-hh:mm</c>; <c>+00:00</c> and <c>-00:00</c> are refused.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.NonCanonicalText"/>, or <see cref="WireReason.Range"/> when the UTC instant lies outside years 0001 to 9999 (OT-WIRE-411).</returns>
    public static WireReason ParseDateTime(ReadOnlySpan<byte> text, out DateTimeOffset value)
    {
        value = default;
        if (
            text.Length is not (DATETIME_UTC_LENGTH or DateTimeMaxLength)
            || !ReadDate(text[..DateLength], out var year, out var month, out var day)
            || text[DateLength] != (byte)'T'
            || !ReadTime(text.Slice(DateLength + 1, TimeLength), out var timeTicks)
        )
        {
            return WireReason.NonCanonicalText;
        }

        var offsetMinutes = 0;
        var offset = text[(DATETIME_UTC_LENGTH - 1)..];
        if (text.Length == DATETIME_UTC_LENGTH)
        {
            if (offset[0] != (byte)'Z')
            {
                return WireReason.NonCanonicalText;
            }
        }
        else
        {
            var hours = TwoDigits(offset[1..]);
            var minutes = TwoDigits(offset[4..]);
            if (
                offset[0] is not ((byte)'+' or (byte)'-')
                || offset[3] != (byte)':'
                || hours is < 0 or > 14
                || minutes is < 0 or > 59
                || (hours == 14 && minutes != 0)
                || (hours == 0 && minutes == 0)
            )
            {
                return WireReason.NonCanonicalText;
            }

            offsetMinutes = ((hours * 60) + minutes) * (offset[0] == (byte)'-' ? -1 : 1);
        }

        var localTicks = new DateTime(year, month, day).Ticks + timeTicks;
        var utcTicks = localTicks - (offsetMinutes * TimeSpan.TicksPerMinute);
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
        {
            return WireReason.Range;
        }

        value = new DateTimeOffset(localTicks, TimeSpan.FromMinutes(offsetMinutes));
        return WireReason.None;
    }

    private static bool ReadDate(ReadOnlySpan<byte> text, out int year, out int month, out int day)
    {
        year = (TwoDigits(text) * 100) + TwoDigits(text[2..]);
        month = TwoDigits(text[5..]);
        day = TwoDigits(text[8..]);
        return TwoDigits(text) >= 0
            && TwoDigits(text[2..]) >= 0
            && text[4] == (byte)'-'
            && text[7] == (byte)'-'
            && year >= 1
            && month is >= 1 and <= 12
            && day >= 1
            && day <= DateTime.DaysInMonth(year, month);
    }

    /// <summary>Reads <c>HH:mm:ss.ffffff</c> to ticks since midnight.</summary>
    private static bool ReadTime(ReadOnlySpan<byte> text, out long ticks)
    {
        ticks = 0;
        var hour = TwoDigits(text);
        var minute = TwoDigits(text[3..]);
        var second = TwoDigits(text[6..]);
        var micros = 0;
        if (
            hour is < 0 or > 23
            || minute is < 0 or > 59
            || second is < 0 or > 59
            || text[2] != (byte)':'
            || text[5] != (byte)':'
            || text[8] != (byte)'.'
        )
        {
            return false;
        }

        for (var i = 9; i < TimeLength; i++)
        {
            var digit = text[i] - (byte)'0';
            if (digit is < 0 or > 9)
            {
                return false;
            }

            micros = (micros * 10) + digit;
        }

        ticks =
            (((hour * 60L) + minute) * 60L + second) * TimeSpan.TicksPerSecond
            + (micros * TICKS_PER_MICROSECOND);
        return true;
    }

    /// <summary>The value of two ASCII digits, or -1 when either is not a digit.</summary>
    private static int TwoDigits(ReadOnlySpan<byte> text)
    {
        var tens = text[0] - (byte)'0';
        var ones = text[1] - (byte)'0';
        return tens is < 0 or > 9 || ones is < 0 or > 9 ? -1 : (tens * 10) + ones;
    }

    private static void WriteDate(int year, int month, int day, Span<byte> destination)
    {
        WriteTwo(year / 100, destination);
        WriteTwo(year % 100, destination[2..]);
        destination[4] = (byte)'-';
        WriteTwo(month, destination[5..]);
        destination[7] = (byte)'-';
        WriteTwo(day, destination[8..]);
    }

    private static void WriteTime(
        int hour,
        int minute,
        int second,
        int micros,
        Span<byte> destination
    )
    {
        WriteTwo(hour, destination);
        destination[2] = (byte)':';
        WriteTwo(minute, destination[3..]);
        destination[5] = (byte)':';
        WriteTwo(second, destination[6..]);
        destination[8] = (byte)'.';
        for (var i = TimeLength - 1; i >= 9; i--)
        {
            destination[i] = (byte)('0' + (micros % 10));
            micros /= 10;
        }
    }

    private static void WriteTwo(int value, Span<byte> destination)
    {
        destination[0] = (byte)('0' + (value / 10));
        destination[1] = (byte)('0' + (value % 10));
    }

    private static void RequireLength(Span<byte> destination, int length)
    {
        if (destination.Length < length)
        {
            throw new ArgumentException(
                $"The destination must hold at least {length} bytes.",
                nameof(destination)
            );
        }
    }
}
