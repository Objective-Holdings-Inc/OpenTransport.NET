// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// Exact decimal helpers: the datum (sign, coefficient, exponent) of a value, the conversions between the decimal
/// widths, to and from integers and <see cref="decimal"/>, and decimal128 arithmetic with exactly one rounding.
/// Nothing here rounds silently: an operation either returns the exact result, rounds once with the mode it was
/// given, or names why it refuses (<see cref="WireReason.Range"/> when the result needs more than 34 digits at every
/// exponent, is below the smallest exponent, or does not fit the target; <see cref="WireReason.NonFinite"/> when it
/// is above the largest value or divides by zero). The operations read and write the BCL decimal types, whose bit
/// patterns are the BID layout of the wire, and never go through a binary float. A result that is zero is positive
/// zero.
/// </summary>
public static class OtDecimal
{
    private static readonly BigInteger _limit128 = Bid.Limit128;

    // ----- datum access -----

    /// <summary>Creates a decimal32 from its datum; negative zero is a datum here and is folded by the writers.</summary>
    /// <param name="negative">The sign.</param>
    /// <param name="coefficient">The coefficient, below 10^7.</param>
    /// <param name="exponent">The exponent, from -101 to 90.</param>
    /// <param name="value">The value when the datum exists in the kind.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/>.</returns>
    public static WireReason TryCreateDecimal32(
        bool negative,
        UInt128 coefficient,
        int exponent,
        out Decimal32 value
    )
    {
        value = default;
        if (!DecimalKind.Decimal32.Contains(coefficient, exponent))
        {
            return WireReason.Range;
        }

        value = Decimal32.DecodeBinary(Bid.Compose32(negative, (uint)coefficient, exponent));
        return WireReason.None;
    }

    /// <summary>Creates a decimal64 from its datum; negative zero is a datum here and is folded by the writers.</summary>
    /// <param name="negative">The sign.</param>
    /// <param name="coefficient">The coefficient, below 10^16.</param>
    /// <param name="exponent">The exponent, from -398 to 369.</param>
    /// <param name="value">The value when the datum exists in the kind.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/>.</returns>
    public static WireReason TryCreateDecimal64(
        bool negative,
        UInt128 coefficient,
        int exponent,
        out Decimal64 value
    )
    {
        value = default;
        if (!DecimalKind.Decimal64.Contains(coefficient, exponent))
        {
            return WireReason.Range;
        }

        value = Decimal64.DecodeBinary(Bid.Compose64(negative, (ulong)coefficient, exponent));
        return WireReason.None;
    }

    /// <summary>Creates a decimal128 from its datum; negative zero is a datum here and is folded by the writers.</summary>
    /// <param name="negative">The sign.</param>
    /// <param name="coefficient">The coefficient, below 10^34.</param>
    /// <param name="exponent">The exponent, from -6176 to 6111.</param>
    /// <param name="value">The value when the datum exists in the kind.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/>.</returns>
    public static WireReason TryCreateDecimal128(
        bool negative,
        UInt128 coefficient,
        int exponent,
        out Decimal128 value
    )
    {
        value = default;
        if (!DecimalKind.Decimal128.Contains(coefficient, exponent))
        {
            return WireReason.Range;
        }

        value = Decimal128.DecodeBinary(Bid.Compose128(negative, coefficient, exponent));
        return WireReason.None;
    }

    /// <summary>Reads the datum of a decimal32.</summary>
    /// <param name="value">The value.</param>
    /// <param name="negative">The sign, set for a negative zero too.</param>
    /// <param name="coefficient">The coefficient.</param>
    /// <param name="exponent">The exponent.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.NonCanonical"/>.</returns>
    public static WireReason GetDatum(
        Decimal32 value,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    ) =>
        KeepNegativeZero(
            Bid.Decode32(Decimal32.EncodeBinary(value), out negative, out coefficient, out exponent)
        );

    /// <summary>Reads the datum of a decimal64.</summary>
    /// <param name="value">The value.</param>
    /// <param name="negative">The sign, set for a negative zero too.</param>
    /// <param name="coefficient">The coefficient.</param>
    /// <param name="exponent">The exponent.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.NonCanonical"/>.</returns>
    public static WireReason GetDatum(
        Decimal64 value,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    ) =>
        KeepNegativeZero(
            Bid.Decode64(Decimal64.EncodeBinary(value), out negative, out coefficient, out exponent)
        );

