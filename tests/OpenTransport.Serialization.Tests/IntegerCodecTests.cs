// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>Integers on both wires: the shortest form of OT-WIRE-101 is the only one written and the only one read.</summary>
internal sealed class IntegerCodecTests
{
    private static readonly (string Kind, BigInteger Min, BigInteger Max)[] KINDS =
    [
        ("int8", sbyte.MinValue, sbyte.MaxValue),
        ("int16", short.MinValue, short.MaxValue),
        ("int32", int.MinValue, int.MaxValue),
        ("int64", long.MinValue, long.MaxValue),
        ("uint8", 0, byte.MaxValue),
        ("uint16", 0, ushort.MaxValue),
        ("uint32", 0, uint.MaxValue),
        ("uint64", 0, ulong.MaxValue),
    ];

    [Test]
    public void OnlyTheShortestFormIsWrittenAndRead()
    {
        foreach (var value in InterestingValues())
        {
            foreach (var (kind, min, max) in KINDS)
            {
                var codec = KindCodecs.For(kind)!;
                var shortest = Shortest(value);
                foreach (
                    var format in new byte[] { 0xcc, 0xcd, 0xce, 0xcf, 0xd0, 0xd1, 0xd2, 0xd3 }
                )
                {
                    var bytes = Encode(value, format);
                    if (bytes is null)
                    {
                        continue;
                    }

                    var reason = codec.ReadMsgPack(bytes, out _);
                    var expected =
                        format != shortest ? WireReason.NonShortest
                        : value < min || value > max ? WireReason.Range
                        : WireReason.None;
                    Expect.That(
                        reason == expected,
                        $"{kind} {value} in format {format:x2}: {reason.ToCode()}, expected {expected.ToCode()}"
                    );
                }

                var fixint = EncodeShortest(value);
                var shortestReason = codec.ReadMsgPack(fixint, out var read);
                var shortestExpected =
                    value < min || value > max ? WireReason.Range : WireReason.None;
                Expect.That(
                    shortestReason == shortestExpected,
                    $"{kind} {value} shortest {Convert.ToHexString(fixint)}: {shortestReason.ToCode()}"
                );
                if (shortestExpected == WireReason.None)
                {
                    Expect.That(
                        codec.WriteMsgPack(read!, out var written) == WireReason.None
                            && written.AsSpan().SequenceEqual(fixint),
                        $"{kind} {value}: the writer does not write {Convert.ToHexString(fixint)}"
                    );
                }

                // Every proper prefix is an under-read, and a byte after the value is trailing.
                for (var length = 0; length < fixint.Length; length++)
                {
                    Expect.That(
                        codec.ReadMsgPack(fixint[..length], out _) == WireReason.UnderRead,
                        $"{kind} {value}: prefix of {length} bytes"
                    );
                }

                if (shortestExpected == WireReason.None)
                {
                    Expect.That(
                        codec.ReadMsgPack([.. fixint, 0], out _) == WireReason.TrailingBytes,
                        $"{kind} {value}: trailing byte"
                    );
                }
            }
        }
    }

    [Test]
    public void Int128AndUint128AreAlwaysFixext16()
    {
        var int128 = KindCodecs.For("int128")!;
        var uint128 = KindCodecs.For("uint128")!;
        foreach (
            var value in InterestingValues()
                .Concat([
                    BigInteger.Pow(2, 127) - 1,
                    -BigInteger.Pow(2, 127),
                    BigInteger.Pow(2, 128) - 1,
                    BigInteger.Pow(2, 100),
                ])
        )
        {
            if (value >= -BigInteger.Pow(2, 127) && value < BigInteger.Pow(2, 127))
            {
                var bytes = Write(int128, value);
                Expect.That(
                    bytes.Length == 18 && bytes[0] == 0xd8 && bytes[1] == 0x15,
                    $"int128 {value}"
                );
                Expect.That(
                    int128.ReadMsgPack(bytes, out var read) == WireReason.None
                        && ((Int128)read!) == (Int128)value,
                    $"int128 {value} reads back"
                );
                Expect.That(
                    Convert.ToHexString(bytes[2..]) == TwosComplement(value),
                    $"int128 {value}: two's complement big-endian"
                );
            }

            if (value >= 0 && value < BigInteger.Pow(2, 128))
            {
                var bytes = Write(uint128, value);
                Expect.That(
                    bytes.Length == 18 && bytes[0] == 0xd8 && bytes[1] == 0x16,
                    $"uint128 {value}"
                );
                Expect.That(
                    uint128.ReadMsgPack(bytes, out var read) == WireReason.None
                        && ((UInt128)read!) == (UInt128)value,
                    $"uint128 {value} reads back"
                );
            }
        }

        Expect.That(
            int128.ReadMsgPack([0x05], out _) == WireReason.WrongType,
            "an int family value in an int128 slot"
        );
        Expect.That(
            uint128.ReadMsgPack([0xcc, 0x05], out _) == WireReason.WrongType,
            "a uint 8 in a uint128 slot"
        );
    }

