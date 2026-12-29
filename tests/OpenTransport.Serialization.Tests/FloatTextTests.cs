// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The canonical text of the binary floats against three opinions: the spec algorithm written again with
/// exact rationals, the runtime's shortest formatter and parser (for the widths it has), and the big-integer
/// search of the implementation run at the precisions of binary16, binary32 and binary64 as well as binary128.
/// </summary>
internal sealed class FloatTextTests
{
    private const int HALF_PRECISION = 11;
    private const int HALF_EXPONENT_BITS = 5;
    private const int SINGLE_PRECISION = 24;
    private const int SINGLE_EXPONENT_BITS = 8;
    private const int DOUBLE_PRECISION = 53;
    private const int DOUBLE_EXPONENT_BITS = 11;

    [Test]
    public void EveryFiniteHalfHasTheSpecText()
    {
        var count = 0;
        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            var value = BitConverter.UInt16BitsToHalf((ushort)bits);
            if (!Half.IsFinite(value))
            {
                continue;
            }

            var expected = SpecText((ulong)bits, HALF_PRECISION, HALF_EXPONENT_BITS);
            var actual = Format(value);
            Expect.That(actual == expected, $"binary16 {bits:x4}: text {actual}, spec {expected}");
            Expect.That(
                SearchText((ulong)bits, HALF_PRECISION, HALF_EXPONENT_BITS) == expected,
                $"binary16 {bits:x4}: big-integer search gave another text"
            );
            Expect.That(
                JsonNumbers.ParseBinary16(Encoding.UTF8.GetBytes(expected), out var parsed)
                    == WireReason.None
                    && BitConverter.HalfToUInt16Bits(parsed) == bits,
                $"binary16 {bits:x4}: {expected} does not read back"
            );
            count++;
        }