    /// <summary>Reads the datum of a decimal128.</summary>
    /// <param name="value">The value.</param>
    /// <param name="negative">The sign, set for a negative zero too.</param>
    /// <param name="coefficient">The coefficient.</param>
    /// <param name="exponent">The exponent.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.NonCanonical"/>.</returns>
    public static WireReason GetDatum(
        Decimal128 value,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    ) =>
        KeepNegativeZero(
            Bid.Decode128(
                Decimal128.EncodeBinary(value),
                out negative,
                out coefficient,
                out exponent
            )
        );

    // ----- conversions -----

    /// <summary>Converts a decimal128 to a decimal64, keeping the datum.</summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The decimal64 that holds exactly this datum.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the datum has more than 16 digits or an exponent outside -398..369.</returns>
    public static WireReason ToDecimal64(Decimal128 value, out Decimal64 result)
    {
        result = default;
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        return reason == WireReason.None
            ? TryCreateDecimal64(negative, coefficient, exponent, out result)
            : reason;
    }

    /// <summary>Converts a decimal128 to a decimal32, keeping the datum.</summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The decimal32 that holds exactly this datum.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the datum has more than 7 digits or an exponent outside -101..90.</returns>
    public static WireReason ToDecimal32(Decimal128 value, out Decimal32 result)
    {
        result = default;
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        return reason == WireReason.None
            ? TryCreateDecimal32(negative, coefficient, exponent, out result)
            : reason;
    }

    /// <summary>Converts a decimal64 to a decimal128, keeping the datum.</summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The decimal128 that holds this datum.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public static WireReason FromDecimal64(Decimal64 value, out Decimal128 result)
    {
        result = default;
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        return reason == WireReason.None
            ? TryCreateDecimal128(negative, coefficient, exponent, out result)
            : reason;
    }

    /// <summary>Converts a decimal32 to a decimal128, keeping the datum.</summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The decimal128 that holds this datum.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public static WireReason FromDecimal32(Decimal32 value, out Decimal128 result)
    {
        result = default;
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        return reason == WireReason.None
            ? TryCreateDecimal128(negative, coefficient, exponent, out result)
            : reason;
    }

    /// <summary>
    /// Converts a decimal128 to a <see cref="decimal"/>, keeping the datum: the trailing zeros of the
    /// coefficient become the scale of the <see cref="decimal"/>.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The <see cref="decimal"/> that holds exactly this datum.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the exponent is above 0 or below -28 or the coefficient needs more than 96 bits.</returns>
    public static WireReason ToSystemDecimal(Decimal128 value, out decimal result)
    {
        result = 0;
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (exponent is > 0 or < -28 || coefficient >> 96 != 0)
        {
            return WireReason.Range;
        }

        result = new decimal(
            (int)coefficient,
            (int)(coefficient >> 32),
            (int)(coefficient >> 64),
            negative,
            (byte)-exponent
        );
        return WireReason.None;
    }

    /// <summary>Converts a <see cref="decimal"/> to a decimal128, keeping its coefficient and scale; this is always exact.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The decimal128 with the same datum.</returns>
    public static Decimal128 FromSystemDecimal(decimal value)
    {
        Span<int> parts = stackalloc int[4];
        _ = decimal.GetBits(value, parts);
        var coefficient =
            ((UInt128)(uint)parts[2] << 64) | ((UInt128)(uint)parts[1] << 32) | (uint)parts[0];
        var scale = (parts[3] >> 16) & 0xff;
        return Decimal128.DecodeBinary(Bid.Compose128(parts[3] < 0, coefficient, -scale));
    }

    /// <summary>Converts an integer to a decimal128 with exponent 0.</summary>
    /// <param name="value">The integer.</param>
    /// <param name="result">The decimal128 with this value and exponent 0.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when it has more than 34 digits.</returns>
    public static WireReason FromInt128(Int128 value, out Decimal128 result)
    {
        var negative = value < 0;
        var magnitude = negative ? UInt128.Zero - (UInt128)value : (UInt128)value;
        return TryCreateDecimal128(negative, magnitude, 0, out result);
    }

