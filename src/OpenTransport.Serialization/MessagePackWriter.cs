// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace OpenTransport.Serialization;

/// <summary>
/// A strict MessagePack writer. It writes exactly one form per value (the shortest
/// integer format, the ext codes of OT-WIRE-013, BID decimals) and refuses a value outside the kind instead of
/// rounding or replacing it (OT-WIRE-006). The one replacement is the decimal negative-zero fold (OT-WIRE-305).
/// Methods that cannot refuse return nothing; the others return the reason and write nothing on a refusal.
/// </summary>
public ref partial struct MessagePackWriter
{
    private readonly IBufferWriter<byte> _output;
    private int _depth;

    /// <summary>Starts writing into <paramref name="output"/>.</summary>
    /// <param name="output">The buffer the bytes go to.</param>
    public MessagePackWriter(IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
    }

    /// <summary>Writes an int8 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt8(sbyte value) => WriteSigned(value);

    /// <summary>Writes an int16 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt16(short value) => WriteSigned(value);

    /// <summary>Writes an int32 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt32(int value) => WriteSigned(value);

    /// <summary>Writes an int64 in its shortest form, which is also how a duration in microseconds is written.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt64(long value) => WriteSigned(value);

    /// <summary>Writes a uint8 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt8(byte value) => WriteUnsigned(value);

    /// <summary>Writes a uint16 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt16(ushort value) => WriteUnsigned(value);

    /// <summary>Writes a uint32 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt32(uint value) => WriteUnsigned(value);

    /// <summary>Writes a uint64 in its shortest form.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt64(ulong value) => WriteUnsigned(value);

    /// <summary>Writes an int128 as fixext 16 with code 0x15, whatever its size.</summary>
    /// <param name="value">The value.</param>
    public void WriteInt128(Int128 value)
    {
        var span = _output.GetSpan(18);
        span[0] = 0xd8;
        span[1] = 0x15;
        BinaryPrimitives.WriteInt128BigEndian(span[2..], value);
        _output.Advance(18);
    }

    /// <summary>Writes a uint128 as fixext 16 with code 0x16, whatever its size.</summary>
    /// <param name="value">The value.</param>
    public void WriteUInt128(UInt128 value)
    {
        var span = _output.GetSpan(18);
        span[0] = 0xd8;
        span[1] = 0x16;
        BinaryPrimitives.WriteUInt128BigEndian(span[2..], value);
        _output.Advance(18);
    }

    /// <summary>Writes a binary16 as fixext 2 with code 0x18; negative zero is carried.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public WireReason WriteBinary16(Half value)
    {
        if (!Half.IsFinite(value))
        {
            return WireReason.NonFinite;
        }

        var span = _output.GetSpan(4);
        span[0] = 0xd5;
        span[1] = 0x18;
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], BitConverter.HalfToUInt16Bits(value));
        _output.Advance(4);
        return WireReason.None;
    }

    /// <summary>Writes a binary32 as float 32; negative zero is carried.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public WireReason WriteBinary32(float value)
    {
        if (!float.IsFinite(value))
        {
            return WireReason.NonFinite;
        }

        var span = _output.GetSpan(5);
        span[0] = 0xca;
        BinaryPrimitives.WriteUInt32BigEndian(span[1..], BitConverter.SingleToUInt32Bits(value));
        _output.Advance(5);
        return WireReason.None;
    }

    /// <summary>Writes a binary64 as float 64; negative zero is carried.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public WireReason WriteBinary64(double value)
    {
        if (!double.IsFinite(value))
        {
            return WireReason.NonFinite;
        }

        var span = _output.GetSpan(9);
        span[0] = 0xcb;
        BinaryPrimitives.WriteUInt64BigEndian(span[1..], BitConverter.DoubleToUInt64Bits(value));
        _output.Advance(9);
        return WireReason.None;
    }

    /// <summary>Writes a binary128 as fixext 16 with code 0x17; negative zero is carried.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities.</returns>
    public WireReason WriteBinary128(Binary128 value)
    {
        if (!value.IsFinite)
        {
            return WireReason.NonFinite;
        }

        var span = _output.GetSpan(18);
        span[0] = 0xd8;
        span[1] = 0x17;
        BinaryPrimitives.WriteUInt128BigEndian(span[2..], value.Bits);
        _output.Advance(18);
        return WireReason.None;
    }

    /// <summary>Writes a decimal32 as fixext 4 with code 0x14, keeping its exponent; a negative zero is written as zero.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.Range"/> for bits that are no datum.</returns>
    public WireReason WriteDecimal32(Decimal32 value)
    {
        var bits = Decimal32.EncodeBinary(value);
        var reason = Bid.Decode32(bits, out _, out _, out _);
        if (reason == WireReason.NegativeZero)
        {
            bits &= ~(1U << 31);
        }
        else if (reason != WireReason.None)
        {
            return ToWriteRefusal(reason);
        }

        var span = _output.GetSpan(6);
        span[0] = 0xd6;
        span[1] = 0x14;
        BinaryPrimitives.WriteUInt32BigEndian(span[2..], bits);
        _output.Advance(6);
        return WireReason.None;
    }

    /// <summary>Writes a decimal64 as fixext 8 with code 0x13, keeping its exponent; a negative zero is written as zero.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.Range"/> for bits that are no datum.</returns>
    public WireReason WriteDecimal64(Decimal64 value)
    {
        var bits = Decimal64.EncodeBinary(value);
        var reason = Bid.Decode64(bits, out _, out _, out _);
        if (reason == WireReason.NegativeZero)
        {
            bits &= ~(1UL << 63);
        }
        else if (reason != WireReason.None)
        {
            return ToWriteRefusal(reason);
        }

        var span = _output.GetSpan(10);
        span[0] = 0xd7;
        span[1] = 0x13;
        BinaryPrimitives.WriteUInt64BigEndian(span[2..], bits);
        _output.Advance(10);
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

    /// <summary>Writes a decimal128 (fixext 16, code 0x12) in the BID layout.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN and the infinities, or <see cref="WireReason.Range"/> for bits that are no datum.</returns>
    public WireReason WriteDecimal128(Decimal128 value)
    {
        var bits = Decimal128.EncodeBinary(value);
        var reason = Bid.Decode128(bits, out _, out _, out _);
        if (reason == WireReason.NegativeZero)
        {
            bits &= ~(UInt128.One << 127);
        }
        else if (reason != WireReason.None)
        {
            return ToWriteRefusal(reason);
        }

        var span = _output.GetSpan(18);
        span[0] = 0xd8;
        span[1] = 0x12;
        BinaryPrimitives.WriteUInt128BigEndian(span[2..], bits);
        _output.Advance(18);
        return WireReason.None;
    }

    /// <summary>A bit pattern that decodes to no datum is a value outside the kind on the write side.</summary>
    private static WireReason ToWriteRefusal(WireReason readReason) =>
        readReason == WireReason.NonFinite ? WireReason.NonFinite : WireReason.Range;

    private void WriteSigned(long value)
    {
        if (value >= 0)
        {
            WriteUnsigned((ulong)value);
            return;
        }

        if (value >= -32)
        {
            var span = _output.GetSpan(1);
            span[0] = (byte)value;
            _output.Advance(1);
        }
        else if (value >= sbyte.MinValue)
        {
            var span = _output.GetSpan(2);
            span[0] = 0xd0;
            span[1] = (byte)value;
            _output.Advance(2);
        }
        else if (value >= short.MinValue)
        {
            var span = _output.GetSpan(3);
            span[0] = 0xd1;
            BinaryPrimitives.WriteInt16BigEndian(span[1..], (short)value);
            _output.Advance(3);
        }
        else if (value >= int.MinValue)
        {
            var span = _output.GetSpan(5);
            span[0] = 0xd2;
            BinaryPrimitives.WriteInt32BigEndian(span[1..], (int)value);
            _output.Advance(5);
        }
        else
        {
            var span = _output.GetSpan(9);
            span[0] = 0xd3;
            BinaryPrimitives.WriteInt64BigEndian(span[1..], value);
            _output.Advance(9);
        }
    }

    private void WriteUnsigned(ulong value)
    {
        if (value <= 0x7f)
        {
            var span = _output.GetSpan(1);
            span[0] = (byte)value;
            _output.Advance(1);
        }
        else if (value <= byte.MaxValue)
        {
            var span = _output.GetSpan(2);
            span[0] = 0xcc;
            span[1] = (byte)value;
            _output.Advance(2);
        }
        else if (value <= ushort.MaxValue)
        {
            var span = _output.GetSpan(3);
            span[0] = 0xcd;
            BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)value);
            _output.Advance(3);
        }
        else if (value <= uint.MaxValue)
        {
            var span = _output.GetSpan(5);
            span[0] = 0xce;
            BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)value);
            _output.Advance(5);
        }
        else
        {
            var span = _output.GetSpan(9);
            span[0] = 0xcf;
            BinaryPrimitives.WriteUInt64BigEndian(span[1..], value);
            _output.Advance(9);
        }
    }
}
