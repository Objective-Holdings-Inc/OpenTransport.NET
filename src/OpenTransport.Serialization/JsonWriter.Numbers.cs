// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Numerics;

namespace OpenTransport.Serialization;

public ref partial struct JsonWriter
{
    /// <summary>Writes a <c>int8</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt8(sbyte value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatInt8(value, text)]);
    }

    /// <summary>Writes a <c>int16</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt16(short value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatInt16(value, text)]);
    }

    /// <summary>Writes a <c>int32</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt32(int value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatInt32(value, text)]);
    }

    /// <summary>Writes a <c>int64</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt64(long value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatInt64(value, text)]);
    }

    /// <summary>Writes a <c>int128</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt128(Int128 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatInt128(value, text)]);
    }

    /// <summary>Writes a <c>uint8</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt8(byte value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatUInt8(value, text)]);
    }

    /// <summary>Writes a <c>uint16</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt16(ushort value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatUInt16(value, text)]);
    }

    /// <summary>Writes a <c>uint32</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt32(uint value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatUInt32(value, text)]);
    }

    /// <summary>Writes a <c>uint64</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt64(ulong value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatUInt64(value, text)]);
    }

    /// <summary>Writes a <c>uint128</c> as its canonical integer text.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt128(UInt128 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        WriteNumberToken(text[..JsonNumbers.FormatUInt128(value, text)]);
    }

    /// <summary>Writes a <c>binary16</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteBinary16(Half value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary16(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>Writes a <c>binary32</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteBinary32(float value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary32(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>Writes a <c>binary64</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteBinary64(double value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary64(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>Writes a <c>binary128</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteBinary128(Binary128 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary128(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>Writes a <c>decimal32</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteDecimal32(Decimal32 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatDecimal32(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>Writes a <c>decimal64</c> as its canonical number text.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteDecimal64(Decimal64 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatDecimal64(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }

    /// <summary>
    /// Writes a <see cref="decimal"/> in the <c>decimal128</c> form (OpenTransport.NET-archive#180). The conversion is exact: the 96-bit
    /// coefficient and the scale (at most 28) are kept, so 1.50 stays 1.50 (OT-WIRE-303).
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>; a <see cref="decimal"/> is always a datum.</returns>
    public WireReason WriteSystemDecimal(decimal value) =>
        WriteDecimal128(OtDecimal.FromSystemDecimal(value));

    /// <summary>Writes a <c>decimal128</c> as its shortest number token, keeping its exponent.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal of the formatter (<see cref="WireReason.NonFinite"/>, <see cref="WireReason.Range"/>) with nothing written.</returns>
    public WireReason WriteDecimal128(Decimal128 value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatDecimal128(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        WriteNumberToken(text[..written]);
        return WireReason.None;
    }
}
