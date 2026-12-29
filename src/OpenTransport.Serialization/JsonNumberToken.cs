// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// One JSON number token, scanned from the exact bytes of a JSON value against the RFC 8259 grammar
/// <c>-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?</c>. The scan decides nothing about the value: it
/// classifies the bytes (wrong type, syntax, too long) and exposes the parts for the per-kind readers.
/// </summary>
internal readonly ref struct JsonNumberToken
{
    private JsonNumberToken(
        ReadOnlySpan<byte> text,
        bool negative,
        ReadOnlySpan<byte> integerDigits,
        ReadOnlySpan<byte> fractionDigits,
        bool hasExponent,
        byte exponentMarker,
        byte exponentSign,
        ReadOnlySpan<byte> exponentDigits
    )
    {
        Text = text;
        Negative = negative;
        IntegerDigits = integerDigits;
        FractionDigits = fractionDigits;
        HasExponent = hasExponent;
        ExponentMarker = exponentMarker;
        ExponentSign = exponentSign;
        ExponentDigits = exponentDigits;
    }

    /// <summary>The token's bytes, which are the whole JSON value.</summary>
    internal ReadOnlySpan<byte> Text { get; }

    internal bool Negative { get; }

    /// <summary>The digits before the point: <c>0</c>, or a non-zero digit and more.</summary>
    internal ReadOnlySpan<byte> IntegerDigits { get; }

    /// <summary>The digits after the point; empty when the token has no fraction (the grammar allows no empty fraction).</summary>
    internal ReadOnlySpan<byte> FractionDigits { get; }

    internal bool HasFraction => !FractionDigits.IsEmpty;

    internal bool HasExponent { get; }

    /// <summary>The byte <c>e</c> or <c>E</c> that starts the exponent; zero without an exponent.</summary>
    internal byte ExponentMarker { get; }

    /// <summary>The byte <c>+</c> or <c>-</c> after the marker, or zero when the exponent has no sign.</summary>
    internal byte ExponentSign { get; }

    internal ReadOnlySpan<byte> ExponentDigits { get; }

    /// <summary>The integer part is exactly <c>0</c>, which with a fraction or exponent is still the number zero.</summary>
    internal bool IntegerIsZero => IntegerDigits.Length == 1 && IntegerDigits[0] == (byte)'0';

    /// <summary>Whether every digit of the integer and fraction parts is zero (the value is zero).</summary>
    internal bool IsZero
    {
        get
        {
            foreach (var digit in IntegerDigits)
            {
                if (digit != (byte)'0')
                {
                    return false;
                }
            }

            foreach (var digit in FractionDigits)
            {
                if (digit != (byte)'0')
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Classifies the bytes of one JSON value as a number token. The refusals are, in order: nothing to read
    /// (<see cref="WireReason.UnderRead"/>); a string, array or object (<see cref="WireReason.WrongType"/>);
    /// <c>true</c> and <c>false</c> (wrong type); <c>null</c> (<see cref="WireReason.NullNotAllowed"/>); any other
    /// bytes that do not form one RFC 8259 number, whitespace included (<see cref="WireReason.Syntax"/>); and a
    /// token longer than <paramref name="maxLength"/> (<see cref="WireReason.TooLong"/>).
    /// </summary>
    internal static WireReason Scan(
        ReadOnlySpan<byte> json,
        int maxLength,
        out JsonNumberToken token
    )
    {
        token = default;
        if (json.IsEmpty)
        {
            return WireReason.UnderRead;
        }

        var first = json[0];
        if (first is (byte)'"' or (byte)'[' or (byte)'{')
        {
            return WireReason.WrongType;
        }

        if (first == (byte)'t')
        {
            return json.SequenceEqual("true"u8) ? WireReason.WrongType : WireReason.Syntax;
        }

        if (first == (byte)'f')
        {
            return json.SequenceEqual("false"u8) ? WireReason.WrongType : WireReason.Syntax;
        }

        if (first == (byte)'n')
        {
            return json.SequenceEqual("null"u8) ? WireReason.NullNotAllowed : WireReason.Syntax;
        }

        var i = 0;
        var negative = false;
        if (json[i] == (byte)'-')
        {
            negative = true;
            i++;
        }

        var integerStart = i;
        if (i < json.Length && json[i] == (byte)'0')
        {
            i++;
        }
        else if (i < json.Length && json[i] is >= (byte)'1' and <= (byte)'9')
        {
            while (i < json.Length && json[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }
        }
        else
        {
            return WireReason.Syntax;
        }

        var integerDigits = json[integerStart..i];
        var fractionDigits = ReadOnlySpan<byte>.Empty;
        if (i < json.Length && json[i] == (byte)'.')
        {
            i++;
            var fractionStart = i;
            while (i < json.Length && json[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }

            if (i == fractionStart)
            {
                return WireReason.Syntax;
            }

            fractionDigits = json[fractionStart..i];
        }

        byte exponentMarker = 0;
        byte exponentSign = 0;
        var exponentDigits = ReadOnlySpan<byte>.Empty;
        if (i < json.Length && json[i] is (byte)'e' or (byte)'E')
        {
            exponentMarker = json[i++];
            if (i < json.Length && json[i] is (byte)'+' or (byte)'-')
            {
                exponentSign = json[i++];
            }

            var exponentStart = i;
            while (i < json.Length && json[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }

            if (i == exponentStart)
            {
                return WireReason.Syntax;
            }

            exponentDigits = json[exponentStart..i];
        }

        if (i != json.Length)
        {
            return WireReason.Syntax;
        }

        if (json.Length > maxLength)
        {
            return WireReason.TooLong;
        }

        token = new JsonNumberToken(
            json,
            negative,
            integerDigits,
            fractionDigits,
            exponentMarker != 0,
            exponentMarker,
            exponentSign,
            exponentDigits
        );
        return WireReason.None;
    }

    /// <summary>The exponent digits as a number, saturating far beyond any kind's range.</summary>
    internal int ExponentValue()
    {
        const int SATURATION = 1_000_000;
        var value = 0;
        foreach (var digit in ExponentDigits)
        {
            value = Math.Min((value * 10) + (digit - '0'), SATURATION);
        }

        return ExponentSign == (byte)'-' ? -value : value;
    }
}
