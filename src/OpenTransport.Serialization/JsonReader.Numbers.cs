// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;

namespace OpenTransport.Serialization;

public ref partial struct JsonReader
{
    /// <summary>Reads a <c>int8</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadInt8(out sbyte value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt8(token, out value) : reason;
    }

    /// <summary>Reads a <c>int16</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadInt16(out short value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt16(token, out value) : reason;
    }

    /// <summary>Reads a <c>int32</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadInt32(out int value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt32(token, out value) : reason;
    }

    /// <summary>Reads a <c>int64</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadInt64(out long value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt64(token, out value) : reason;
    }

    /// <summary>Reads a <c>int128</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadInt128(out Int128 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt128(token, out value) : reason;
    }

    /// <summary>Reads a <c>uint8</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadUInt8(out byte value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseUInt8(token, out value) : reason;
    }

    /// <summary>Reads a <c>uint16</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadUInt16(out ushort value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseUInt16(token, out value) : reason;
    }

    /// <summary>Reads a <c>uint32</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadUInt32(out uint value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseUInt32(token, out value) : reason;
    }

    /// <summary>Reads a <c>uint64</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadUInt64(out ulong value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseUInt64(token, out value) : reason;
    }

    /// <summary>Reads a <c>uint128</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadUInt128(out UInt128 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseUInt128(token, out value) : reason;
    }

    /// <summary>Reads a <c>binary16</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadBinary16(out Half value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseBinary16(token, out value) : reason;
    }

    /// <summary>Reads a <c>binary32</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadBinary32(out float value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseBinary32(token, out value) : reason;
    }

    /// <summary>Reads a <c>binary64</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadBinary64(out double value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseBinary64(token, out value) : reason;
    }

    /// <summary>Reads a <c>binary128</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadBinary128(out Binary128 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseBinary128(token, out value) : reason;
    }

    /// <summary>Reads a <c>decimal32</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadDecimal32(out Decimal32 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseDecimal32(token, out value) : reason;
    }

    /// <summary>Reads a <c>decimal64</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadDecimal64(out Decimal64 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseDecimal64(token, out value) : reason;
    }

    /// <summary>
    /// Reads a <c>decimal128</c> into a <see cref="decimal"/> (OpenTransport.NET-archive#180). A value no <see cref="decimal"/> holds (an
    /// exponent above 0 or below -28, or a coefficient past 96 bits) is refused with <see cref="WireReason.Range"/>
    /// (OT-WIRE-700, the fixed96 conversion): it is never rounded or clamped.
    /// </summary>
    /// <param name="value">The value; 0 when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the value is refused.</returns>
    public WireReason ReadSystemDecimal(out decimal value)
    {
        value = 0;
        var reason = ReadDecimal128(out Decimal128 wide);
        return reason == WireReason.None ? OtDecimal.ToSystemDecimal(wide, out value) : reason;
    }

    /// <summary>Reads a <c>decimal128</c> from its number token, judged by the parser of the kind.</summary>
    /// <param name="value">The value; the default when the read is refused.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the token or the parser refuses.</returns>
    public WireReason ReadDecimal128(out Decimal128 value)
    {
        value = default;
        var reason = ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseDecimal128(token, out value) : reason;
    }
}
