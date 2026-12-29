// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Binary;

namespace OpenTransport.Session;

/// <summary>
/// A QUIC variable-length integer (RFC 9000 section 16) in its shortest form (OT-SES-100). A longer form is
/// <see cref="FrameReason.NonShortest"/>; an input that ends inside the encoding is <see cref="FrameReason.UnderRead"/>.
/// </summary>
public static class SessionVarint
{
    /// <summary>The largest value a QUIC varint holds (2^62 - 1).</summary>
    public const ulong MaxValue = (1UL << 62) - 1;

    /// <summary>The number of bytes of the shortest encoding of <paramref name="value"/>.</summary>
    /// <param name="value">The integer; values above <see cref="MaxValue"/> still report 8.</param>
    /// <returns>1, 2, 4 or 8.</returns>
    public static int Size(ulong value)
    {
        if (value < 64)
        {
            return 1;
        }

        if (value < 16384)
        {
            return 2;
        }

        return value < 1073741824UL ? 4 : 8;
    }

    /// <summary>Writes <paramref name="value"/> in its shortest form.</summary>
    /// <param name="output">The buffer the bytes go to.</param>
    /// <param name="value">The integer, at most <see cref="MaxValue"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is greater than <see cref="MaxValue"/>.</exception>
    public static void Write(IBufferWriter<byte> output, ulong value)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxValue);
        if (value < 64)
        {
            var span = output.GetSpan(1);
            span[0] = (byte)value;
            output.Advance(1);
            return;
        }

        if (value < 16384)
        {
            var span = output.GetSpan(2);
            span[0] = (byte)(0x40 | (value >> 8));
            span[1] = (byte)value;
            output.Advance(2);
            return;
        }

        if (value < 1073741824UL)
        {
            var span = output.GetSpan(4);
            BinaryPrimitives.WriteUInt32BigEndian(span, (uint)value);
            span[0] |= 0x80;
            output.Advance(4);
            return;
        }

        var eight = output.GetSpan(8);
        BinaryPrimitives.WriteUInt64BigEndian(eight, value);
        eight[0] |= 0xC0;
        output.Advance(8);
    }

    /// <summary>Reads one varint at <paramref name="offset"/> and advances it past the encoding.</summary>
    /// <param name="input">The bytes.</param>
    /// <param name="offset">The start of the varint; advanced on success.</param>
    /// <param name="value">The integer when the read succeeds.</param>
    /// <returns><see cref="FrameReason.None"/>, <see cref="FrameReason.UnderRead"/> or <see cref="FrameReason.NonShortest"/>.</returns>
    public static FrameReason TryRead(ReadOnlySpan<byte> input, ref int offset, out ulong value)
    {
        value = 0;
        if ((uint)offset >= (uint)input.Length)
        {
            return FrameReason.UnderRead;
        }

        var first = input[offset];
        var length = 1 << (first >> 6);
        if (offset > input.Length - length)
        {
            return FrameReason.UnderRead;
        }

        ulong decoded = (uint)(first & 0x3F);
        for (var i = 1; i < length; i++)
        {
            decoded = (decoded << 8) | input[offset + i];
        }

        if (Size(decoded) != length)
        {
            return FrameReason.NonShortest;
        }

        offset += length;
        value = decoded;
        return FrameReason.None;
    }
}