    /// <summary>Converts an unsigned integer to a decimal128 with exponent 0.</summary>
    /// <param name="value">The integer.</param>
    /// <param name="result">The decimal128 with this value and exponent 0.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when it has more than 34 digits.</returns>
    public static WireReason FromUInt128(UInt128 value, out Decimal128 result) =>
        TryCreateDecimal128(false, value, 0, out result);

    // ----- arithmetic -----

    /// <summary>Adds two values exactly; the result has the smaller of the two exponents (the IEEE preferred exponent).</summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <param name="result">The exact sum.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.Range"/> when the exact sum needs more than 34 digits, or <see cref="WireReason.NonFinite"/> when it is above the largest value.</returns>
    public static WireReason AddExact(Decimal128 left, Decimal128 right, out Decimal128 result)
    {
        result = default;
        var reason = Load(left, out var a);
        if (reason == WireReason.None)
        {
            reason = Load(right, out var b);
            if (reason == WireReason.None)
            {
                var exponent = Math.Min(a.Exponent, b.Exponent);
                return Store(
                    (a.Signed * Pow10(a.Exponent - exponent))
                        + (b.Signed * Pow10(b.Exponent - exponent)),
                    exponent,
                    out result
                );
            }
        }

        return reason;
    }

    /// <summary>Subtracts two values exactly; the result has the smaller of the two exponents.</summary>
    /// <param name="left">The minuend.</param>
    /// <param name="right">The subtrahend.</param>
    /// <param name="result">The exact difference.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.Range"/> when the exact difference needs more than 34 digits, or <see cref="WireReason.NonFinite"/> when it is above the largest value.</returns>
    public static WireReason SubtractExact(Decimal128 left, Decimal128 right, out Decimal128 result)
    {
        result = default;
        var reason = Load(left, out var a);
        if (reason == WireReason.None)
        {
            reason = Load(right, out var b);
            if (reason == WireReason.None)
            {
                var exponent = Math.Min(a.Exponent, b.Exponent);
                return Store(
                    (a.Signed * Pow10(a.Exponent - exponent))
                        - (b.Signed * Pow10(b.Exponent - exponent)),
                    exponent,
                    out result
                );
            }
        }

        return reason;
    }

    /// <summary>Multiplies two values exactly; the result has the sum of the two exponents.</summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <param name="result">The exact product.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.Range"/> when the exact product needs more than 34 digits or an exponent below -6176, or <see cref="WireReason.NonFinite"/> when it is above the largest value.</returns>
    public static WireReason MultiplyExact(Decimal128 left, Decimal128 right, out Decimal128 result)
    {
        result = default;
        var reason = Load(left, out var a);
        if (reason == WireReason.None)
        {
            reason = Load(right, out var b);
            if (reason == WireReason.None)
            {
                return Store(a.Signed * b.Signed, a.Exponent + b.Exponent, out result);
            }
        }

        return reason;
    }

    /// <summary>Divides and rounds the exact quotient once, to the exponent of <paramref name="quantum"/>.</summary>
    /// <param name="dividend">The dividend.</param>
    /// <param name="divisor">The divisor.</param>
    /// <param name="quantum">A value whose exponent is the exponent of the result.</param>
    /// <param name="mode">How the one rounding goes: the two midpoint modes and the three directed modes of <see cref="MidpointRounding"/>.</param>
    /// <param name="result">The rounded quotient.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.NonFinite"/> when the divisor is zero, or <see cref="WireReason.Range"/> when the rounded coefficient needs more than 34 digits.</returns>
    public static WireReason Divide(
        Decimal128 dividend,
        Decimal128 divisor,
        Decimal128 quantum,
        MidpointRounding mode,
        out Decimal128 result
    )
    {
        result = default;
        var reason = Load(dividend, out var a);
        if (reason == WireReason.None)
        {
            reason = Load(divisor, out var b);
            if (reason == WireReason.None)
            {
                reason = Load(quantum, out var q);
                if (reason == WireReason.None)
                {
                    if (b.Coefficient == 0)
                    {
                        return WireReason.NonFinite;
                    }

                    // a / b in units of 10^q.Exponent is (Sa x 10^shift) / Sb when the shift is not negative.
                    var shift = a.Exponent - b.Exponent - q.Exponent;
                    var numerator = a.Signed * (shift >= 0 ? Pow10(shift) : BigInteger.One);
                    var denominator = b.Signed * (shift < 0 ? Pow10(-shift) : BigInteger.One);
                    return Finish(
                        RoundQuotient(numerator, denominator, mode),
                        q.Exponent,
                        out result
                    );
                }
            }
        }

        return reason;
    }

