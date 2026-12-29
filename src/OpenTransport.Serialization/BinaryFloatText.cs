// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// The canonical JSON text of a binary float (<c>spec/number-text.md</c> section 3): the shortest digits
/// that round-trip, in the ECMAScript layout. Binary16, binary32 and binary64 take their digits from the
/// runtime's shortest round-trip formatter; binary128, which the runtime lacks, takes them from an exact
/// big-integer search that works for any precision (the tests run it against the runtime at 11, 24 and 53 bits).
/// </summary>
internal static class BinaryFloatText
{
    /// <summary>The longest digit string any width needs (binary128: 36).</summary>
    internal const int MAX_DIGITS = 40;

    private const double LOG10_OF_2 = 0.30102999566398114;

    /// <summary>Digits and the position of the point: the value is 0.d1d2...dk times 10 to the power <c>pointPosition</c>.</summary>
    internal static int ShortestDigits(
        UInt128 significand,
        int exponent,
        int precision,
        int minExponent,
        Span<byte> digits,
        out int pointPosition
    )
    {
        Span<uint> rWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> sWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> plusWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> minusWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> scratchWords = stackalloc uint[BigNat.MAX_WORDS];
        var r = new BigNat(rWords);
        var s = new BigNat(sWords);
        var mPlus = new BigNat(plusWords);
        var mMinus = new BigNat(minusWords);
        var scratch = new BigNat(scratchWords);

        var even = (significand & 1) == 0;
        var asymmetric = significand == (UInt128.One << (precision - 1)) && exponent > minExponent;
        r.Set(significand);
        if (exponent >= 0)
        {
            if (asymmetric)
            {
                r.ShiftLeft(exponent + 2);
                s.Set(4);
                mPlus.Set(1);
                mPlus.ShiftLeft(exponent + 1);
                mMinus.Set(1);
                mMinus.ShiftLeft(exponent);
            }
            else
            {
                r.ShiftLeft(exponent + 1);
                s.Set(2);
                mPlus.Set(1);
                mPlus.ShiftLeft(exponent);
                mMinus.CopyFrom(mPlus);
            }
        }
        else if (asymmetric)
        {
            r.ShiftLeft(2);
            s.Set(1);
            s.ShiftLeft(2 - exponent);
            mPlus.Set(2);
            mMinus.Set(1);
        }
        else
        {
            r.ShiftLeft(1);
            s.Set(1);
            s.ShiftLeft(1 - exponent);
            mPlus.Set(1);
            mMinus.Set(1);
        }

        // The estimate never exceeds the true decimal exponent; the fix-up below corrects a low one.
        var significandBits = 128 - (int)UInt128.LeadingZeroCount(significand);
        var estimate = (int)Math.Ceiling(((exponent + significandBits - 1) * LOG10_OF_2) - 1e-10);
        if (estimate >= 0)
        {
            s.MulPow10(estimate);
        }
        else
        {
            r.MulPow10(-estimate);
            mPlus.MulPow10(-estimate);
            mMinus.MulPow10(-estimate);
        }

        var comparison = r.CompareSum(mPlus, s, ref scratch);
        if (even ? comparison >= 0 : comparison > 0)
        {
            pointPosition = estimate + 1;
        }
        else
        {
            pointPosition = estimate;
            r.MulSmall(10);
            mPlus.MulSmall(10);
            mMinus.MulSmall(10);
        }

        var count = 0;
        while (true)
        {
            var digit = 0;
            while (r.CompareTo(s) >= 0)
            {
                r.Subtract(s);
                digit++;
            }

            var low = r.CompareTo(mMinus);
            var lowStops = even ? low <= 0 : low < 0;
            comparison = r.CompareSum(mPlus, s, ref scratch);
            var highStops = even ? comparison >= 0 : comparison > 0;
            if (!lowStops && !highStops)
            {
                digits[count++] = (byte)('0' + digit);
                r.MulSmall(10);
                mPlus.MulSmall(10);
                mMinus.MulSmall(10);
                continue;
            }

            if (lowStops && highStops)
            {
                scratch.CopyFrom(r);
                scratch.Add(r);
                var half = scratch.CompareTo(s);
                if (half > 0 || (half == 0 && (digit & 1) == 1))
                {
                    digit++;
                }
            }
            else if (highStops)
            {
                digit++;
            }

            digits[count++] = (byte)('0' + digit);
            return count;
        }
    }

