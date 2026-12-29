// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// The canonical JSON text of every numeric kind (<c>spec/number-text.md</c>): formatters that write the one
/// text of a value into a span, and strict parsers that take the exact bytes of one JSON value and either
/// return the value or name the reason it is refused. Nothing allocates, nothing is configurable, and a parser
/// accepts a text only when the formatter would write exactly that text for the value it denotes.
/// </summary>
public static class JsonNumbers
{
    /// <summary>The longest canonical text of any numeric kind, in bytes (binary128): a destination of this size takes every format method.</summary>
    public const int MaxLength = 44;

    /// <summary>The longest text of an int8, in bytes.</summary>
    internal const int INT8_MAX_LENGTH = 4;

    /// <summary>The longest text of an int16, in bytes.</summary>
    internal const int INT16_MAX_LENGTH = 6;

    /// <summary>The longest text of an int32, in bytes.</summary>
    internal const int INT32_MAX_LENGTH = 11;

    /// <summary>The longest text of an int64 or a duration, in bytes.</summary>
    internal const int INT64_MAX_LENGTH = 20;

    /// <summary>The longest text of an int128, in bytes.</summary>
    internal const int INT128_MAX_LENGTH = 40;

    /// <summary>The longest text of a uint8, in bytes.</summary>
    internal const int UINT8_MAX_LENGTH = 3;

    /// <summary>The longest text of a uint16, in bytes.</summary>
    internal const int UINT16_MAX_LENGTH = 5;

    /// <summary>The longest text of a uint32, in bytes.</summary>
    internal const int UINT32_MAX_LENGTH = 10;

    /// <summary>The longest text of a uint64, in bytes.</summary>
    internal const int UINT64_MAX_LENGTH = 20;

    /// <summary>The longest text of a uint128, in bytes.</summary>
    internal const int UINT128_MAX_LENGTH = 39;

    /// <summary>The longest text of a binary16, in bytes.</summary>
    internal const int BINARY16_MAX_LENGTH = 11;

    /// <summary>The longest text of a binary32, in bytes.</summary>
    internal const int BINARY32_MAX_LENGTH = 22;

    /// <summary>The longest text of a binary64, in bytes.</summary>
    internal const int BINARY64_MAX_LENGTH = 25;

    /// <summary>The longest text of a binary128, in bytes.</summary>
    internal const int BINARY128_MAX_LENGTH = 44;

    /// <summary>The longest text of a decimal32, in bytes.</summary>
    internal const int DECIMAL32_MAX_LENGTH = 15;

    /// <summary>The longest text of a decimal64, in bytes.</summary>
    internal const int DECIMAL64_MAX_LENGTH = 24;

    /// <summary>The longest text of a decimal128, in bytes.</summary>
    internal const int DECIMAL128_MAX_LENGTH = 42;

    private const int SCRATCH_LENGTH = 64;

    private static readonly UInt128 _maxDividedByTen = UInt128.MaxValue / 10;

    private static ReadOnlySpan<byte> DigitPairs =>
        "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869707172737475767778798081828384858687888990919293949596979899"u8;

    // ----- integers: format -----

    /// <summary>Writes the canonical text of an int8.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatInt8(sbyte value, Span<byte> destination) =>
        FormatInteger(value, destination, INT8_MAX_LENGTH);

    /// <summary>Writes the canonical text of an int16.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatInt16(short value, Span<byte> destination) =>
        FormatInteger(value, destination, INT16_MAX_LENGTH);

    /// <summary>Writes the canonical text of an int32.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatInt32(int value, Span<byte> destination) =>
        FormatInteger(value, destination, INT32_MAX_LENGTH);

    /// <summary>Writes the canonical text of an int64, which is also the text of a duration in microseconds.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatInt64(long value, Span<byte> destination) =>
        FormatInteger(value, destination, INT64_MAX_LENGTH);

    /// <summary>Writes the canonical text of an int128.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatInt128(Int128 value, Span<byte> destination) =>
        FormatInteger(value, destination, INT128_MAX_LENGTH);

    /// <summary>Writes the canonical text of a uint8.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatUInt8(byte value, Span<byte> destination) =>
        FormatInteger(value, destination, UINT8_MAX_LENGTH);