    /// <summary>Gives the value the exponent of <paramref name="quantum"/>: it rounds once when that drops digits and extends with zeros when it adds them.</summary>
    /// <param name="value">The value.</param>
    /// <param name="quantum">A value whose exponent is the exponent of the result.</param>
    /// <param name="mode">How the rounding goes when digits are dropped.</param>
    /// <param name="result">The value at the quantum's exponent.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the coefficient at that exponent needs more than 34 digits.</returns>
    public static WireReason Quantize(
        Decimal128 value,
        Decimal128 quantum,
        MidpointRounding mode,
        out Decimal128 result
    )
    {
        result = default;
        var reason = Load(value, out var x);
        if (reason == WireReason.None)
        {
            reason = Load(quantum, out var q);
            if (reason == WireReason.None)
            {
                return QuantizeDatum(x, q.Exponent, mode, out result);
            }
        }

        return reason;
    }

    /// <summary>Keeps at most <paramref name="digits"/> fraction digits, rounding once; a value with fewer is returned as it is and never extended.</summary>
    /// <param name="value">The value.</param>
    /// <param name="digits">The most fraction digits to keep.</param>
    /// <param name="mode">How the rounding goes.</param>
    /// <param name="result">The rounded value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Range"/> when the rounded coefficient needs more than 34 digits or the exponent is outside the kind.</returns>
    public static WireReason Round(
        Decimal128 value,
        int digits,
        MidpointRounding mode,
        out Decimal128 result
    )
    {
        result = default;
        var reason = Load(value, out var x);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (x.Exponent >= -digits)
        {
            result = value;
            return WireReason.None;
        }

        return QuantizeDatum(x, -digits, mode, out result);
    }

    /// <summary>Compares two values by value, not by datum: <c>1.50</c> and <c>1.5</c> are equal.</summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <param name="comparison">-1, 0 or 1.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public static WireReason Compare(Decimal128 left, Decimal128 right, out int comparison)
    {
        comparison = 0;
        var reason = Load(left, out var a);
        if (reason == WireReason.None)
        {
            reason = Load(right, out var b);
            if (reason == WireReason.None)
            {
                var exponent = Math.Min(a.Exponent, b.Exponent);
                comparison = (a.Signed * Pow10(a.Exponent - exponent)).CompareTo(
                    b.Signed * Pow10(b.Exponent - exponent)
                );
                comparison = Math.Sign(comparison);
            }
        }

        return reason;
    }

    private static WireReason KeepNegativeZero(WireReason reason) =>
        reason == WireReason.NegativeZero ? WireReason.None : reason;

    private static WireReason Load(Decimal128 value, out Datum datum)
    {
        var reason = GetDatum(value, out var negative, out var coefficient, out var exponent);
        datum = new Datum(negative, coefficient, exponent);
        return reason;
    }

    private static WireReason QuantizeDatum(
        Datum x,
        int exponent,
        MidpointRounding mode,
        out Decimal128 result
    )
    {
        var shift = x.Exponent - exponent;
        var rounded =
            shift >= 0 ? x.Signed * Pow10(shift) : RoundQuotient(x.Signed, Pow10(-shift), mode);
        return Finish(rounded, exponent, out result);
    }

    /// <summary>A rounded coefficient at a fixed exponent: it must fit 34 digits, and zero is positive.</summary>
    private static WireReason Finish(BigInteger signed, int exponent, out Decimal128 result)
    {
        result = default;
        var magnitude = BigInteger.Abs(signed);
        if (
            magnitude >= _limit128
            || exponent < Bid.DECIMAL128_MIN_EXPONENT
            || exponent > Bid.DECIMAL128_MAX_EXPONENT
        )
        {
            return WireReason.Range;
        }

        return TryCreateDecimal128(signed.Sign < 0, (UInt128)magnitude, exponent, out result);
    }

