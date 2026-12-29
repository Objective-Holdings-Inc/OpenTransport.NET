// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace OpenTransport.Serialization;

/// <summary>
/// A strict MessagePack reader over one span. Every read either returns
/// <see cref="WireReason.None"/> with the value, or names the one reason the bytes are refused; nothing is
/// converted, defaulted or skipped (OT-WIRE-005). After a refusal the reader must not be used again: the read
/// of the whole body has failed. A read never throws for malformed input.
/// </summary>
public ref partial struct MessagePackReader
{
    private const byte NIL = 0xc0;
    private const byte NEVER_USED = 0xc1;
    private const byte FLOAT32 = 0xca;
    private const byte FLOAT64 = 0xcb;
    private const byte FIXEXT2 = 0xd5;
    private const byte FIXEXT4 = 0xd6;
    private const byte FIXEXT8 = 0xd7;
    private const byte FIXEXT16 = 0xd8;

    private const byte EXT_INT128 = 0x15;
    private const byte EXT_UINT128 = 0x16;
    private const byte EXT_BINARY128 = 0x17;
    private const byte EXT_BINARY16 = 0x18;
    private const byte EXT_DECIMAL128 = 0x12;
    private const byte EXT_DECIMAL64 = 0x13;
    private const byte EXT_DECIMAL32 = 0x14;

    private readonly ReadOnlySpan<byte> _input;
    private int _position;
    private int _depth;

    /// <summary>Starts reading at the first byte of <paramref name="input"/>.</summary>
    /// <param name="input">The MessagePack bytes of one body.</param>
    public MessagePackReader(ReadOnlySpan<byte> input)
    {
        _input = input;
        _position = 0;
    }

    /// <summary>The number of bytes consumed.</summary>
    public readonly int Position => _position;

    /// <summary>The number of bytes not yet consumed.</summary>
    public readonly int Remaining => _input.Length - _position;

    /// <summary>Checks that the body ended with its value (OT-WIRE-004).</summary>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.TrailingBytes"/>.</returns>
    public readonly WireReason Finish() =>
        _position == _input.Length ? WireReason.None : WireReason.TrailingBytes;

    /// <summary>Reads an int8.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadInt8(out sbyte value)
    {
        var reason = ReadSigned((ulong)sbyte.MaxValue, 1UL << 7, out var wide);
        value = (sbyte)wide;
        return reason;
    }

    /// <summary>Reads an int16.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadInt16(out short value)
    {
        var reason = ReadSigned((ulong)short.MaxValue, 1UL << 15, out var wide);
        value = (short)wide;
        return reason;
    }

    /// <summary>Reads an int32.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadInt32(out int value)
    {
        var reason = ReadSigned((ulong)int.MaxValue, 1UL << 31, out var wide);
        value = (int)wide;
        return reason;
    }

    /// <summary>Reads an int64, which is also how a duration in microseconds is read.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadInt64(out long value) =>
        ReadSigned((ulong)long.MaxValue, 1UL << 63, out value);

    /// <summary>Reads a uint8.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUInt8(out byte value)
    {
        var reason = ReadUnsigned(byte.MaxValue, out var wide);
        value = (byte)wide;
        return reason;
    }

    /// <summary>Reads a uint16.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUInt16(out ushort value)
    {
        var reason = ReadUnsigned(ushort.MaxValue, out var wide);
        value = (ushort)wide;
        return reason;
    }

    /// <summary>Reads a uint32.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUInt32(out uint value)
    {
        var reason = ReadUnsigned(uint.MaxValue, out var wide);
        value = (uint)wide;
        return reason;
    }

    /// <summary>Reads a uint64.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUInt64(out ulong value) => ReadUnsigned(ulong.MaxValue, out value);

    /// <summary>Reads an int128 (fixext 16, code 0x15).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadInt128(out Int128 value)
    {
        value = 0;
        var reason = ReadFixext(FIXEXT16, EXT_INT128, out var payload);
        if (reason == WireReason.None)
        {
            value = BinaryPrimitives.ReadInt128BigEndian(payload);
        }

        return reason;
    }

    /// <summary>Reads a uint128 (fixext 16, code 0x16).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUInt128(out UInt128 value)
    {
        value = 0;
        var reason = ReadFixext(FIXEXT16, EXT_UINT128, out var payload);
        if (reason == WireReason.None)
        {
            value = BinaryPrimitives.ReadUInt128BigEndian(payload);
        }

        return reason;
    }

    /// <summary>Reads a binary16 (fixext 2, code 0x18); NaN and the infinities are refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBinary16(out Half value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT2, EXT_BINARY16, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if ((bits & 0x7c00) == 0x7c00)
        {
            return WireReason.NonFinite;
        }

        value = BitConverter.UInt16BitsToHalf(bits);
        return WireReason.None;
    }

    /// <summary>Reads a binary32 (float 32); NaN and the infinities are refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBinary32(out float value)
    {
        value = 0;
        var reason = ReadMarkedPayload(FLOAT32, 4, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt32BigEndian(payload);
        if ((bits & 0x7f800000) == 0x7f800000)
        {
            return WireReason.NonFinite;
        }

        value = BitConverter.UInt32BitsToSingle(bits);
        return WireReason.None;
    }

    /// <summary>Reads a binary64 (float 64); NaN and the infinities are refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBinary64(out double value)
    {
        value = 0;
        var reason = ReadMarkedPayload(FLOAT64, 8, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt64BigEndian(payload);
        if ((bits & 0x7ff0000000000000UL) == 0x7ff0000000000000UL)
        {
            return WireReason.NonFinite;
        }

        value = BitConverter.UInt64BitsToDouble(bits);
        return WireReason.None;
    }

    /// <summary>Reads a binary128 (fixext 16, code 0x17); NaN and the infinities are refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBinary128(out Binary128 value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT16, EXT_BINARY128, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var candidate = new Binary128(BinaryPrimitives.ReadUInt128BigEndian(payload));
        if (!candidate.IsFinite)
        {
            return WireReason.NonFinite;
        }

        value = candidate;
        return WireReason.None;
    }

    /// <summary>Reads a decimal32 (fixext 4, code 0x14) in the BID layout; every non-canonical pattern is refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadDecimal32(out Decimal32 value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT4, EXT_DECIMAL32, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt32BigEndian(payload);
        reason = Bid.Decode32(bits, out _, out _, out _);
        if (reason == WireReason.None)
        {
            value = Decimal32.DecodeBinary(bits);
        }

        return reason;
    }

    /// <summary>Reads a decimal64 (fixext 8, code 0x13) in the BID layout; every non-canonical pattern is refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadDecimal64(out Decimal64 value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT8, EXT_DECIMAL64, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt64BigEndian(payload);
        reason = Bid.Decode64(bits, out _, out _, out _);
        if (reason == WireReason.None)
        {
            value = Decimal64.DecodeBinary(bits);
        }

        return reason;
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

    /// <summary>Reads a decimal128 (fixext 16, code 0x12) in the BID layout; every non-canonical pattern is refused.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadDecimal128(out Decimal128 value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT16, EXT_DECIMAL128, out var payload);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var bits = BinaryPrimitives.ReadUInt128BigEndian(payload);
        reason = Bid.Decode128(bits, out _, out _, out _);
        if (reason == WireReason.None)
        {
            value = Decimal128.DecodeBinary(bits);
        }

        return reason;
    }

    /// <summary>
    /// The reason for a token that is not the slot's format and not an ext: <c>c1</c> is never valid MessagePack,
    /// nil is a null in a slot that is not nullable, and everything else is another type.
    /// </summary>
    private static WireReason OtherToken(byte marker) =>
        marker switch
        {
            NEVER_USED => WireReason.Syntax,
            NIL => WireReason.NullNotAllowed,
            _ => WireReason.WrongType,
        };

    /// <summary>
    /// Reads one integer token of the int family in its shortest form, as a sign and a magnitude. A token that
    /// is longer than its value needs is refused before any range is judged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private WireReason ReadIntegerToken(out bool negative, out ulong magnitude)
    {
        negative = false;
        magnitude = 0;
        var rest = _input[_position..];
        if (rest.IsEmpty)
        {
            return WireReason.UnderRead;
        }

        var marker = rest[0];
        if (marker <= 0x7f)
        {
            magnitude = marker;
            _position++;
            return WireReason.None;
        }

        if (marker >= 0xe0)
        {
            negative = true;
            magnitude = (ulong)(0x100 - marker);
            _position++;
            return WireReason.None;
        }

        int length;
        switch (marker)
        {
            case 0xcc:
                length = 2;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                magnitude = rest[1];
                if (magnitude <= 0x7f)
                {
                    return WireReason.NonShortest;
                }

                break;
            case 0xcd:
                length = 3;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                magnitude = BinaryPrimitives.ReadUInt16BigEndian(rest[1..]);
                if (magnitude <= byte.MaxValue)
                {
                    return WireReason.NonShortest;
                }

                break;
            case 0xce:
                length = 5;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                magnitude = BinaryPrimitives.ReadUInt32BigEndian(rest[1..]);
                if (magnitude <= ushort.MaxValue)
                {
                    return WireReason.NonShortest;
                }

                break;
            case 0xcf:
                length = 9;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                magnitude = BinaryPrimitives.ReadUInt64BigEndian(rest[1..]);
                if (magnitude <= uint.MaxValue)
                {
                    return WireReason.NonShortest;
                }

                break;
            case 0xd0:
                length = 2;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                if ((sbyte)rest[1] >= -32)
                {
                    return WireReason.NonShortest;
                }

                negative = true;
                magnitude = (ulong)(-(long)(sbyte)rest[1]);
                break;
            case 0xd1:
                length = 3;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                var int16 = BinaryPrimitives.ReadInt16BigEndian(rest[1..]);
                if (int16 >= sbyte.MinValue)
                {
                    return WireReason.NonShortest;
                }

                negative = true;
                magnitude = (ulong)(-(long)int16);
                break;
            case 0xd2:
                length = 5;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                var int32 = BinaryPrimitives.ReadInt32BigEndian(rest[1..]);
                if (int32 >= short.MinValue)
                {
                    return WireReason.NonShortest;
                }

                negative = true;
                magnitude = (ulong)(-(long)int32);
                break;
            case 0xd3:
                length = 9;
                if (rest.Length < length)
                {
                    return WireReason.UnderRead;
                }

                var int64 = BinaryPrimitives.ReadInt64BigEndian(rest[1..]);
                if (int64 >= int.MinValue)
                {
                    return WireReason.NonShortest;
                }

                negative = true;
                magnitude = unchecked(0UL - (ulong)int64);
                break;
            default:
                return OtherToken(marker);
        }

        _position += length;
        return WireReason.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private WireReason ReadSigned(ulong maxPositive, ulong maxNegativeMagnitude, out long value)
    {
        value = 0;
        var reason = ReadIntegerToken(out var negative, out var magnitude);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (negative)
        {
            if (magnitude > maxNegativeMagnitude)
            {
                return WireReason.Range;
            }

            value = unchecked((long)(0UL - magnitude));
        }
        else
        {
            if (magnitude > maxPositive)
            {
                return WireReason.Range;
            }

            value = (long)magnitude;
        }

        return WireReason.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private WireReason ReadUnsigned(ulong max, out ulong value)
    {
        value = 0;
        var reason = ReadIntegerToken(out var negative, out var magnitude);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (negative || magnitude > max)
        {
            return WireReason.Range;
        }

        value = magnitude;
        return WireReason.None;
    }

    /// <summary>Reads a marker followed by a fixed payload (float 32 or float 64).</summary>
    private WireReason ReadMarkedPayload(
        byte marker,
        int payloadLength,
        out ReadOnlySpan<byte> payload
    )
    {
        payload = default;
        var rest = _input[_position..];
        if (rest.IsEmpty)
        {
            return WireReason.UnderRead;
        }

        if (rest[0] != marker)
        {
            return OtherToken(rest[0]);
        }

        if (rest.Length < 1 + payloadLength)
        {
            return WireReason.UnderRead;
        }

        payload = rest.Slice(1, payloadLength);
        _position += 1 + payloadLength;
        return WireReason.None;
    }

    /// <summary>
    /// Reads a fixext of the slot's width and ext code (OT-WIRE-012): another code is <c>ext-mismatch</c>, the
    /// right code in another width is <c>length</c>, and the formats the protocol never uses (fixext 1, ext 8,
    /// 16 and 32) are <c>ext-mismatch</c>. The header decides before the payload is looked at.
    /// </summary>
    private WireReason ReadFixext(byte marker, byte code, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        var rest = _input[_position..];
        if (rest.IsEmpty)
        {
            return WireReason.UnderRead;
        }

        var first = rest[0];
        if (first is >= FIXEXT2 and <= FIXEXT16)
        {
            if (rest.Length < 2)
            {
                return WireReason.UnderRead;
            }

            if (rest[1] != code)
            {
                return WireReason.ExtMismatch;
            }

            if (first != marker)
            {
                return WireReason.Length;
            }

            var length = 1 << (first - 0xd4);
            if (rest.Length < 2 + length)
            {
                return WireReason.UnderRead;
            }

            payload = rest.Slice(2, length);
            _position += 2 + length;
            return WireReason.None;
        }

        return first is 0xc7 or 0xc8 or 0xc9 or 0xd4 ? WireReason.ExtMismatch : OtherToken(first);
    }
}