    /// <summary>
    /// Rounds the exact value <c>digits x 10^exponent10</c> to the nearest binary float of the width (ties to
    /// even). Returns false when the value rounds to an infinity.
    /// </summary>
    internal static bool TryRoundToBits(
        ReadOnlySpan<byte> digits,
        int exponent10,
        int precision,
        int exponentBits,
        out UInt128 bits
    )
    {
        bits = UInt128.Zero;
        while (!digits.IsEmpty && digits[0] == (byte)'0')
        {
            digits = digits[1..];
        }

        if (digits.IsEmpty)
        {
            return true;
        }

        if (digits.Length + exponent10 > 5000)
        {
            return false;
        }

        if (digits.Length + exponent10 < -5000)
        {
            return true;
        }

        Span<uint> numWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> denWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> workNumWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> workDenWords = stackalloc uint[BigNat.MAX_WORDS];
        Span<uint> stepWords = stackalloc uint[BigNat.MAX_WORDS];
        var num = new BigNat(numWords);
        var den = new BigNat(denWords);
        var workNum = new BigNat(workNumWords);
        var workDen = new BigNat(workDenWords);
        var step = new BigNat(stepWords);
        foreach (var digit in digits)
        {
            num.MulSmall(10);
            num.AddSmall((uint)(digit - '0'));
        }

        den.Set(1);
        if (exponent10 >= 0)
        {
            num.MulPow10(exponent10);
        }
        else
        {
            den.MulPow10(-exponent10);
        }

        var bias = (1 << (exponentBits - 1)) - 1;
        var maxBiased = (1 << exponentBits) - 2;
        var minUnit = 1 - bias - (precision - 1);
        var hidden = UInt128.One << (precision - 1);
        var unit = num.BitLength - den.BitLength - precision;
        var quotient = Divide(
            num,
            den,
            unit,
            precision,
            ref workNum,
            ref workDen,
            ref step,
            out var half
        );
        if (quotient >> precision != 0)
        {
            unit++;
            quotient = Divide(
                num,
                den,
                unit,
                precision,
                ref workNum,
                ref workDen,
                ref step,
                out half
            );
        }

        var biased = unit + precision - 1 + bias;
        var subnormal = biased < 1;
        if (subnormal)
        {
            unit = minUnit;
            quotient = Divide(
                num,
                den,
                unit,
                precision,
                ref workNum,
                ref workDen,
                ref step,
                out half
            );
        }

        if (half > 0 || (half == 0 && (quotient & 1) == 1))
        {
            quotient++;
        }

        if (subnormal)
        {
            bits = quotient;
            return true;
        }

        if (quotient >> precision != 0)
        {
            quotient = hidden;
            biased++;
        }

        if (biased > maxBiased)
        {
            return false;
        }

        bits = ((UInt128)(uint)biased << (precision - 1)) | (quotient - hidden);
        return true;
    }

    /// <summary>
    /// Floor of <c>num / (den x 2^unit)</c>, which must be below 2^(precision + 1); <paramref name="half"/> is
    /// the sign of <c>2 x remainder - divisor</c>.
    /// </summary>
    private static UInt128 Divide(
        in BigNat num,
        in BigNat den,
        int unit,
        int precision,
        ref BigNat workNum,
        ref BigNat workDen,
        ref BigNat step,
        out int half
    )
    {
        workNum.CopyFrom(num);
        workDen.CopyFrom(den);
        if (unit >= 0)
        {
            workDen.ShiftLeft(unit);
        }
        else
        {
            workNum.ShiftLeft(-unit);
        }

        step.CopyFrom(workDen);
        step.ShiftLeft(precision);
        UInt128 quotient = 0;
        for (var bit = precision; bit >= 0; bit--)
        {
            if (workNum.CompareTo(step) >= 0)
            {
                workNum.Subtract(step);
                quotient |= UInt128.One << bit;
            }

            step.ShiftRightOne();
        }

        step.CopyFrom(workNum);
        step.ShiftLeft(1);
        half = step.CompareTo(workDen);
        return quotient;
    }

