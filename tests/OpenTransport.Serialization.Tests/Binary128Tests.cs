// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>Binary128 conversions are exact or they refuse (OT-WIRE-700).</summary>
internal sealed class Binary128Tests
{
    [Test]
    public void WideningIsExactForEveryNarrowFormat()
    {
        var prng = new Prng(0xb128);
        for (var i = 0; i < 50_000; i++)
        {
            var doubleBits = prng.NextUInt64();
            if (i < 100)
            {
                doubleBits = (ulong)(uint)i | ((i & 1) == 0 ? 0 : 0x8000000000000000UL);
            }

            var d = BitConverter.UInt64BitsToDouble(doubleBits);
            if (double.IsFinite(d))
            {
                Binary128 wide = d;
                Expect.That(
                    SameValue(wide.Bits, 113, 15, doubleBits, 53, 11),
                    $"double {doubleBits:x16} widened to {wide.Bits:x32}"
                );
                Expect.That(
                    wide.TryToDouble(out var back)
                        && BitConverter.DoubleToUInt64Bits(back) == doubleBits,
                    $"double {doubleBits:x16} does not narrow back"
                );
            }

            var singleBits = (uint)prng.NextUInt64();
            var f = BitConverter.UInt32BitsToSingle(singleBits);
            if (float.IsFinite(f))
            {
                Binary128 wide = f;
                Expect.That(
                    SameValue(wide.Bits, 113, 15, singleBits, 24, 8),
                    $"float {singleBits:x8} widened to {wide.Bits:x32}"
                );
                Expect.That(
                    wide.TryToSingle(out var back)
                        && BitConverter.SingleToUInt32Bits(back) == singleBits,
                    $"float {singleBits:x8} does not narrow back"
                );
            }

            var halfBits = (ushort)prng.NextUInt64();
            var h = BitConverter.UInt16BitsToHalf(halfBits);
            if (Half.IsFinite(h))
            {
                Binary128 wide = h;
                Expect.That(
                    SameValue(wide.Bits, 113, 15, halfBits, 11, 5),
                    $"half {halfBits:x4} widened to {wide.Bits:x32}"
                );
                Expect.That(
                    wide.TryToHalf(out var back) && BitConverter.HalfToUInt16Bits(back) == halfBits,
                    $"half {halfBits:x4} does not narrow back"
                );
            }
        }
    }

    [Test]
    public void NarrowingRefusesWhatItCannotHoldExactly()
    {
        // 0.1 in binary128 is not a double: it has more than 53 significant bits.
        Expect.That(
            !new Binary128(
                UInt128.Parse(
                    "3ffb999999999999999999999999999a",
                    System.Globalization.NumberStyles.AllowHexSpecifier,
                    null
                )
            ).TryToDouble(out _),
            "0.1 as binary128"
        );
        // 2^-1075 is below the smallest double subnormal and 2^1024 is above the largest double.
        Expect.That(!new Binary128((UInt128)(16383 - 1075) << 112).TryToDouble(out _), "2^-1075");
        Expect.That(!new Binary128((UInt128)(16383 + 1024) << 112).TryToDouble(out _), "2^1024");
        Expect.That(
            new Binary128((UInt128)(16383 - 1074) << 112).TryToDouble(out var smallest)
                && BitConverter.DoubleToUInt64Bits(smallest) == 1,
            "2^-1074 is the smallest double subnormal"
        );
        Expect.That(
            !new Binary128((UInt128)(16383 + 16) << 112).TryToHalf(out _),
            "2^16 is above the largest half"
        );
        Expect.That(
            !new Binary128((UInt128)(16383 + 128) << 112).TryToSingle(out _),
            "2^128 is above the largest float"
        );
        // NaN and infinities never convert, and a zero keeps its sign.
        Expect.That(!new Binary128((UInt128)0x7fff << 112).TryToDouble(out _), "infinity");
        Expect.That(
            new Binary128(UInt128.One << 127).TryToDouble(out var negativeZero)
                && BitConverter.DoubleToUInt64Bits(negativeZero) == 0x8000000000000000UL,
            "negative zero"
        );
        Expect.That(
            !new Binary128((UInt128)0x7fff << 112).IsFinite && new Binary128(1).IsFinite,
            "IsFinite"
        );
        Expect.That(
            ((Binary128)double.PositiveInfinity).IsFinite == false
                && ((Binary128)double.NaN).IsFinite == false,
            "widening keeps non-finite values non-finite"
        );
    }

