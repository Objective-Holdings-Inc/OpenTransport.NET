// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The order of map keys on the wire (OT-WIRE-511): ascending by the unsigned bytes of the keys' UTF-8 encoding,
/// which is the order of their Unicode code points. A .NET string compares by UTF-16 code unit, which differs for
/// a supplementary character against U+E000 to U+FFFF, so a writer that sorts a <c>Dictionary</c> sorts with this.
/// </summary>
public static class MapKeyOrder
{
    /// <summary>Compares two well-formed UTF-16 keys by the UTF-8 bytes they encode to, without encoding them.</summary>
    /// <param name="left">The first key.</param>
    /// <param name="right">The second key.</param>
    /// <returns>A negative number when <paramref name="left"/> sorts first, zero when the keys are equal, a positive number when <paramref name="right"/> sorts first.</returns>
    public static int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var common = left.CommonPrefixLength(right);
        if (common == left.Length || common == right.Length)
        {
            return left.Length.CompareTo(right.Length);
        }

        var a = left[common];
        var b = right[common];
        if (a >= 0xd800 && b >= 0xd800)
        {
            // Surrogates (the supplementary planes) sort after U+E000 to U+FFFF in UTF-8, so lift them above it.
            a = a >= 0xe000 ? (char)(a - 0x800) : (char)(a + 0x2000);
            b = b >= 0xe000 ? (char)(b - 0x800) : (char)(b + 0x2000);
        }

        return a.CompareTo(b);
    }
}