    /// <summary>Writes the canonical text of a uint16.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatUInt16(ushort value, Span<byte> destination) =>
        FormatInteger(value, destination, UINT16_MAX_LENGTH);

    /// <summary>Writes the canonical text of a uint32.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatUInt32(uint value, Span<byte> destination) =>
        FormatInteger(value, destination, UINT32_MAX_LENGTH);

    /// <summary>Writes the canonical text of a uint64.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatUInt64(ulong value, Span<byte> destination) =>
        FormatInteger(value, destination, UINT64_MAX_LENGTH);

    /// <summary>Writes the canonical text of a uint128.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <returns>The bytes written.</returns>
    public static int FormatUInt128(UInt128 value, Span<byte> destination) =>
        FormatInteger(value, destination, UINT128_MAX_LENGTH);

    // ----- integers: parse -----

    /// <summary>Reads an int8 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseInt8(ReadOnlySpan<byte> json, out sbyte value) =>
        ParseInteger(json, INT8_MAX_LENGTH, out value);

    /// <summary>Reads an int16 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseInt16(ReadOnlySpan<byte> json, out short value) =>
        ParseInteger(json, INT16_MAX_LENGTH, out value);

    /// <summary>Reads an int32 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseInt32(ReadOnlySpan<byte> json, out int value) =>
        ParseInteger(json, INT32_MAX_LENGTH, out value);

    /// <summary>Reads an int64, or a duration in microseconds, from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseInt64(ReadOnlySpan<byte> json, out long value) =>
        ParseInteger(json, INT64_MAX_LENGTH, out value);

    /// <summary>Reads an int128 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseInt128(ReadOnlySpan<byte> json, out Int128 value) =>
        ParseInteger(json, INT128_MAX_LENGTH, out value);

    /// <summary>Reads a uint8 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseUInt8(ReadOnlySpan<byte> json, out byte value) =>
        ParseInteger(json, UINT8_MAX_LENGTH, out value);

    /// <summary>Reads a uint16 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseUInt16(ReadOnlySpan<byte> json, out ushort value) =>
        ParseInteger(json, UINT16_MAX_LENGTH, out value);

    /// <summary>Reads a uint32 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseUInt32(ReadOnlySpan<byte> json, out uint value) =>
        ParseInteger(json, UINT32_MAX_LENGTH, out value);

    /// <summary>Reads a uint64 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseUInt64(ReadOnlySpan<byte> json, out ulong value) =>
        ParseInteger(json, UINT64_MAX_LENGTH, out value);

    /// <summary>Reads a uint128 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseUInt128(ReadOnlySpan<byte> json, out UInt128 value) =>
        ParseInteger(json, UINT128_MAX_LENGTH, out value);

    // ----- binary floats -----

    /// <summary>Writes the canonical text of a binary16 value.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/>.</returns>
    public static WireReason FormatBinary16(Half value, Span<byte> destination, out int written) =>
        FormatFloat(value, destination, BINARY16_MAX_LENGTH, out written);

    /// <summary>Writes the canonical text of a binary32 value.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/>.</returns>
    public static WireReason FormatBinary32(float value, Span<byte> destination, out int written) =>
        FormatFloat(value, destination, BINARY32_MAX_LENGTH, out written);

    /// <summary>Writes the canonical text of a binary64 value.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/>.</returns>
    public static WireReason FormatBinary64(
        double value,
        Span<byte> destination,
        out int written
    ) => FormatFloat(value, destination, BINARY64_MAX_LENGTH, out written);

    /// <summary>Writes the canonical text of a binary128 value.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/>.</returns>
    public static WireReason FormatBinary128(
        Binary128 value,
        Span<byte> destination,
        out int written
    )
    {
        written = 0;
        RequireLength(destination, BINARY128_MAX_LENGTH);
        if (!value.IsFinite)
        {
            return WireReason.NonFinite;
        }

        written = BinaryFloatText.Format128(value.Bits, destination);
        return WireReason.None;
    }

