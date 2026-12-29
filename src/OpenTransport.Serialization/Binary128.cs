// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// An IEEE 754 binary128 value (quadruple precision), held as its exact bits: the runtime has no such
/// type. The wire carries finite values only; the bit patterns of NaN and infinities can be held but never
/// cross the wire. Equality is equality of bits, so positive and negative zero differ.
/// </summary>
public readonly struct Binary128 : IEquatable<Binary128>
{
    internal const int PRECISION = 113;
    internal const int EXPONENT_BITS = 15;
    internal const int BIAS = 16383;

    /// <summary>The exponent of one unit in the last place of a subnormal value and of the smallest normal value.</summary>
    internal const int MIN_UNIT_EXPONENT = 1 - BIAS - (PRECISION - 1);

    private static readonly UInt128 _fractionMask = (UInt128.One << (PRECISION - 1)) - 1;
    private static readonly UInt128 _exponentMask = (UInt128.One << EXPONENT_BITS) - 1;

    /// <summary>Creates the value that has exactly these IEEE 754 binary128 bits.</summary>
    /// <param name="bits">The sign, the 15 exponent bits and the 112 fraction bits, most significant first.</param>
    public Binary128(UInt128 bits) => Bits = bits;

    /// <summary>The IEEE 754 bits: sign, 15 exponent bits, 112 fraction bits.</summary>
    public UInt128 Bits { get; }

    /// <summary>Whether the value is neither NaN nor an infinity.</summary>
    public bool IsFinite => ((Bits >> (PRECISION - 1)) & _exponentMask) != _exponentMask;

    /// <summary>Converts a Half exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static implicit operator Binary128(Half value) =>
        Widen(BitConverter.HalfToUInt16Bits(value), 11, 5);

    /// <summary>Converts a float exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static implicit operator Binary128(float value) =>
        Widen(BitConverter.SingleToUInt32Bits(value), 24, 8);

    /// <summary>Converts a double exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static implicit operator Binary128(double value) =>
        Widen(BitConverter.DoubleToUInt64Bits(value), 53, 11);

    /// <summary>Converts a Half exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static Binary128 FromHalf(Half value) => value;

    /// <summary>Converts a float exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static Binary128 FromSingle(float value) => value;

    /// <summary>Converts a double exactly.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The same value in binary128.</returns>
    public static Binary128 FromDouble(double value) => value;

    /// <summary>Converts to a Half only when the result is the same value; a NaN or an infinity never converts.</summary>
    /// <param name="value">The Half, when the conversion is exact.</param>
    /// <returns>True when the Half holds exactly this value.</returns>
    public bool TryToHalf(out Half value)
    {
        var exact = TryNarrow(11, 5, out var bits);
        value = BitConverter.UInt16BitsToHalf((ushort)bits);
        return exact;
    }

    /// <summary>Converts to a float only when the result is the same value.</summary>
    /// <param name="value">The float, when the conversion is exact.</param>
    /// <returns>True when the float holds exactly this value.</returns>
    public bool TryToSingle(out float value)
    {
        var exact = TryNarrow(24, 8, out var bits);
        value = BitConverter.UInt32BitsToSingle((uint)bits);
        return exact;
    }

    /// <summary>Converts to a double only when the result is the same value.</summary>
    /// <param name="value">The double, when the conversion is exact.</param>
    /// <returns>True when the double holds exactly this value.</returns>
    public bool TryToDouble(out double value)
    {
        var exact = TryNarrow(53, 11, out var bits);
        value = BitConverter.UInt64BitsToDouble(bits);
        return exact;
    }

    /// <inheritdoc />
    public bool Equals(Binary128 other) => Bits == other.Bits;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Binary128 other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Bits.GetHashCode();

    /// <summary>The canonical JSON text of a finite value; <c>NaN</c>, <c>Infinity</c> or <c>-Infinity</c> for the others.</summary>
    /// <returns>The text.</returns>
    public override string ToString()
    {
        var negative = Bits >> 127 != 0;
        if (!IsFinite)
        {
            return (Bits & _fractionMask) != 0 ? "NaN"
                : negative ? "-Infinity"
                : "Infinity";
        }

        Span<byte> text = stackalloc byte[JsonNumbers.BINARY128_MAX_LENGTH];
        var written = BinaryFloatText.Format128(Bits, text);
        return System.Text.Encoding.ASCII.GetString(text[..written]);
    }

    /// <summary>Whether the two values are the same bits.</summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(Binary128 left, Binary128 right) => left.Equals(right);

    /// <summary>Whether the two values differ in their bits.</summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <returns>True when different.</returns>
    public static bool operator !=(Binary128 left, Binary128 right) => !left.Equals(right);

    internal static void Decompose(
        UInt128 bits,
        out bool negative,
        out UInt128 significand,
        out int exponent
    )
    {
        negative = bits >> 127 != 0;
        var biased = (int)((bits >> (PRECISION - 1)) & _exponentMask);
        var fraction = bits & _fractionMask;
        if (biased == 0)
        {
            significand = fraction;
            exponent = MIN_UNIT_EXPONENT;
        }
        else
        {
            significand = fraction | (UInt128.One << (PRECISION - 1));
            exponent = biased - BIAS - (PRECISION - 1);
        }
    }

    private static Binary128 Widen(ulong bits, int precision, int exponentBits)
    {
        var negative = bits >> (precision + exponentBits - 1) != 0;
        var biased = (int)((bits >> (precision - 1)) & ((1UL << exponentBits) - 1));
        var fraction = bits & ((1UL << (precision - 1)) - 1);
        var sign = negative ? UInt128.One << 127 : UInt128.Zero;
        if (biased == (1 << exponentBits) - 1)
        {
            var payload = (UInt128)fraction << (PRECISION - precision);
            return new Binary128(sign | (_exponentMask << (PRECISION - 1)) | payload);
        }

        UInt128 significand;
        int exponent;
        if (biased == 0)
        {
            significand = fraction;
            exponent = 2 - (1 << (exponentBits - 1)) - (precision - 1);
        }
        else
        {
            significand = fraction | (1UL << (precision - 1));
            exponent = biased - ((1 << (exponentBits - 1)) - 1) - (precision - 1);
        }

        if (significand == 0)
        {
            return new Binary128(sign);
        }

        var shift = (PRECISION - 1) - (127 - (int)UInt128.LeadingZeroCount(significand));
        var unbiased = exponent - shift + (PRECISION - 1);
        var normalized = (significand << shift) & _fractionMask;
        return new Binary128(
            sign | ((UInt128)(uint)(unbiased + BIAS) << (PRECISION - 1)) | normalized
        );
    }

    /// <summary>The bits of the width that hold exactly this value, or false when none do.</summary>
    private bool TryNarrow(int precision, int exponentBits, out ulong narrow)
    {
        narrow = 0;
        var negative = Bits >> 127 != 0;
        var sign = negative ? 1UL << (precision + exponentBits - 1) : 0UL;
        if (!IsFinite)
        {
            return false;
        }

        Decompose(Bits, out _, out var significand, out var exponent);
        if (significand == 0)
        {
            narrow = sign;
            return true;
        }

        var trailing = (int)UInt128.TrailingZeroCount(significand);
        significand >>= trailing;
        exponent += trailing;
        var length = 128 - (int)UInt128.LeadingZeroCount(significand);
        var bias = (1 << (exponentBits - 1)) - 1;
        var minUnit = 2 - (1 << (exponentBits - 1)) - (precision - 1);
        var leading = exponent + length - 1;
        if (length > precision || exponent < minUnit || leading > bias)
        {
            return false;
        }

        if (leading >= 2 - (1 << (exponentBits - 1)))
        {
            var fraction =
                ((ulong)significand << (precision - length)) & ((1UL << (precision - 1)) - 1);
            narrow = sign | ((ulong)(leading + bias) << (precision - 1)) | fraction;
        }
        else
        {
            narrow = sign | ((ulong)significand << (exponent - minUnit));
        }

        return true;
    }
}
