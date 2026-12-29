// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The date, time, datetime and uuid texts, against the .NET types as oracles, and the boolean, nullable, enum and duration kinds.</summary>
internal sealed class TimeAndUuidTests
{
    [Test]
    public void EveryRandomDateTimeWritesTheTextTheGrammarSaysAndReadsBack()
    {
        var codec = WireKindCodecs.Scalar("datetime")!;
        var prng = new Prng(0xda7e71);
        Span<byte> text = stackalloc byte[WireTimes.DateTimeMaxLength];
        for (var i = 0; i < 50_000; i++)
        {
            var value = (DateTimeOffset)codec.RandomValue(prng);
            Expect.That(
                WireTimes.FormatDateTime(value, text, out var written) == WireReason.None,
                "format"
            );
            var offset = value.Offset;
            var suffix =
                offset == TimeSpan.Zero
                    ? "Z"
                    : (offset < TimeSpan.Zero ? "-" : "+")
                        + Math.Abs(offset.Hours).ToString("00", CultureInfo.InvariantCulture)
                        + ":"
                        + Math.Abs(offset.Minutes).ToString("00", CultureInfo.InvariantCulture);
            var expected =
                value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture)
                + suffix;
            Expect.That(Encoding.ASCII.GetString(text[..written]) == expected, $"{expected}");
            Expect.That(
                WireTimes.ParseDateTime(text[..written], out var back) == WireReason.None
                    && back.EqualsExact(value),
                $"{expected} did not read back"
            );
        }
    }

    [Test]
    public void EveryDayAndEveryMicrosecondClassRoundTrips()
    {
        Span<byte> text = stackalloc byte[WireTimes.DateTimeMaxLength];
        for (var day = DateOnly.MinValue.DayNumber; day <= DateOnly.MaxValue.DayNumber; day += 7)
        {
            var date = DateOnly.FromDayNumber(day);
            var length = WireTimes.FormatDate(date, text);
            Expect.That(
                Encoding.ASCII.GetString(text[..length])
                    == date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    && WireTimes.ParseDate(text[..length], out var back) == WireReason.None
                    && back == date,
                $"{date}"
            );
        }

        foreach (var micros in new[] { 0, 1, 9, 10, 99, 100, 999, 1000, 99_999, 100_000, 999_999 })
        {
            var time = new TimeOnly(12, 34, 56).Add(TimeSpan.FromTicks(micros * 10L));
            Expect.That(
                WireTimes.FormatTime(time, text, out var length) == WireReason.None,
                "format"
            );
            Expect.That(
                Encoding.ASCII.GetString(text[..length]) == $"12:34:56.{micros:000000}"
                    && WireTimes.ParseTime(text[..length], out var back) == WireReason.None
                    && back == time,
                $"{micros}"
            );
        }
    }

    [Test]
    public void ASubMicrosecondValueIsRefusedAndNothingIsWritten()
    {
        for (var ticks = 1; ticks < 10; ticks++)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var time = new TimeOnly(1, 2, 3).Add(TimeSpan.FromTicks(ticks));
            var instant = new DateTimeOffset(2026, 11, 15, 1, 2, 3, TimeSpan.Zero).AddTicks(ticks);
            Expect.That(
                new MessagePackWriter(buffer).WriteTime(time) == WireReason.SubMicrosecond,
                "msgpack time"
            );
            Expect.That(
                new JsonWriter(buffer).WriteTime(time) == WireReason.SubMicrosecond,
                "json time"
            );
            Expect.That(
                new MessagePackWriter(buffer).WriteDateTime(instant) == WireReason.SubMicrosecond,
                "msgpack datetime"
            );
            Expect.That(
                new JsonWriter(buffer).WriteDateTime(instant) == WireReason.SubMicrosecond,
                "json datetime"
            );
            Expect.That(buffer.WrittenCount == 0, "a refusal wrote bytes");
        }

        // A TimeSpan of 15 ticks is 1.5 microseconds; 10 ticks is the duration 1 (number-text section 8).
        Expect.That(
            WireDuration.TryFromTimeSpan(TimeSpan.FromTicks(15), out _)
                == WireReason.SubMicrosecond,
            "15 ticks"
        );
        Expect.That(
            WireDuration.TryFromTimeSpan(TimeSpan.FromTicks(10), out var one) == WireReason.None
                && one == 1,
            "10 ticks"
        );
    }

    [Test]
    public void DateTimeTextsAreRefusedForEveryDeviationFromTheGrammar()
    {
        var refused = new (string Text, WireReason Reason)[]
        {
            ("2026-11-15T14:30:00.000000+14:00", WireReason.None),
            ("2026-11-15T14:30:00.000000-14:00", WireReason.None),
            ("2026-11-15T14:30:00.000000+14:01", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000+15:00", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000+05:60", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000+5:00", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000+0500", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000+00:00", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000-00:00", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000Z ", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.00000Z", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00,000000Z", WireReason.NonCanonicalText),
            ("2026-11-15T14.30.00.000000Z", WireReason.NonCanonicalText),
            ("2026/11/15T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2026-11-15T14:60:00.000000Z", WireReason.NonCanonicalText),
            ("2026-13-15T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2026-00-15T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2026-11-00T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2026-11-31T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2025-02-29T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2024-02-29T14:30:00.000000Z", WireReason.None),
            ("1900-02-29T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2000-02-29T14:30:00.000000Z", WireReason.None),
            ("0000-12-31T23:59:59.999999Z", WireReason.NonCanonicalText),
            ("+2026-11-15T14:30:00.000000Z", WireReason.NonCanonicalText),
            ("2026-11-15T14:30:00.000000١Z", WireReason.NonCanonicalText),
            ("0001-01-01T00:00:00.000000+00:01", WireReason.Range),
            ("0001-01-01T00:00:00.000000-00:01", WireReason.None),
            ("0001-01-01T00:00:00.000000+14:00", WireReason.Range),
            ("9999-12-31T23:59:59.999999-00:01", WireReason.Range),
            ("9999-12-31T23:59:59.999999+00:01", WireReason.None),
            ("9999-12-31T23:59:59.999999-14:00", WireReason.Range),
            ("9999-12-31T23:59:59.999999Z", WireReason.None),
        };
        foreach (var (text, reason) in refused)
        {
            var got = WireTimes.ParseDateTime(Encoding.UTF8.GetBytes(text), out _);
            Expect.That(got == reason, $"{text}: {got}, expected {reason}");
        }

        var dates = new (string Text, WireReason Reason)[]
        {
            ("2026-11-15", WireReason.None),
            ("2026-11-5", WireReason.NonCanonicalText),
            ("2026-11-15 ", WireReason.NonCanonicalText),
            ("26-11-15", WireReason.NonCanonicalText),
            ("2026.11.15", WireReason.NonCanonicalText),
            ("-001-11-15", WireReason.NonCanonicalText),
        };
        foreach (var (text, reason) in dates)
        {
            var got = WireTimes.ParseDate(Encoding.UTF8.GetBytes(text), out _);
            Expect.That(got == reason, $"{text}: {got}, expected {reason}");
        }

        var times = new (string Text, WireReason Reason)[]
        {
            ("23:59:59.999999", WireReason.None),
            ("23:59:59.99999", WireReason.NonCanonicalText),
            ("23:59:59,999999", WireReason.NonCanonicalText),
            ("9:30:00.000000", WireReason.NonCanonicalText),
            ("09:30:00.00000a", WireReason.NonCanonicalText),
            ("09-30-00.000000", WireReason.NonCanonicalText),
        };
        foreach (var (text, reason) in times)
        {
            var got = WireTimes.ParseTime(Encoding.UTF8.GetBytes(text), out _);
            Expect.That(got == reason, $"{text}: {got}, expected {reason}");
        }
    }

    [Test]
    public void ADateTimeInKindsOfTheOtherWireIsWrongType()
    {
        foreach (
            var hex in new[]
            {
                "01",
                "cf0000000000000000",
                "d6ff00000000",
                "c40161",
                "90",
                "c3",
                "d81100000000000000000000000000000000",
            }
        )
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            Expect.That(reader.ReadDateTime(out _) == WireReason.WrongType, hex);
            var date = new MessagePackReader(Convert.FromHexString(hex));
            Expect.That(date.ReadDate(out _) == WireReason.WrongType, hex);
            var time = new MessagePackReader(Convert.FromHexString(hex));
            Expect.That(time.ReadTime(out _) == WireReason.WrongType, hex);
        }

        foreach (var text in new[] { "20261115", "true", "[]", "{}", "0" })
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            Expect.That(reader.ReadDate(out _) == WireReason.WrongType, text);
        }
    }

    [Test]
    public void UuidTextAndBytesFollowRfc9562()
    {
        var prng = new Prng(0x0b1d);
        var codec = WireKindCodecs.Scalar("uuid")!;
        Span<byte> text = stackalloc byte[WireUuid.TextLength];
        Span<byte> bytes = stackalloc byte[16];
        for (var i = 0; i < 20_000; i++)
        {
            var value = (Guid)codec.RandomValue(prng);
            Expect.That(WireUuid.Format(value, text) == WireUuid.TextLength, "length");
            Expect.That(Encoding.ASCII.GetString(text) == value.ToString("D"), $"{value}");
            Expect.That(
                WireUuid.Parse(text, out var back) == WireReason.None && back == value,
                $"{value} did not read back"
            );
            // The text order is the byte order of the ext payload, never Guid.ToByteArray's.
            _ = value.TryWriteBytes(bytes, bigEndian: true, out _);
            Expect.That(
                Convert.ToHexStringLower(bytes) == value.ToString("N"),
                $"{value}: bytes differ from the text digits"
            );
        }

        var buffer = new ArrayBufferWriter<byte>();
        new MessagePackWriter(buffer).WriteUuid(Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"));
        Expect.That(
            Convert.ToHexStringLower(buffer.WrittenSpan) == "d811000102030405060708090a0b0c0d0e0f",
            "the byte-order vector, written again"
        );
    }

    [Test]
    public void UuidTextsOtherThanTheCanonicalOneAreRefused()
    {
        const string GOOD = "123e4567-e89b-42d3-a456-426614174000";
        var refused = new[]
        {
            GOOD.ToUpperInvariant(),
            "123E4567-e89b-42d3-a456-426614174000",
            "{" + GOOD + "}",
            "(" + GOOD + ")",
            GOOD.Replace("-", string.Empty, StringComparison.Ordinal),
            "urn:uuid:" + GOOD,
            GOOD + " ",
            " " + GOOD,
            GOOD[..35],
            GOOD + "0",
            GOOD.Replace('-', '_'),
            GOOD.Replace("e89b", "e89g", StringComparison.Ordinal),
            "123e4567-e89b-42d3-a456-42661417400é",
            "0x" + GOOD[2..],
        };
        foreach (var text in refused)
        {
            var got = WireUuid.Parse(Encoding.UTF8.GetBytes(text), out var value);
            Expect.That(
                got == WireReason.NonCanonicalText && value == Guid.Empty,
                $"{text}: {got}"
            );
        }

        Expect.That(
            WireUuid.Parse(Encoding.ASCII.GetBytes(GOOD), out _) == WireReason.None,
            "the good text"
        );
    }

    [Test]
    public void BooleanAndNullableOnBothWires()
    {
        foreach (var value in new[] { true, false })
        {
            var buffer = new ArrayBufferWriter<byte>();
            new MessagePackWriter(buffer).WriteBoolean(value);
            Expect.That(
                buffer.WrittenSpan[0] == (value ? 0xc3 : 0xc2) && buffer.WrittenCount == 1,
                "msgpack bool"
            );
            var json = new ArrayBufferWriter<byte>();
            new JsonWriter(json).WriteBoolean(value);
            Expect.That(
                Encoding.ASCII.GetString(json.WrittenSpan) == (value ? "true" : "false"),
                "json bool"
            );
        }

        // The value is set only when the read itself succeeded, even if the text then fails to end (Finish).
        var cases = new (string Text, WireReason Reason, bool Value)[]
        {
            ("0", WireReason.WrongType, false),
            ("1", WireReason.WrongType, false),
            ("\"true\"", WireReason.WrongType, false),
            ("[true]", WireReason.WrongType, false),
            ("null", WireReason.NullNotAllowed, false),
            ("True", WireReason.Syntax, false),
            ("TRUE", WireReason.Syntax, false),
            ("tru", WireReason.UnderRead, false),
            ("trux", WireReason.Syntax, false),
            ("falsey", WireReason.Syntax, false),
            (" true", WireReason.Syntax, false),
            ("true ", WireReason.Syntax, true),
            ("truetrue", WireReason.Syntax, true),
            ("", WireReason.UnderRead, false),
        };
        foreach (var (text, reason, expected) in cases)
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            var got = reader.ReadBoolean(out var value);
            if (got == WireReason.None)
            {
                got = reader.Finish();
            }

            Expect.That(got == reason && value == expected, $"{text}: {got}, expected {reason}");
        }

        var nullable = new MessagePackReader(Convert.FromHexString("c0"));
        Expect.That(
            nullable.ReadNullable(out var isNull) == WireReason.None
                && isNull
                && nullable.Finish() == WireReason.None,
            "msgpack nil"
        );
        var present = new MessagePackReader(Convert.FromHexString("c3"));
        Expect.That(
            present.ReadNullable(out isNull) == WireReason.None && !isNull && present.Position == 0,
            "msgpack not nil is left unread"
        );
        Expect.That(new MessagePackReader([]).ReadNullable(out _) == WireReason.UnderRead, "empty");
        Expect.That(new JsonReader([]).ReadNullable(out _) == WireReason.UnderRead, "empty json");
        var json2 = new JsonReader("null"u8);
        Expect.That(
            json2.ReadNullable(out isNull) == WireReason.None
                && isNull
                && json2.Finish() == WireReason.None,
            "json null"
        );
        Expect.That(new JsonReader("nil"u8).ReadNullable(out _) == WireReason.Syntax, "nil");
    }

    [Test]
    public void EnumsAndFlagsAreJudgedAgainstTheDeclaredValues()
    {
        ReadOnlySpan<int> colors = [1, 2, 5];
        foreach (var value in new[] { 1, 2, 5 })
        {
            Expect.That(WireEnums.CheckEnum(value, colors) == WireReason.None, $"{value}");
        }

        foreach (var value in new[] { 0, 3, 4, 6, -1, int.MaxValue, int.MinValue })
        {
            Expect.That(
                WireEnums.CheckEnum(value, colors) == WireReason.UndeclaredEnum,
                $"{value}"
            );
        }

        ReadOnlySpan<sbyte> levels = [-1, 0, 5];
        Expect.That(WireEnums.CheckEnum<sbyte>(-1, levels) == WireReason.None, "negative member");
        Expect.That(WireEnums.CheckEnum<sbyte>(-2, levels) == WireReason.UndeclaredEnum, "-2");
        Expect.That(
            WireEnums.CheckEnum(0, ReadOnlySpan<int>.Empty) == WireReason.UndeclaredEnum,
            "empty set"
        );

        ReadOnlySpan<byte> permission = [1, 2, 4];
        for (var value = 0; value < 256; value++)
        {
            var expected = value < 8 ? WireReason.None : WireReason.FlagsMask;
            Expect.That(
                WireEnums.CheckFlags((byte)value, permission) == expected,
                $"flags {value}"
            );
        }

        Expect.That(
            WireEnums.CheckFlags(0, ReadOnlySpan<int>.Empty) == WireReason.None,
            "zero is legal with no members"
        );
        Expect.That(
            WireEnums.CheckFlags(1, ReadOnlySpan<int>.Empty) == WireReason.FlagsMask,
            "any bit with no members"
        );
        ReadOnlySpan<uint> wide = [0x8000_0000, 1];
        Expect.That(WireEnums.CheckFlags(0x8000_0001u, wide) == WireReason.None, "the top bit");
        Expect.That(
            WireEnums.CheckFlags(0x4000_0000u, wide) == WireReason.FlagsMask,
            "a bit outside"
        );
    }

    [Test]
    public void ADurationIsAnInt64OfMicrosecondsAndATimeSpanHoldsOnlyPartOfIt()
    {
        foreach (
            var micros in new long[]
            {
                0,
                1,
                -1,
                1_000_000,
                86_400_000_000,
                -86_400_000_000,
                long.MaxValue,
                long.MinValue,
            }
        )
        {
            var buffer = new ArrayBufferWriter<byte>();
            new MessagePackWriter(buffer).WriteInt64(micros);
            var reader = new MessagePackReader(buffer.WrittenSpan);
            Expect.That(
                reader.ReadInt64(out var back) == WireReason.None && back == micros,
                $"{micros}"
            );
            var span = WireDuration.TryToTimeSpan(micros, out var timeSpan);
            var fits = micros is >= -922_337_203_685_477_580 and <= 922_337_203_685_477_580;
            Expect.That((span == WireReason.None) == fits, $"{micros}: {span}");
            if (fits)
            {
                Expect.That(
                    WireDuration.TryFromTimeSpan(timeSpan, out var again) == WireReason.None
                        && again == micros,
                    $"{micros} round trip through TimeSpan"
                );
            }
            else
            {
                Expect.That(span == WireReason.Range, $"{micros}: the refusal is range");
            }
        }
    }
}