    /// <summary>Reads a binary16 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseBinary16(ReadOnlySpan<byte> json, out Half value) =>
        ParseFloat(json, BINARY16_MAX_LENGTH, out value);

    /// <summary>Reads a binary32 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseBinary32(ReadOnlySpan<byte> json, out float value) =>
        ParseFloat(json, BINARY32_MAX_LENGTH, out value);

    /// <summary>Reads a binary64 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseBinary64(ReadOnlySpan<byte> json, out double value) =>
        ParseFloat(json, BINARY64_MAX_LENGTH, out value);

    /// <summary>Reads a binary128 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseBinary128(ReadOnlySpan<byte> json, out Binary128 value)
    {
        value = default;
        var reason = JsonNumberToken.Scan(json, BINARY128_MAX_LENGTH, out var token);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (!IsFloatText(token))
        {
            return WireReason.NonCanonicalText;
        }

        Span<byte> digits = stackalloc byte[BINARY128_MAX_LENGTH];
        token.IntegerDigits.CopyTo(digits);
        token.FractionDigits.CopyTo(digits[token.IntegerDigits.Length..]);
        var count = token.IntegerDigits.Length + token.FractionDigits.Length;
        var exponent10 =
            (token.HasExponent ? token.ExponentValue() : 0) - token.FractionDigits.Length;
        if (
            !BinaryFloatText.TryRoundToBits(
                digits[..count],
                exponent10,
                Binary128.PRECISION,
                Binary128.EXPONENT_BITS,
                out var bits
            )
        )
        {
            return WireReason.Range;
        }

        if (token.Negative)
        {
            bits |= UInt128.One << 127;
        }

        Span<byte> canonical = stackalloc byte[SCRATCH_LENGTH];
        var length = BinaryFloatText.Format128(bits, canonical);
        if (!canonical[..length].SequenceEqual(json))
        {
            return WireReason.NonCanonicalText;
        }

        value = new Binary128(bits);
        return WireReason.None;
    }

    // ----- decimals -----

    /// <summary>Writes the canonical text of a decimal32, which keeps its exponent; a negative zero is written as zero.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> or <see cref="WireReason.Range"/>.</returns>
    public static WireReason FormatDecimal32(
        Decimal32 value,
        Span<byte> destination,
        out int written
    )
    {
        written = 0;
        RequireLength(destination, DECIMAL32_MAX_LENGTH);
        var reason = Bid.Decode32(
            Decimal32.EncodeBinary(value),
            out var negative,
            out var coefficient,
            out var exponent
        );
        return FormatDecimalDatum(
            reason,
            negative,
            coefficient,
            exponent,
            destination,
            out written
        );
    }

    /// <summary>Writes the canonical text of a decimal64, which keeps its exponent; a negative zero is written as zero.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> or <see cref="WireReason.Range"/>.</returns>
    public static WireReason FormatDecimal64(
        Decimal64 value,
        Span<byte> destination,
        out int written
    )
    {
        written = 0;
        RequireLength(destination, DECIMAL64_MAX_LENGTH);
        var reason = Bid.Decode64(
            Decimal64.EncodeBinary(value),
            out var negative,
            out var coefficient,
            out var exponent
        );
        return FormatDecimalDatum(
            reason,
            negative,
            coefficient,
            exponent,
            destination,
            out written
        );
    }

    /// <summary>Writes the canonical text of a decimal128, which keeps its exponent; a negative zero is written as zero.</summary>
    /// <param name="value">The value; NaN and the infinities are refused.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> or <see cref="WireReason.Range"/>.</returns>
    public static WireReason FormatDecimal128(
        Decimal128 value,
        Span<byte> destination,
        out int written
    )
    {
        written = 0;
        RequireLength(destination, DECIMAL128_MAX_LENGTH);
        var reason = Bid.Decode128(
            Decimal128.EncodeBinary(value),
            out var negative,
            out var coefficient,
            out var exponent
        );
        return FormatDecimalDatum(
            reason,
            negative,
            coefficient,
            exponent,
            destination,
            out written
        );
    }