    [Test]
    public void JsonIntegersAreCanonicalTextOnly()
    {
        var all = KINDS
            .Append(("int128", -BigInteger.Pow(2, 127), BigInteger.Pow(2, 127) - 1))
            .Append(("uint128", 0, BigInteger.Pow(2, 128) - 1));
        foreach (var (kind, min, max) in all)
        {
            var codec = KindCodecs.For(kind)!;
            var bound = Math.Max(
                max.ToString(CultureInfo.InvariantCulture).Length,
                min.ToString(CultureInfo.InvariantCulture).Length
            );
            foreach (
                var value in new[] { min, min + 1, -1, 0, 1, 9, 10, 99, 100, max - 1, max }
                    .Where(v => v >= min && v <= max)
                    .Distinct()
            )
            {
                var text = value.ToString(CultureInfo.InvariantCulture);
                Expect.That(
                    codec.ReadJson(Encoding.ASCII.GetBytes(text), out var read) == WireReason.None,
                    $"{kind} {text} is refused"
                );
                Expect.That(
                    codec.WriteJson(read!, out var written) == WireReason.None
                        && Encoding.ASCII.GetString(written) == text,
                    $"{kind} {text} is not written back"
                );
                foreach (var (variant, reason) in Variants(text))
                {
                    // A text that is not JSON, or not a number, is refused before its length is judged.
                    var expected =
                        reason is WireReason.Syntax or WireReason.WrongType
                        || variant.Length <= bound
                            ? reason
                            : WireReason.TooLong;
                    var actual = codec.ReadJson(Encoding.ASCII.GetBytes(variant), out _);
                    Expect.That(
                        actual == expected,
                        $"{kind} {variant}: {actual.ToCode()}, expected {expected.ToCode()}"
                    );
                }
            }

            Expect.That(
                codec.ReadJson(
                    Encoding.ASCII.GetBytes((max + 1).ToString(CultureInfo.InvariantCulture)),
                    out _
                ) == WireReason.Range,
                $"{kind} above the maximum"
            );
            if (min < 0)
            {
                Expect.That(
                    codec.ReadJson(
                        Encoding.ASCII.GetBytes((min - 1).ToString(CultureInfo.InvariantCulture)),
                        out _
                    ) == WireReason.Range,
                    $"{kind} below the minimum"
                );
            }
            else
            {
                Expect.That(
                    codec.ReadJson("-1"u8.ToArray(), out _) == WireReason.Range,
                    $"{kind} below zero"
                );
            }

            Expect.That(
                codec.ReadJson(Encoding.ASCII.GetBytes(new string('1', bound + 1)), out _)
                    == WireReason.TooLong,
                $"{kind} one byte over the bound"
            );
        }
    }

    private static IEnumerable<(string Text, WireReason Reason)> Variants(string text)
    {
        var digits = text.TrimStart('-');
        yield return ("+" + digits, WireReason.Syntax);
        yield return (" " + text, WireReason.Syntax);
        yield return (text + " ", WireReason.Syntax);
        yield return (text + ".0", WireReason.NonCanonicalText);
        yield return (text + "e0", WireReason.NonCanonicalText);
        yield return (text + "E+0", WireReason.NonCanonicalText);
        yield return ("\"" + text + "\"", WireReason.WrongType);
        yield return (text + "x", WireReason.Syntax);
        if (digits != "0" && text.Length < 8)
        {
            yield return (
                (text.StartsWith('-', StringComparison.Ordinal) ? "-0" : "0") + digits,
                WireReason.Syntax
            );
        }
    }

