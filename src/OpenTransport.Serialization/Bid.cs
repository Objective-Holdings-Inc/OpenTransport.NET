// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Runtime.CompilerServices;

namespace OpenTransport.Serialization;

/// <summary>
/// The BID bit layout of the IEEE 754 decimal formats (<c>spec/number-text.md</c> section 5) with the strict
/// validity rules of the wire: a pattern decodes only when it is the canonical encoding of one datum
/// (sign, coefficient below 10^p, exponent in range); NaN, infinities, over-large coefficients, the large form
/// of decimal128 and negative zero are named refusals. Every bit pattern that decodes is the one canonical
/// encoding of its datum, so writing needs no second canonicalisation step.
/// </summary>
internal static class Bid
{
    internal const int DECIMAL32_DIGITS = 7;
    internal const int DECIMAL32_MIN_EXPONENT = -101;
    internal const int DECIMAL32_MAX_EXPONENT = 90;
    internal const int DECIMAL64_DIGITS = 16;
    internal const int DECIMAL64_MIN_EXPONENT = -398;
    internal const int DECIMAL64_MAX_EXPONENT = 369;
    internal const int DECIMAL128_DIGITS = 34;
    internal const int DECIMAL128_MIN_EXPONENT = -6176;
    internal const int DECIMAL128_MAX_EXPONENT = 6111;

    /// <summary>10 to the 34th power: the first coefficient decimal128 cannot hold.</summary>
    internal static readonly UInt128 Limit128 = new(0x1ED09BEAD87C0UL, 0x378D8E6400000000UL);

    private const ulong LIMIT64 = 10_000_000_000_000_000UL;
    private const uint LIMIT32 = 10_000_000U;

    private const int COMBINATION_LARGE_FORM = 24;
    private const int COMBINATION_NON_FINITE = 30;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static WireReason Decode32(
        uint bits,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        negative = bits >> 31 != 0;
        var combination = (int)((bits >> 26) & 0x1f);
        if (combination >= COMBINATION_NON_FINITE)
        {
            coefficient = 0;
            exponent = 0;
            return WireReason.NonFinite;
        }

        uint c;
        if (combination >= COMBINATION_LARGE_FORM)
        {
            exponent = (int)((bits >> 21) & 0xff) - 101;
            c = (1U << 23) | (bits & 0x1fffff);
        }
        else
        {
            exponent = (int)((bits >> 23) & 0xff) - 101;
            c = bits & 0x7fffff;
        }

        coefficient = c;
        if (c >= LIMIT32)
        {
            return WireReason.NonCanonical;
        }

        return negative && c == 0 ? WireReason.NegativeZero : WireReason.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static WireReason Decode64(
        ulong bits,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        negative = bits >> 63 != 0;
        var combination = (int)((bits >> 58) & 0x1f);
        if (combination >= COMBINATION_NON_FINITE)
        {
            coefficient = 0;
            exponent = 0;
            return WireReason.NonFinite;
        }

        ulong c;
        if (combination >= COMBINATION_LARGE_FORM)
        {
            exponent = (int)((bits >> 51) & 0x3ff) - 398;
            c = (1UL << 53) | (bits & 0x7ffffffffffffUL);
        }
        else
        {
            exponent = (int)((bits >> 53) & 0x3ff) - 398;
            c = bits & 0x1fffffffffffffUL;
        }

        coefficient = c;
        if (c >= LIMIT64)
        {
            return WireReason.NonCanonical;
        }

        return negative && c == 0 ? WireReason.NegativeZero : WireReason.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static WireReason Decode128(
        UInt128 bits,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        negative = (ulong)(bits >> 64) >> 63 != 0;
        var combination = (int)((ulong)(bits >> 64) >> 58) & 0x1f;
        coefficient = 0;
        exponent = 0;
        if (combination >= COMBINATION_NON_FINITE)
        {
            return WireReason.NonFinite;
        }

        // The large form always holds a coefficient of 2^113 or more, which is above 10^34.
        if (combination >= COMBINATION_LARGE_FORM)
        {
            return WireReason.NonCanonical;
        }

        coefficient = bits & ((UInt128.One << 113) - 1);
        exponent = (int)(((ulong)(bits >> 64) >> 49) & 0x3fff) - 6176;
        if (coefficient >= Limit128)
        {
            return WireReason.NonCanonical;
        }

        return negative && coefficient == 0 ? WireReason.NegativeZero : WireReason.None;
    }

    /// <summary>The canonical bits of a datum that is already known to be in range.</summary>
    internal static uint Compose32(bool negative, uint coefficient, int exponent)
    {
        var sign = negative ? 1U << 31 : 0U;
        var biased = (uint)(exponent + 101);
        return coefficient < 1U << 23
            ? sign | (biased << 23) | coefficient
            : sign | (3U << 29) | (biased << 21) | (coefficient - (1U << 23));
    }

    /// <summary>The canonical bits of a datum that is already known to be in range.</summary>
    internal static ulong Compose64(bool negative, ulong coefficient, int exponent)
    {
        var sign = negative ? 1UL << 63 : 0UL;
        var biased = (ulong)(exponent + 398);
        return coefficient < 1UL << 53
            ? sign | (biased << 53) | coefficient
            : sign | (3UL << 61) | (biased << 51) | (coefficient - (1UL << 53));
    }

    /// <summary>The canonical bits of a datum that is already known to be in range.</summary>
    internal static UInt128 Compose128(bool negative, UInt128 coefficient, int exponent)
    {
        var sign = negative ? UInt128.One << 127 : UInt128.Zero;
        return sign | ((UInt128)(uint)(exponent + 6176) << 113) | coefficient;
    }
}