    /// <summary>Reads a decimal32 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseDecimal32(ReadOnlySpan<byte> json, out Decimal32 value)
    {
        value = default;
        var reason = ParseDecimal(
            DecimalKind.Decimal32,
            json,
            out var negative,
            out var coefficient,
            out var exponent
        );
        if (reason == WireReason.None)
        {
            value = Decimal32.DecodeBinary(Bid.Compose32(negative, (uint)coefficient, exponent));
        }

        return reason;
    }

    /// <summary>Reads a decimal64 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseDecimal64(ReadOnlySpan<byte> json, out Decimal64 value)
    {
        value = default;
        var reason = ParseDecimal(
            DecimalKind.Decimal64,
            json,
            out var negative,
            out var coefficient,
            out var exponent
        );
        if (reason == WireReason.None)
        {
            value = Decimal64.DecodeBinary(Bid.Compose64(negative, (ulong)coefficient, exponent));
        }

        return reason;
    }

    /// <summary>Reads a decimal128 from the exact bytes of one JSON value.</summary>
    /// <param name="json">The JSON value.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public static WireReason ParseDecimal128(ReadOnlySpan<byte> json, out Decimal128 value)
    {
        value = default;
        var reason = ParseDecimal(
            DecimalKind.Decimal128,
            json,
            out var negative,
            out var coefficient,
            out var exponent
        );
        if (reason == WireReason.None)
        {
            value = Decimal128.DecodeBinary(Bid.Compose128(negative, coefficient, exponent));
        }

        return reason;
    }

    /// <summary>The to-scientific-string text of a decimal datum (<c>number-text.md</c> section 4.1).</summary>
    internal static int WriteDecimalText(
        bool negative,
        UInt128 coefficient,
        int exponent,
        Span<byte> destination
    )
    {
        Span<byte> buffer = stackalloc byte[40];
        var start = WriteDigits(coefficient, buffer);
        var digits = buffer[start..];
        var length = digits.Length;
        var adjusted = exponent + (length - 1);
        var written = 0;
        if (negative)
        {
            destination[written++] = (byte)'-';
        }

        if (exponent <= 0 && adjusted >= -6)
        {
            if (exponent == 0)
            {
                digits.CopyTo(destination[written..]);
                written += length;
            }
            else
            {
                var before = length + exponent;
                if (before > 0)
                {
                    digits[..before].CopyTo(destination[written..]);
                    written += before;
                    destination[written++] = (byte)'.';
                    digits[before..].CopyTo(destination[written..]);
                    written += length - before;
                }
                else
                {
                    destination[written++] = (byte)'0';
                    destination[written++] = (byte)'.';
                    destination.Slice(written, -before).Fill((byte)'0');
                    written += -before;
                    digits.CopyTo(destination[written..]);
                    written += length;
                }
            }
        }
        else
        {
            destination[written++] = digits[0];
            if (length > 1)
            {
                destination[written++] = (byte)'.';
                digits[1..].CopyTo(destination[written..]);
                written += length - 1;
            }

            destination[written++] = (byte)'E';
            destination[written++] = (byte)(adjusted >= 0 ? '+' : '-');
            var magnitude = Math.Abs(adjusted);
            var width =
                magnitude >= 1000 ? 4
                : magnitude >= 100 ? 3
                : magnitude >= 10 ? 2
                : 1;
            for (var i = width - 1; i >= 0; i--)
            {
                destination[written + i] = (byte)('0' + (magnitude % 10));
                magnitude /= 10;
            }

            written += width;
        }

        return written;
    }

    private static WireReason FormatDecimalDatum(
        WireReason reason,
        bool negative,
        UInt128 coefficient,
        int exponent,
        Span<byte> destination,
        out int written
    )
    {
        written = 0;
        switch (reason)
        {
            case WireReason.None:
            case WireReason.NegativeZero:
                written = WriteDecimalText(
                    negative && reason == WireReason.None,
                    coefficient,
                    exponent,
                    destination
                );
                return WireReason.None;
            case WireReason.NonFinite:
                return WireReason.NonFinite;
            default:
                return WireReason.Range;
        }
    }