    /// <summary>Lays out the digits in the ECMAScript <c>Number::toString</c> form; returns the bytes written.</summary>
    internal static int Layout(
        bool negative,
        ReadOnlySpan<byte> digits,
        int pointPosition,
        Span<byte> destination
    )
    {
        var written = 0;
        if (negative)
        {
            destination[written++] = (byte)'-';
        }

        var k = digits.Length;
        var n = pointPosition;
        if (k <= n && n <= 21)
        {
            digits.CopyTo(destination[written..]);
            written += k;
            destination.Slice(written, n - k).Fill((byte)'0');
            written += n - k;
        }
        else if (0 < n && n <= 21)
        {
            digits[..n].CopyTo(destination[written..]);
            written += n;
            destination[written++] = (byte)'.';
            digits[n..].CopyTo(destination[written..]);
            written += k - n;
        }
        else if (-6 < n && n <= 0)
        {
            destination[written++] = (byte)'0';
            destination[written++] = (byte)'.';
            destination.Slice(written, -n).Fill((byte)'0');
            written += -n;
            digits.CopyTo(destination[written..]);
            written += k;
        }
        else
        {
            destination[written++] = digits[0];
            if (k > 1)
            {
                destination[written++] = (byte)'.';
                digits[1..].CopyTo(destination[written..]);
                written += k - 1;
            }

            destination[written++] = (byte)'e';
            var exponent = n - 1;
            destination[written++] = (byte)(exponent < 0 ? '-' : '+');
            exponent = Math.Abs(exponent);
            var width =
                exponent >= 1000 ? 4
                : exponent >= 100 ? 3
                : exponent >= 10 ? 2
                : 1;
            for (var i = width - 1; i >= 0; i--)
            {
                destination[written + i] = (byte)('0' + (exponent % 10));
                exponent /= 10;
            }

            written += width;
        }

        return written;
    }

    /// <summary>The canonical text of a finite binary128 value.</summary>
    internal static int Format128(UInt128 bits, Span<byte> destination)
    {
        Binary128.Decompose(bits, out var negative, out var significand, out var exponent);
        if (significand == 0)
        {
            return Layout(negative, "0"u8, 1, destination);
        }

        Span<byte> digits = stackalloc byte[MAX_DIGITS];
        var count = ShortestDigits(
            significand,
            exponent,
            Binary128.PRECISION,
            Binary128.MIN_UNIT_EXPONENT,
            digits,
            out var pointPosition
        );
        return Layout(negative, digits[..count], pointPosition, destination);
    }

    /// <summary>The canonical text of a finite Half, float or double; zero and negative zero are <c>0</c> and <c>-0</c>.</summary>
    internal static int Format<T>(T value, Span<byte> destination)
        where T : IBinaryFloatingPointIeee754<T>, IUtf8SpanFormattable
    {
        var negative = T.IsNegative(value);
        if (value == T.Zero)
        {
            return Layout(negative, "0"u8, 1, destination);
        }

        Span<byte> formatted = stackalloc byte[40];
        Span<byte> digits = stackalloc byte[MAX_DIGITS];
        _ = T.Abs(value).TryFormat(formatted, out var length, "R", CultureInfo.InvariantCulture);
        formatted = formatted[..length];

        // The runtime writes d[.ddd][E(+|-)xx] or a plain decimal: collect the digits and the point.
        var count = 0;
        var pointBefore = -1;
        var exponent = 0;
        for (var i = 0; i < formatted.Length; i++)
        {
            var c = formatted[i];
            if (c == (byte)'.')
            {
                pointBefore = count;
            }
            else if (c == (byte)'E')
            {
                exponent = int.Parse(
                    formatted[(i + 1)..],
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture
                );
                break;
            }
            else
            {
                digits[count++] = c;
            }
        }

        var point = (pointBefore < 0 ? count : pointBefore) + exponent;
        var start = 0;
        while (digits[start] == (byte)'0')
        {
            start++;
            point--;
        }

        var end = count;
        while (digits[end - 1] == (byte)'0')
        {
            end--;
        }

        return Layout(negative, digits[start..end], point, destination);
    }
}