    [Test]
    public void EqualityIsEqualityOfBits()
    {
        Binary128 zero = 0.0;
        Binary128 negativeZero = -0.0;
        Expect.That(
            zero != negativeZero
                && zero == new Binary128(UInt128.Zero)
                && zero.GetHashCode() == new Binary128(0).GetHashCode(),
            "zero and negative zero are different values"
        );
        Expect.That(
            zero.ToString() == "0"
                && negativeZero.ToString() == "-0"
                && ((Binary128)1.5).ToString() == "1.5",
            "the text is the canonical text"
        );
        Expect.That(zero.Equals((object)new Binary128(0)) && !zero.Equals("0"), "object equality");
    }

    [Test]
    public void DurationsConvertWithoutRounding()
    {
        Expect.That(
            WireDuration.TryFromTimeSpan(TimeSpan.FromSeconds(1), out var microseconds)
                == WireReason.None
                && microseconds == 1_000_000,
            "one second"
        );
        Expect.That(
            WireDuration.TryFromTimeSpan(new TimeSpan(10), out microseconds) == WireReason.None
                && microseconds == 1,
            "10 ticks are one microsecond"
        );
        Expect.That(
            WireDuration.TryFromTimeSpan(new TimeSpan(15), out _) == WireReason.SubMicrosecond,
            "15 ticks are 1.5 microseconds"
        );
        Expect.That(
            WireDuration.TryFromTimeSpan(new TimeSpan(-15), out _) == WireReason.SubMicrosecond,
            "-15 ticks"
        );
        Expect.That(
            WireDuration.TryFromNanoseconds(1500, out _) == WireReason.SubMicrosecond
                && WireDuration.TryFromNanoseconds(-999, out _) == WireReason.SubMicrosecond,
            "nanoseconds below a microsecond"
        );
        Expect.That(
            WireDuration.TryFromNanoseconds(-2000, out microseconds) == WireReason.None
                && microseconds == -2,
            "whole microseconds"
        );
        Expect.That(
            WireDuration.TryFromNanoseconds((Int128)long.MaxValue * 1000, out microseconds)
                == WireReason.None
                && microseconds == long.MaxValue,
            "the largest count"
        );
        Expect.That(
            WireDuration.TryFromNanoseconds(((Int128)long.MaxValue + 1) * 1000, out _)
                == WireReason.Range,
            "above int64 microseconds"
        );
        Expect.That(
            WireDuration.TryToTimeSpan(1_000_000, out var span) == WireReason.None
                && span == TimeSpan.FromSeconds(1),
            "back to a TimeSpan"
        );
        Expect.That(
            WireDuration.TryToTimeSpan(long.MaxValue, out _) == WireReason.Range,
            "int64 microseconds beyond TimeSpan"
        );
        Expect.That(
            WireDuration.TryToTimeSpan(long.MinValue, out _) == WireReason.Range,
            "int64 microseconds below TimeSpan"
        );
        Expect.That(
            WireDuration.TryToTimeSpan(TimeSpan.MaxValue.Ticks / 10, out span) == WireReason.None
                && span.Ticks == (TimeSpan.MaxValue.Ticks / 10 * 10),
            "the largest TimeSpan in whole microseconds"
        );
    }

    private static bool SameValue(
        UInt128 bitsA,
        int precisionA,
        int exponentBitsA,
        UInt128 bitsB,
        int precisionB,
        int exponentBitsB
    )
    {
        var (negativeA, valueA) = Value(bitsA, precisionA, exponentBitsA);
        var (negativeB, valueB) = Value(bitsB, precisionB, exponentBitsB);
        return negativeA == negativeB && valueA == valueB;
    }

    /// <summary>The exact value as a rational scaled by 2^20000, so that two widths compare by integer equality.</summary>
    private static (bool Negative, BigInteger Scaled) Value(
        UInt128 bits,
        int precision,
        int exponentBits
    )
    {
        var negative = bits >> (precision + exponentBits - 1) != 0;
        var bias = (1 << (exponentBits - 1)) - 1;
        var biased = (int)((bits >> (precision - 1)) & (((UInt128)1 << exponentBits) - 1));
        var fraction = bits & ((UInt128.One << (precision - 1)) - 1);
        var (significand, exponent) =
            biased == 0
                ? (fraction, 1 - bias - (precision - 1))
                : (fraction | (UInt128.One << (precision - 1)), biased - bias - (precision - 1));
        return (negative, (BigInteger)significand << (exponent + 20000));
    }
}