        Expect.That(count == 63488, $"{count} finite halves");
    }

    [Test]
    public void RandomSinglesHaveTheSpecText()
    {
        var prng = new Prng(0x5eed0001);
        for (var i = 0; i < 40_000; i++)
        {
            var bits = (uint)prng.NextUInt64();
            if (i < 512)
            {
                bits = (uint)i | (i % 2 == 0 ? 0 : 0x80000000u);
            }

            var value = BitConverter.UInt32BitsToSingle(bits);
            if (!float.IsFinite(value))
            {
                continue;
            }

            var expected = SpecText(bits, SINGLE_PRECISION, SINGLE_EXPONENT_BITS);
            Expect.That(
                Format(value) == expected,
                $"binary32 {bits:x8}: text {Format(value)}, spec {expected}"
            );
            Expect.That(
                SearchText(bits, SINGLE_PRECISION, SINGLE_EXPONENT_BITS) == expected,
                $"binary32 {bits:x8}: big-integer search gave another text"
            );
            Expect.That(
                JsonNumbers.ParseBinary32(Encoding.UTF8.GetBytes(expected), out var parsed)
                    == WireReason.None
                    && BitConverter.SingleToUInt32Bits(parsed) == bits,
                $"binary32 {bits:x8}: {expected} does not read back"
            );
        }
    }

    [Test]
    public void RandomDoublesHaveTheSpecText()
    {
        var prng = new Prng(0x5eed0002);
        for (var i = 0; i < 20_000; i++)
        {
            var bits = prng.NextUInt64();
            if (i < 512)
            {
                bits = (ulong)(uint)i | (i % 2 == 0 ? 0 : 0x8000000000000000UL);
            }
            else if (i < 2000)
            {
                bits =
                    ((ulong)(uint)(i % 2047) << 52)
                    | (prng.NextUInt64() & (i % 3 == 0 ? 0UL : 0xfffffffffffffUL));
            }

            var value = BitConverter.UInt64BitsToDouble(bits);
            if (!double.IsFinite(value))
            {
                continue;
            }

            var expected = SpecText(bits, DOUBLE_PRECISION, DOUBLE_EXPONENT_BITS);
            Expect.That(
                Format(value) == expected,
                $"binary64 {bits:x16}: text {Format(value)}, spec {expected}"
            );
            Expect.That(
                SearchText(bits, DOUBLE_PRECISION, DOUBLE_EXPONENT_BITS) == expected,
                $"binary64 {bits:x16}: big-integer search gave another text"
            );
            Expect.That(
                JsonNumbers.ParseBinary64(Encoding.UTF8.GetBytes(expected), out var parsed)
                    == WireReason.None
                    && BitConverter.DoubleToUInt64Bits(parsed) == bits,
                $"binary64 {bits:x16}: {expected} does not read back"
            );
        }
    }

    [Test]
    public void EveryPowerOfTwoOfBinary64HasTheSpecText()
    {
        // Powers of two have an asymmetric rounding interval, the case where shortest-digit algorithms go wrong.
        for (ulong exponent = 0; exponent < 2047; exponent++)
        {
            var bits = exponent << 52;
            var expected = SpecText(bits, DOUBLE_PRECISION, DOUBLE_EXPONENT_BITS);
            Expect.That(
                SearchText(bits, DOUBLE_PRECISION, DOUBLE_EXPONENT_BITS) == expected,
                $"binary64 {bits:x16}: big-integer search gave another text"
            );
            Expect.That(
                Format(BitConverter.UInt64BitsToDouble(bits)) == expected,
                $"binary64 {bits:x16}: runtime text differs from the spec text {expected}"
            );
        }
    }

    [Test]
    public void Binary128HasTheSpecText()
    {
        var prng = new Prng(0x5eed0003);
        var checkedValues = 0;
        for (var i = 0; i < 700; i++)
        {
            UInt128 bits = i switch
            {
                0 => 1,
                1 => UInt128.One << 112,
                2 => (UInt128)0x7ffe << 112 | ((UInt128.One << 112) - 1),
                3 => (UInt128)0x3fff << 112,
                4 => (UInt128)0x3ffb << 112 | 0x999999999999 << 64 | 0x999999999999999aUL,
                _ when i < 400 => prng.NextUInt128() & ~((UInt128)0x8000 << 112),
                _ => (UInt128)(ulong)((i - 400) * 107 % 32766 + 1) << 112,
            };
            bits &= ~((UInt128)0x8000 << 112);
            if (((bits >> 112) & 0x7fff) == 0x7fff)
            {
                continue;
            }

            var expected = SpecText(bits, 113, 15);
            var actual = new Binary128(bits).ToString();
            Expect.That(
                actual == expected,
                $"binary128 {bits:x32}: text {actual}, spec {expected}"
            );
            Expect.That(
                JsonNumbers.ParseBinary128(Encoding.UTF8.GetBytes(expected), out var parsed)
                    == WireReason.None
                    && parsed.Bits == bits,
                $"binary128 {bits:x32}: {expected} does not read back"
            );
            checkedValues++;
        }

        Expect.That(checkedValues > 600, $"only {checkedValues} binary128 values were checked");
    }

    [Test]
    public void ParsingRoundsLikeTheRuntimeAtTheNarrowWidths()
    {
        var prng = new Prng(0x5eed0004);
        var text = new StringBuilder();
        for (var i = 0; i < 30_000; i++)
        {
            text.Clear();
            var digitCount = prng.Between(1, 24);
            for (var d = 0; d < digitCount; d++)
            {
                text.Append((char)('0' + prng.Next(10)));
            }

            var exponent = prng.Between(-360, 330);
            var digits = text.ToString();
            var token = $"{digits}e{exponent.ToString(CultureInfo.InvariantCulture)}";
            var roundedDouble = BinaryFloatText.TryRoundToBits(
                Ascii(digits),
                exponent,
                DOUBLE_PRECISION,
                DOUBLE_EXPONENT_BITS,
                out var doubleBits
            );
            var expectedDouble = double.Parse(
                token,
                NumberStyles.Float,
                CultureInfo.InvariantCulture
            );
            Expect.That(
                roundedDouble == double.IsFinite(expectedDouble),
                $"binary64 {token}: finiteness"
            );
            if (roundedDouble)
            {
                Expect.That(
                    (ulong)doubleBits == BitConverter.DoubleToUInt64Bits(expectedDouble),
                    $"binary64 {token}: {(ulong)doubleBits:x16} vs {BitConverter.DoubleToUInt64Bits(expectedDouble):x16}"
                );
            }

            var roundedSingle = BinaryFloatText.TryRoundToBits(
                Ascii(digits),
                exponent,
                SINGLE_PRECISION,
                SINGLE_EXPONENT_BITS,
                out var singleBits
            );
            var expectedSingle = float.Parse(
                token,
                NumberStyles.Float,
                CultureInfo.InvariantCulture
            );
            Expect.That(
                roundedSingle == float.IsFinite(expectedSingle),
                $"binary32 {token}: finiteness"
            );
            if (roundedSingle)
            {
                Expect.That(
                    (uint)singleBits == BitConverter.SingleToUInt32Bits(expectedSingle),
                    $"binary32 {token}: {(uint)singleBits:x8} vs {BitConverter.SingleToUInt32Bits(expectedSingle):x8}"
                );
            }

            var roundedHalf = BinaryFloatText.TryRoundToBits(
                Ascii(digits),
                exponent,
                HALF_PRECISION,
                HALF_EXPONENT_BITS,
                out var halfBits
            );
            var expectedHalf = Half.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
            Expect.That(
                roundedHalf == Half.IsFinite(expectedHalf),
                $"binary16 {token}: finiteness"
            );
            if (roundedHalf)
            {
                Expect.That(
                    (ushort)halfBits == BitConverter.HalfToUInt16Bits(expectedHalf),
                    $"binary16 {token}: {(ushort)halfBits:x4} vs {BitConverter.HalfToUInt16Bits(expectedHalf):x4}"
                );
            }
        }
    }

    [Test]
    public void Binary128ParsingRoundTripsAndRoundsTies()
    {
        var prng = new Prng(0x5eed0005);
        for (var i = 0; i < 2_000; i++)
        {
            // Exponents near zero keep the exact decimal expansion within a few hundred digits.
            var bits =
                (prng.NextUInt128() & ((UInt128.One << 112) - 1))
                | ((UInt128)(uint)(16383 + prng.Between(-400, 400)) << 112);

            // Any text with more digits than the shortest, rounded back, must give the same bits when it is the exact value.
            var exact = ExactDecimal(bits);
            var rounded = BinaryFloatText.TryRoundToBits(
                Ascii(exact.Digits),
                exact.Exponent,
                113,
                15,
                out var back
            );
            Expect.That(
                rounded && back == bits,
                $"binary128 {bits:x32}: the exact value {exact.Digits}e{exact.Exponent} does not read back as itself"
            );
        }

        // The midpoint between two neighbours rounds to the even one, and a hair above it to the odd one.
        var below = (UInt128)0x3fff << 112 | 6;
        var midpoint = ExactDecimal(below, midpointToNext: true);
        Expect.That(
            BinaryFloatText.TryRoundToBits(
                Ascii(midpoint.Digits),
                midpoint.Exponent,
                113,
                15,
                out var tie
            )
                && tie == below,
            "a tie rounds to the even significand"
        );
        var oddBelow = (UInt128)0x3fff << 112 | 7;
        midpoint = ExactDecimal(oddBelow, midpointToNext: true);
        Expect.That(
            BinaryFloatText.TryRoundToBits(
                Ascii(midpoint.Digits),
                midpoint.Exponent,
                113,
                15,
                out tie
            )
                && tie == oddBelow + 1,
            "a tie rounds up to the even significand"
        );
        Expect.That(
            BinaryFloatText.TryRoundToBits(
                Ascii(midpoint.Digits + "1"),
                midpoint.Exponent - 1,
                113,
                15,
                out tie
            )
                && tie == oddBelow + 1,
            "above a tie rounds up"
        );
        Expect.That(
            !BinaryFloatText.TryRoundToBits(Ascii("2"), 4932, 113, 15, out _),
            "2e4932 is above the largest finite value"
        );
        Expect.That(
            BinaryFloatText.TryRoundToBits(Ascii("1"), -5000, 113, 15, out var zero) && zero == 0,
            "1e-5000 rounds to zero"
        );
        Expect.That(
            BinaryFloatText.TryRoundToBits(Ascii("3"), -4966, 113, 15, out var tiny) && tiny == 0,
            "3e-4966 is below half the smallest subnormal and rounds to zero"
        );
        Expect.That(
            BinaryFloatText.TryRoundToBits(Ascii("4"), -4966, 113, 15, out tiny) && tiny == 1,
            "4e-4966 is above half the smallest subnormal and rounds to it"
        );
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static string Format<T>(T value)
        where T : IBinaryFloatingPointIeee754<T>, IUtf8SpanFormattable
    {
        Span<byte> buffer = stackalloc byte[JsonNumbers.MaxLength];
        var written = BinaryFloatText.Format(value, buffer);
        return Encoding.ASCII.GetString(buffer[..written]);
    }

    /// <summary>The text from the oracle that follows section 3.2 and 3.3 literally.</summary>
    private static string SpecText(UInt128 bits, int precision, int exponentBits)
    {
        Split(
            bits,
            precision,
            exponentBits,
            out var negative,
            out var significand,
            out var exponent,
            out var minExponent
        );
        if (significand == 0)
        {
            return negative ? "-0" : "0";
        }

        var (digits, point) = SpecOracles.ShortestDigits(
            significand,
            exponent,
            precision,
            minExponent
        );
        return Layout(negative, digits, point);
    }

    /// <summary>The text from the big-integer search of the implementation, at any precision.</summary>
    private static string SearchText(UInt128 bits, int precision, int exponentBits)
    {
        Split(
            bits,
            precision,
            exponentBits,
            out var negative,
            out var significand,
            out var exponent,
            out var minExponent
        );
        if (significand == 0)
        {
            return negative ? "-0" : "0";
        }

        Span<byte> digits = stackalloc byte[BinaryFloatText.MAX_DIGITS];
        var count = BinaryFloatText.ShortestDigits(
            significand,
            exponent,
            precision,
            minExponent,
            digits,
            out var point
        );
        return Layout(negative, Encoding.ASCII.GetString(digits[..count]), point);
    }

    private static string Layout(bool negative, string digits, int point)
    {
        Span<byte> buffer = stackalloc byte[JsonNumbers.MaxLength + 8];
        var written = BinaryFloatText.Layout(
            negative,
            Encoding.ASCII.GetBytes(digits),
            point,
            buffer
        );
        return Encoding.ASCII.GetString(buffer[..written]);
    }

    private static void Split(
        UInt128 bits,
        int precision,
        int exponentBits,
        out bool negative,
        out UInt128 significand,
        out int exponent,
        out int minExponent
    )
    {
        negative = bits >> (precision + exponentBits - 1) != 0;
        var bias = (1 << (exponentBits - 1)) - 1;
        var biased = (int)((bits >> (precision - 1)) & (((UInt128)1 << exponentBits) - 1));
        var fraction = bits & ((UInt128.One << (precision - 1)) - 1);
        minExponent = 1 - bias - (precision - 1);
        if (biased == 0)
        {
            significand = fraction;
            exponent = minExponent;
        }
        else
        {
            significand = fraction | (UInt128.One << (precision - 1));
            exponent = biased - bias - (precision - 1);
        }
    }

    /// <summary>The exact decimal expansion digits x 10^exponent of a finite binary128 (or of its midpoint to the next value).</summary>
    private static (string Digits, int Exponent) ExactDecimal(
        UInt128 bits,
        bool midpointToNext = false
    )
    {
        Split(bits, 113, 15, out _, out var significand, out var exponent, out _);
        var f = (BigInteger)significand;
        if (midpointToNext)
        {
            f = (2 * f) + 1;
            exponent -= 1;
        }

        if (exponent >= 0)
        {
            return ((f << exponent).ToString(CultureInfo.InvariantCulture), 0);
        }

        // f / 2^k = f x 5^k / 10^k
        var k = -exponent;
        return ((f * BigInteger.Pow(5, k)).ToString(CultureInfo.InvariantCulture), -k);
    }
}