    private static byte[] Write(KindCodec codec, BigInteger value)
    {
        var parsed = codec.ParseValue(
            System.Text.Json.JsonElement.Parse($"{{\"int\":\"{value}\"}}")
        );
        _ = codec.WriteMsgPack(parsed, out var bytes);
        return bytes;
    }

    private static string TwosComplement(BigInteger value)
    {
        var unsigned = value < 0 ? value + BigInteger.Pow(2, 128) : value;
        return unsigned
            .ToString("x32", CultureInfo.InvariantCulture)
            .TrimStart('0')
            .PadLeft(32, '0')
            .ToUpperInvariant();
    }

    /// <summary>The boundaries of every format, a little each side, all of int8 and uint8, and a spread of powers of two.</summary>
    private static IEnumerable<BigInteger> InterestingValues()
    {
        var values = new SortedSet<BigInteger>();
        for (var v = -300; v <= 300; v++)
        {
            values.Add(v);
        }

        for (
            var bits = 8;
            bits <= 64;
            bits +=
                    bits < 32 ? 8
                    : bits == 32 ? 16
                    : 1
        )
        {
            foreach (
                var edge in new[]
                {
                    BigInteger.Pow(2, bits),
                    BigInteger.Pow(2, bits - 1),
                    -BigInteger.Pow(2, bits - 1),
                }
            )
            {
                for (var d = -2; d <= 2; d++)
                {
                    values.Add(edge + d);
                }
            }
        }

        var prng = new Prng(0x1234);
        for (var i = 0; i < 300; i++)
        {
            values.Add(
                (BigInteger)(prng.NextUInt64() >> prng.Next(64))
                    * ((prng.NextUInt64() & 1) == 0 ? 1 : -1)
            );
        }

        return values.Where(v => v >= -BigInteger.Pow(2, 63) && v < BigInteger.Pow(2, 64));
    }

    /// <summary>The one shortest format of the value (OT-WIRE-101), written from the rule.</summary>
    private static byte Shortest(BigInteger value) =>
        value >= 0
            ? value <= 127
                ? (byte)0x00
                : value <= byte.MaxValue
                    ? (byte)0xcc
                    : value <= ushort.MaxValue
                        ? (byte)0xcd
                        : value <= uint.MaxValue
                            ? (byte)0xce
                            : (byte)0xcf
            : value >= -32
                ? (byte)0xe0
                : value >= sbyte.MinValue
                    ? (byte)0xd0
                    : value >= short.MinValue
                        ? (byte)0xd1
                        : value >= int.MinValue
                            ? (byte)0xd2
                            : (byte)0xd3;

    private static byte[] EncodeShortest(BigInteger value)
    {
        var format = Shortest(value);
        return format switch
        {
            0x00 => [(byte)value],
            0xe0 => [(byte)(sbyte)value],
            _ => Encode(value, format)!,
        };
    }

    /// <summary>The value in the given format, or null when the format cannot hold it.</summary>
    private static byte[]? Encode(BigInteger value, byte format)
    {
        var width = format switch
        {
            0xcc or 0xd0 => 1,
            0xcd or 0xd1 => 2,
            0xce or 0xd2 => 4,
            _ => 8,
        };
        var signed = format >= 0xd0;
        var limit = BigInteger.Pow(2, width * 8);
        if (signed ? value < -(limit / 2) || value >= limit / 2 : value < 0 || value >= limit)
        {
            return null;
        }

        var unsigned = value < 0 ? value + limit : value;
        var bytes = new byte[1 + width];
        bytes[0] = format;
        for (var i = width; i >= 1; i--)
        {
            bytes[i] = (byte)(unsigned & 0xff);
            unsigned >>= 8;
        }

        return bytes;
    }
}
