// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// The scalar part of the <c>enum</c> and <c>flags</c> kinds (OT-WIRE-500, OT-WIRE-501). Both are integers on the
/// wire, in the form of their declared underlying kind: read or write the integer with that kind's reader or
/// writer (<c>ReadInt32</c>, <c>WriteUInt8</c> and so on), then judge it here against the declared values. The
/// declared values come from the generated code as a span; nothing is looked up by name or by reflection.
/// </summary>
public static class WireEnums
{
    /// <summary>Judges an enum value: it must be one of the declared values, on read and on write alike.</summary>
    /// <typeparam name="T">The underlying integer type of the enum.</typeparam>
    /// <param name="value">The integer read from the wire, or about to be written.</param>
    /// <param name="declared">The values the enum declares.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UndeclaredEnum"/>.</returns>
    public static WireReason CheckEnum<T>(T value, ReadOnlySpan<T> declared)
        where T : IBinaryInteger<T> =>
        declared.Contains(value) ? WireReason.None : WireReason.UndeclaredEnum;

    /// <summary>Judges a flags value: every set bit must lie in the union of the declared values; zero is legal.</summary>
    /// <typeparam name="T">The underlying integer type of the flags.</typeparam>
    /// <param name="value">The integer read from the wire, or about to be written.</param>
    /// <param name="declared">The values the flags type declares.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.FlagsMask"/>.</returns>
    public static WireReason CheckFlags<T>(T value, ReadOnlySpan<T> declared)
        where T : IBinaryInteger<T>
    {
        var union = T.Zero;
        foreach (var member in declared)
        {
            union |= member;
        }

        return (value & ~union) == T.Zero ? WireReason.None : WireReason.FlagsMask;
    }
}