    private static WireReason ParseDecimal(
        DecimalKind kind,
        ReadOnlySpan<byte> json,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        negative = false;
        coefficient = 0;
        exponent = 0;
        var reason = JsonNumberToken.Scan(json, kind.MaxTextLength, out var token);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (!IsDecimalText(token))
        {
            return WireReason.NonCanonicalText;
        }

        var fits = TryReadCoefficient(token, kind.Digits, out var accumulated);
        var q = (token.HasExponent ? token.ExponentValue() : 0) - token.FractionDigits.Length;
        if (!fits || q < kind.MinExponent || q > kind.MaxExponent)
        {
            return WireReason.Range;
        }

        if (token.Negative && accumulated == 0)
        {
            return WireReason.NegativeZero;
        }

        Span<byte> canonical = stackalloc byte[SCRATCH_LENGTH];
        var length = WriteDecimalText(token.Negative, accumulated, q, canonical);
        if (!canonical[..length].SequenceEqual(json))
        {
            return WireReason.NonCanonicalText;
        }

        negative = token.Negative;
        coefficient = accumulated;
        exponent = q;
        return WireReason.None;
    }

    /// <summary>
    /// The coefficient of a decimal token: the integer and fraction digits joined, without leading zeros. False when
    /// that has more than <paramref name="maxDigits"/> digits; trailing zeros count, as the datum keeps them.
    /// </summary>
    private static bool TryReadCoefficient(
        JsonNumberToken token,
        int maxDigits,
        out UInt128 coefficient
    )
    {
        const ulong TEN_TO_19 = 10_000_000_000_000_000_000UL;
        coefficient = 0;
        Span<byte> digits = stackalloc byte[SCRATCH_LENGTH];
        var count = 0;
        foreach (var digit in token.IntegerDigits)
        {
            if (count != 0 || digit != (byte)'0')
            {
                digits[count++] = digit;
            }
        }

        foreach (var digit in token.FractionDigits)
        {
            if (count != 0 || digit != (byte)'0')
            {
                digits[count++] = digit;
            }
        }

        if (count > maxDigits)
        {
            return false;
        }

        // The last 19 digits fit a ulong and the rest, at most 15 more, fit another.
        var split = Math.Max(0, count - 19);
        ulong high = 0;
        for (var i = 0; i < split; i++)
        {
            high = (high * 10) + (ulong)(digits[i] - '0');
        }

        ulong low = 0;
        for (var i = split; i < count; i++)
        {
            low = (low * 10) + (ulong)(digits[i] - '0');
        }

        coefficient = ((UInt128)high * TEN_TO_19) + low;
        return true;
    }

    /// <summary>
    /// <c>dec-text</c> of <c>number-text.md</c> section 4.2: plain, or one digit, an optional fraction, an
    /// upper-case <c>E</c>, a sign and exponent digits without a leading zero.
    /// </summary>
    private static bool IsDecimalText(in JsonNumberToken token) =>
        !token.HasExponent
        || (
            token.IntegerDigits.Length == 1
            && token.ExponentMarker == (byte)'E'
            && token.ExponentSign != 0
            && (token.ExponentDigits.Length == 1 || token.ExponentDigits[0] != (byte)'0')
        );

    /// <summary><c>float-text</c> of <c>number-text.md</c> section 3.3.</summary>
    private static bool IsFloatText(in JsonNumberToken token)
    {
        if (token.HasExponent)
        {
            return token.IntegerDigits.Length == 1
                && !token.IntegerIsZero
                && (!token.HasFraction || token.FractionDigits[^1] != (byte)'0')
                && token.ExponentMarker == (byte)'e'
                && token.ExponentSign != 0
                && (token.ExponentDigits.Length == 1 || token.ExponentDigits[0] != (byte)'0');
        }

        if (!token.HasFraction)
        {
            return token.IntegerIsZero || token.IntegerDigits.Length <= 21;
        }

        return (token.IntegerIsZero || token.IntegerDigits.Length <= 21)
            && token.FractionDigits[^1] != (byte)'0';
    }

    private static int FormatInteger<T>(T value, Span<byte> destination, int maxLength)
        where T : IUtf8SpanFormattable
    {
        RequireLength(destination, maxLength);
        _ = value.TryFormat(destination, out var written, default, CultureInfo.InvariantCulture);
        return written;
    }

