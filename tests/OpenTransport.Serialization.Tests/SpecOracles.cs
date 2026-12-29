// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The algorithms of <c>spec/number-text.md</c> written again from the text with exact rational arithmetic
/// (<see cref="BigInteger"/>), as an independent check of the span-based implementations.
/// </summary>
internal static class SpecOracles
{
    /// <summary>
    /// Section 3.2: the shortest digits of x = f x 2^e in the rounding interval, closest to x, ties to even;
    /// returns the digits without trailing zeros and the point position n (x is about 0.d1d2... x 10^n).
    /// </summary>
    internal static (string Digits, int Point) ShortestDigits(
        UInt128 significand,
        int exponent,
        int precision,
        int minExponent
    )
    {
        var f = (BigInteger)significand;
        var even = f.IsEven;
        var asymmetric = f == BigInteger.One << (precision - 1) && exponent > minExponent;

        // All values as (numerator, denominator) with a power-of-two denominator.
        var x = Scale(f, exponent);
        var xPlus = Scale(f + 1, exponent);
        var xMinus = asymmetric ? Scale((2 * f) - 1, exponent - 1) : Scale(f - 1, exponent);
        var low = Half(Add(xMinus, x));
        var high = Half(Add(x, xPlus));

        var decimalExponent = FloorLog10(x);
        for (var k = 1; ; k++)
        {
            var t = decimalExponent - k + 1;
            var floor = FloorDivide(x, t, out var exact);
            BigInteger[] candidates = exact ? [floor] : [floor, floor + 1];
            var chosen = Choose(candidates, x, t, low, high, even);
            if (chosen is not null)
            {
                var text = chosen.Value.ToString(CultureInfo.InvariantCulture);
                return (text.TrimEnd('0'), t + text.Length);
            }
        }
    }

    private static BigInteger? Choose(
        BigInteger[] candidates,
        (BigInteger Num, BigInteger Den) x,
        int t,
        (BigInteger, BigInteger) low,
        (BigInteger, BigInteger) high,
        bool even
    )
    {
        BigInteger? best = null;
        (BigInteger Num, BigInteger Den) bestDistance = (0, 1);
        foreach (var s in candidates)
        {
            var value = Scale10(s, t);
            var inside = even
                ? Compare(low, value) <= 0 && Compare(value, high) <= 0
                : Compare(low, value) < 0 && Compare(value, high) < 0;
            if (!inside)
            {
                continue;
            }

            var distance = AbsDifference(value, x);
            if (best is null)
            {
                best = s;
                bestDistance = distance;
                continue;
            }

            var comparison = Compare(distance, bestDistance);
            if (comparison < 0 || (comparison == 0 && s.IsEven))
            {
                best = s;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Section 4.1: the to-scientific-string text of a decimal datum.</summary>
    internal static string DecimalText(bool negative, BigInteger coefficient, int exponent)
    {
        var digits = coefficient.ToString(CultureInfo.InvariantCulture);
        var adjusted = exponent + (digits.Length - 1);
        var text = new StringBuilder();
        if (negative)
        {
            text.Append('-');
        }

        if (exponent <= 0 && adjusted >= -6)
        {
            if (exponent == 0)
            {
                text.Append(digits);
            }
            else
            {
                var before = digits.Length + exponent;
                if (before > 0)
                {
                    text.Append(digits.AsSpan(0, before)).Append('.').Append(digits.AsSpan(before));
                }
                else
                {
                    text.Append("0.").Append('0', -before).Append(digits);
                }
            }
        }
        else
        {
            text.Append(digits[0]);
            if (digits.Length > 1)
            {
                text.Append('.').Append(digits.AsSpan(1));
            }

            text.Append('E')
                .Append(adjusted >= 0 ? '+' : '-')
                .Append(Math.Abs(adjusted).ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    private static (BigInteger Num, BigInteger Den) Scale(BigInteger value, int exponent) =>
        exponent >= 0 ? (value << exponent, BigInteger.One) : (value, BigInteger.One << -exponent);

    private static (BigInteger Num, BigInteger Den) Scale10(BigInteger value, int exponent) =>
        exponent >= 0
            ? (value * BigInteger.Pow(10, exponent), BigInteger.One)
            : (value, BigInteger.Pow(10, -exponent));

    private static (BigInteger Num, BigInteger Den) Add(
        (BigInteger Num, BigInteger Den) a,
        (BigInteger Num, BigInteger Den) b
    ) => ((a.Num * b.Den) + (b.Num * a.Den), a.Den * b.Den);

    private static (BigInteger Num, BigInteger Den) Half((BigInteger Num, BigInteger Den) a) =>
        (a.Num, a.Den * 2);

    private static int Compare(
        (BigInteger Num, BigInteger Den) a,
        (BigInteger Num, BigInteger Den) b
    ) => (a.Num * b.Den).CompareTo(b.Num * a.Den);

    private static (BigInteger Num, BigInteger Den) AbsDifference(
        (BigInteger Num, BigInteger Den) a,
        (BigInteger Num, BigInteger Den) b
    )
    {
        var difference = ((a.Num * b.Den) - (b.Num * a.Den), a.Den * b.Den);
        return (BigInteger.Abs(difference.Item1), difference.Item2);
    }

    /// <summary>The E with 10^E &lt;= x &lt; 10^(E+1).</summary>
    private static int FloorLog10((BigInteger Num, BigInteger Den) x)
    {
        var estimate = (int)
            Math.Floor(
                ((double)(x.Num.GetBitLength() - x.Den.GetBitLength())) * 0.30102999566398114
            );
        while (Compare(x, Scale10(1, estimate + 1)) >= 0)
        {
            estimate++;
        }

        while (Compare(x, Scale10(1, estimate)) < 0)
        {
            estimate--;
        }

        return estimate;
    }

    /// <summary>floor(x / 10^t) and whether the division is exact.</summary>
    private static BigInteger FloorDivide((BigInteger Num, BigInteger Den) x, int t, out bool exact)
    {
        var numerator = x.Num * (t < 0 ? BigInteger.Pow(10, -t) : BigInteger.One);
        var denominator = x.Den * (t > 0 ? BigInteger.Pow(10, t) : BigInteger.One);
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        exact = remainder.IsZero;
        return quotient;
    }
}
