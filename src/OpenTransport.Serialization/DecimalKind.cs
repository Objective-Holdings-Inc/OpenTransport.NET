// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>The facts of one IEEE decimal kind that the codecs share: precision, exponent range and text bound.</summary>
internal readonly struct DecimalKind
{
    internal static readonly DecimalKind Decimal32 = new(
        Bid.DECIMAL32_DIGITS,
        Bid.DECIMAL32_MIN_EXPONENT,
        Bid.DECIMAL32_MAX_EXPONENT,
        10_000_000UL,
        JsonNumbers.DECIMAL32_MAX_LENGTH
    );

    internal static readonly DecimalKind Decimal64 = new(
        Bid.DECIMAL64_DIGITS,
        Bid.DECIMAL64_MIN_EXPONENT,
        Bid.DECIMAL64_MAX_EXPONENT,
        10_000_000_000_000_000UL,
        JsonNumbers.DECIMAL64_MAX_LENGTH
    );

    internal static readonly DecimalKind Decimal128 = new(
        Bid.DECIMAL128_DIGITS,
        Bid.DECIMAL128_MIN_EXPONENT,
        Bid.DECIMAL128_MAX_EXPONENT,
        Bid.Limit128,
        JsonNumbers.DECIMAL128_MAX_LENGTH
    );

    private DecimalKind(
        int digits,
        int minExponent,
        int maxExponent,
        UInt128 limit,
        int maxTextLength
    )
    {
        Digits = digits;
        MinExponent = minExponent;
        MaxExponent = maxExponent;
        Limit = limit;
        MaxTextLength = maxTextLength;
    }

    /// <summary>The coefficient digits p.</summary>
    internal int Digits { get; }

    /// <summary>The smallest exponent q.</summary>
    internal int MinExponent { get; }

    /// <summary>The largest exponent q.</summary>
    internal int MaxExponent { get; }

    /// <summary>10 to the p: the first coefficient the kind cannot hold.</summary>
    internal UInt128 Limit { get; }

    /// <summary>The longest canonical JSON text, in bytes.</summary>
    internal int MaxTextLength { get; }

    /// <summary>Whether (coefficient, exponent) is a datum of the kind.</summary>
    internal bool Contains(UInt128 coefficient, int exponent) =>
        coefficient < Limit && exponent >= MinExponent && exponent <= MaxExponent;
}