    private static WireReason FormatFloat<T>(
        T value,
        Span<byte> destination,
        int maxLength,
        out int written
    )
        where T : IBinaryFloatingPointIeee754<T>, IUtf8SpanFormattable
    {
        written = 0;
        RequireLength(destination, maxLength);
        if (!T.IsFinite(value))
        {
            return WireReason.NonFinite;
        }

        written = BinaryFloatText.Format(value, destination);
        return WireReason.None;
    }

    private static WireReason ParseFloat<T>(ReadOnlySpan<byte> json, int maxLength, out T value)
        where T : IBinaryFloatingPointIeee754<T>, IUtf8SpanFormattable
    {
        value = T.Zero;
        var reason = JsonNumberToken.Scan(json, maxLength, out var token);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (!IsFloatText(token))
        {
            return WireReason.NonCanonicalText;
        }

        if (
            !T.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !T.IsFinite(parsed)
        )
        {
            return WireReason.Range;
        }

        Span<byte> canonical = stackalloc byte[SCRATCH_LENGTH];
        var length = BinaryFloatText.Format(parsed, canonical);
        if (!canonical[..length].SequenceEqual(json))
        {
            return WireReason.NonCanonicalText;
        }

        value = parsed;
        return WireReason.None;
    }

    private static WireReason ParseInteger<T>(ReadOnlySpan<byte> json, int maxLength, out T value)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        value = T.Zero;
        var reason = JsonNumberToken.Scan(json, maxLength, out var token);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (token.HasFraction || token.HasExponent || (token.Negative && token.IntegerIsZero))
        {
            return WireReason.NonCanonicalText;
        }

        UInt128 magnitude = 0;
        foreach (var digit in token.IntegerDigits)
        {
            var d = (uint)(digit - '0');
            if (magnitude > _maxDividedByTen || (magnitude == _maxDividedByTen && d > 5))
            {
                return WireReason.Range;
            }

            magnitude = (magnitude * 10) + d;
        }

        if (token.Negative)
        {
            // The magnitude of the minimum is 0 for an unsigned kind, so any negative value is out of range.
            var maxNegative = UInt128.Zero - UInt128.CreateTruncating(T.MinValue);
            if (magnitude > maxNegative)
            {
                return WireReason.Range;
            }

            value = T.CreateTruncating(UInt128.Zero - magnitude);
            return WireReason.None;
        }

        if (magnitude > UInt128.CreateTruncating(T.MaxValue))
        {
            return WireReason.Range;
        }

        value = T.CreateTruncating(magnitude);
        return WireReason.None;
    }

    /// <summary>Writes the decimal digits of the value right-aligned in the buffer; returns the index of the first digit.</summary>
    private static int WriteDigits(UInt128 value, Span<byte> buffer)
    {
        const ulong TEN_TO_19 = 10_000_000_000_000_000_000UL;
        var position = buffer.Length;
        if (value > ulong.MaxValue)
        {
            (var quotient, var remainder) = UInt128.DivRem(value, TEN_TO_19);
            var low = (ulong)remainder;
            for (var i = 0; i < 9; i++)
            {
                position = WritePair(buffer, position, (int)(low % 100));
                low /= 100;
            }

            buffer[--position] = (byte)('0' + (int)low);
            return WriteTrimmed(buffer, position, (ulong)quotient);
        }

        return WriteTrimmed(buffer, position, (ulong)value);
    }

    /// <summary>Writes the digits of the value without leading zeros, ending at the position.</summary>
    private static int WriteTrimmed(Span<byte> buffer, int position, ulong value)
    {
        while (value >= 100)
        {
            position = WritePair(buffer, position, (int)(value % 100));
            value /= 100;
        }

        if (value >= 10)
        {
            return WritePair(buffer, position, (int)value);
        }

        buffer[--position] = (byte)('0' + (int)value);
        return position;
    }

    private static int WritePair(Span<byte> buffer, int position, int pair)
    {
        buffer[--position] = DigitPairs[(pair * 2) + 1];
        buffer[--position] = DigitPairs[pair * 2];
        return position;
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