    /// <summary>
    /// The value <c>signed x 10^exponent</c> as a datum, with the preferred exponent when it fits and otherwise the
    /// nearest exponent at which the exact value fits (IEEE clamping): digits are dropped only when they are zeros,
    /// and zeros are added only to bring a too large exponent into range. A value that cannot be held exactly is refused.
    /// </summary>
    private static WireReason Store(BigInteger signed, int exponent, out Decimal128 result)
    {
        result = default;
        var negative = signed.Sign < 0;
        var coefficient = BigInteger.Abs(signed);
        if (coefficient.IsZero)
        {
            return TryCreateDecimal128(
                false,
                UInt128.Zero,
                Math.Clamp(exponent, Bid.DECIMAL128_MIN_EXPONENT, Bid.DECIMAL128_MAX_EXPONENT),
                out result
            );
        }

        var digits = DigitCount(coefficient);
        if (exponent + digits - 1 > Bid.DECIMAL128_MAX_EXPONENT + Bid.DECIMAL128_DIGITS - 1)
        {
            return WireReason.NonFinite;
        }

        if (digits > Bid.DECIMAL128_DIGITS)
        {
            var drop = digits - Bid.DECIMAL128_DIGITS;
            if (!DropZeros(ref coefficient, drop))
            {
                return WireReason.Range;
            }

            exponent += drop;
        }

        if (exponent < Bid.DECIMAL128_MIN_EXPONENT)
        {
            var drop = Bid.DECIMAL128_MIN_EXPONENT - exponent;
            if (!DropZeros(ref coefficient, drop))
            {
                return WireReason.Range;
            }

            exponent = Bid.DECIMAL128_MIN_EXPONENT;
        }

        if (exponent > Bid.DECIMAL128_MAX_EXPONENT)
        {
            coefficient *= Pow10(exponent - Bid.DECIMAL128_MAX_EXPONENT);
            exponent = Bid.DECIMAL128_MAX_EXPONENT;
            if (coefficient >= _limit128)
            {
                return WireReason.NonFinite;
            }
        }

        return TryCreateDecimal128(negative, (UInt128)coefficient, exponent, out result);
    }

    /// <summary>Divides the coefficient by 10^count when that is exact.</summary>
    private static bool DropZeros(ref BigInteger coefficient, int count)
    {
        var divisor = Pow10(count);
        var quotient = BigInteger.DivRem(coefficient, divisor, out var remainder);
        if (!remainder.IsZero)
        {
            return false;
        }

        coefficient = quotient;
        return true;
    }

    /// <summary>The integer nearest to <c>numerator / denominator</c> by the mode; the denominator is not zero.</summary>
    private static BigInteger RoundQuotient(
        BigInteger numerator,
        BigInteger denominator,
        MidpointRounding mode
    )
    {
        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (remainder.IsZero)
        {
            return quotient;
        }

        var negative = numerator.Sign < 0;
        var step = negative ? BigInteger.MinusOne : BigInteger.One;
        var half = (BigInteger.Abs(remainder) * 2).CompareTo(denominator);
        return mode switch
        {
            MidpointRounding.ToZero => quotient,
            MidpointRounding.ToPositiveInfinity => negative ? quotient : quotient + 1,
            MidpointRounding.ToNegativeInfinity => negative ? quotient - 1 : quotient,
            MidpointRounding.AwayFromZero => half >= 0 ? quotient + step : quotient,
            MidpointRounding.ToEven => half > 0 || (half == 0 && !quotient.IsEven)
                ? quotient + step
                : quotient,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    private static BigInteger Pow10(int power) => BigInteger.Pow(10, power);

    private static int DigitCount(BigInteger value)
    {
        // The bit length gives the digit count to within one; the two comparisons settle it.
        var estimate = (int)(((long)value.GetBitLength() - 1) * 30103 / 100000) + 1;
        while (value >= Pow10(estimate))
        {
            estimate++;
        }

        while (estimate > 1 && value < Pow10(estimate - 1))
        {
            estimate--;
        }

        return estimate;
    }

    private readonly record struct Datum(bool Negative, UInt128 Coefficient, int Exponent)
    {
        internal BigInteger Signed => Negative ? -(BigInteger)Coefficient : (BigInteger)Coefficient;
    }
}
