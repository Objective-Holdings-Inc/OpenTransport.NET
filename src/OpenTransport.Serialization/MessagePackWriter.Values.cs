// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Text;

namespace OpenTransport.Serialization;

// The non-numeric kinds: boolean, string, bytes, uuid, the date and time kinds, nullable, list and map.
public ref partial struct MessagePackWriter
{
    /// <summary>Writes a boolean as <c>c2</c> or <c>c3</c>.</summary>
    /// <param name="value">The value.</param>
    public readonly void WriteBoolean(bool value)
    {
        var span = _output.GetSpan(1);
        span[0] = value ? (byte)0xc3 : (byte)0xc2;
        _output.Advance(1);
    }

    /// <summary>Writes nil (<c>c0</c>), the null of a nullable slot.</summary>
    public readonly void WriteNull()
    {
        var span = _output.GetSpan(1);
        span[0] = 0xc0;
        _output.Advance(1);
    }

    /// <summary>Writes a string as a <c>str</c> in its shortest header.</summary>
    /// <param name="value">The string.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UnpairedSurrogate"/> and nothing written (OT-WIRE-024).</returns>
    public readonly WireReason WriteString(ReadOnlySpan<char> value)
    {
        if (!WireLimits.TryMeasureUtf8(value, out var length))
        {
            return WireReason.UnpairedSurrogate;
        }

        WriteStringCore(value, length);
        return WireReason.None;
    }

    /// <summary>Writes bytes as a <c>bin</c> in its shortest header.</summary>
    /// <param name="value">The bytes.</param>
    public readonly void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteLength(0, 0, 0xc4, 0xc5, 0xc6, value.Length);
        var span = _output.GetSpan(value.Length);
        value.CopyTo(span);
        _output.Advance(value.Length);
    }

    /// <summary>Writes a uuid as <c>fixext 16</c> with code <c>0x11</c> and the 16 bytes in RFC 9562 order.</summary>
    /// <param name="value">The value.</param>
    public readonly void WriteUuid(Guid value)
    {
        var span = _output.GetSpan(18);
        span[0] = 0xd8;
        span[1] = 0x11;
        _ = value.TryWriteBytes(span[2..], bigEndian: true, out _);
        _output.Advance(18);
    }

    /// <summary>
    /// Writes a uri as a <c>str</c> of <see cref="Uri.OriginalString"/>, as it is: never <see cref="Uri.ToString"/>,
    /// <see cref="Uri.AbsoluteUri"/> or another normalized form (OT-WIRE-420, OT-WIRE-422).
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.TooLong"/> or <see cref="WireReason.NonCanonicalText"/> (a relative reference, a space, a non-ASCII character, no authority) and nothing written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public readonly WireReason WriteUri(Uri value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var reason = WireUri.Encode(
            value.OriginalString,
            stackalloc byte[WireUri.STACK_BYTES],
            out var text
        );
        if (reason == WireReason.None)
        {
            WriteText(text);
        }

        return reason;
    }

    /// <summary>Writes a date as the <c>str</c> <c>yyyy-MM-dd</c>.</summary>
    /// <param name="value">The value.</param>
    public readonly void WriteDate(DateOnly value)
    {
        Span<byte> text = stackalloc byte[WireTimes.DateLength];
        var length = WireTimes.FormatDate(value, text);
        WriteText(text[..length]);
    }

    /// <summary>Writes a time of day as the <c>str</c> <c>HH:mm:ss.ffffff</c>.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written (OT-WIRE-415).</returns>
    public readonly WireReason WriteTime(TimeOnly value)
    {
        Span<byte> text = stackalloc byte[WireTimes.TimeLength];
        var reason = WireTimes.FormatTime(value, text, out var length);
        if (reason == WireReason.None)
        {
            WriteText(text[..length]);
        }

        return reason;
    }

    /// <summary>Writes a date and time as the <c>str</c> of its strict RFC 3339 text with its offset.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written (OT-WIRE-415).</returns>
    public readonly WireReason WriteDateTime(DateTimeOffset value)
    {
        Span<byte> text = stackalloc byte[WireTimes.DateTimeMaxLength];
        var reason = WireTimes.FormatDateTime(value, text, out var length);
        if (reason == WireReason.None)
        {
            WriteText(text[..length]);
        }

        return reason;
    }

    /// <summary>
    /// Writes the header of a list (<c>array</c>) in its shortest form and opens one level of nesting. Write exactly
    /// <paramref name="count"/> items, then call <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="count">The number of items.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-600).</returns>
    public WireReason WriteArrayHeader(int count) => WriteContainerHeader(0x90, 0xdc, 0xdd, count);

    /// <summary>
    /// Writes the header of a map (<c>map</c>) in its shortest form and opens one level of nesting. Write exactly
    /// <paramref name="count"/> entries, each a <see cref="WriteMapKey"/> and a value, then call
    /// <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="count">The number of entries.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-600).</returns>
    public WireReason WriteMapHeader(int count) => WriteContainerHeader(0x80, 0xde, 0xdf, count);

    /// <summary>Writes the key of a map entry; keys must be written in ascending order of their UTF-8 bytes (OT-WIRE-511), see <see cref="MapKeyOrder"/>.</summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal with nothing written: <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one.</returns>
    public readonly WireReason WriteMapKey(
        int index,
        ReadOnlySpan<char> previous,
        ReadOnlySpan<char> key
    )
    {
        if (!WireLimits.TryMeasureUtf8(key, out var length))
        {
            return WireReason.UnpairedSurrogate;
        }

        if (index > 0)
        {
            var order = MapKeyOrder.Compare(previous, key);
            if (order == 0)
            {
                return WireReason.DuplicateKey;
            }

            if (order > 0)
            {
                return WireReason.UnsortedKey;
            }
        }

        WriteStringCore(key, length);
        return WireReason.None;
    }

    /// <summary>
    /// Writes the key of an entry of a map whose keys are uuids (OT-WIRE-513) as a uuid is written, <c>fixext 16</c> with
    /// code <c>0x11</c>; keys must be written in strictly ascending order of their 16 bytes, see <see cref="WireUuid.Compare"/>.
    /// </summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal with nothing written: <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one.</returns>
    public readonly WireReason WriteMapUuidKey(int index, Guid previous, Guid key)
    {
        if (index > 0)
        {
            var order = WireUuid.Compare(previous, key);
            if (order == 0)
            {
                return WireReason.DuplicateKey;
            }

            if (order > 0)
            {
                return WireReason.UnsortedKey;
            }
        }

        WriteUuid(key);
        return WireReason.None;
    }

    /// <summary>Closes the list or map that the last unclosed <see cref="WriteArrayHeader"/> or <see cref="WriteMapHeader"/> opened.</summary>
    public void EndContainer()
    {
        if (_depth == 0)
        {
            throw new InvalidOperationException("No list or map is open.");
        }

        _depth--;
    }

    private WireReason WriteContainerHeader(byte fixBase, byte marker16, byte marker32, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_depth >= WireLimits.MAX_DEPTH)
        {
            return WireReason.Depth;
        }

        _depth++;
        WriteLength(fixBase, 16, 0, marker16, marker32, count);
        return WireReason.None;
    }

    private readonly void WriteStringCore(ReadOnlySpan<char> value, int length)
    {
        WriteLength(0xa0, 32, 0xd9, 0xda, 0xdb, length);
        var span = _output.GetSpan(length);
        if (length == value.Length)
        {
            _ = Ascii.FromUtf16(value, span, out _);
        }
        else
        {
            _ = Encoding.UTF8.GetBytes(value, span);
        }

        _output.Advance(length);
    }

    /// <summary>Writes the text of a date or time, which is ASCII, as a <c>str</c>.</summary>
    private readonly void WriteText(scoped ReadOnlySpan<byte> text)
    {
        WriteLength(0xa0, 32, 0xd9, 0xda, 0xdb, text.Length);
        var span = _output.GetSpan(text.Length);
        text.CopyTo(span);
        _output.Advance(text.Length);
    }

    /// <summary>
    /// Writes the shortest header of a <c>str</c>, <c>bin</c>, <c>array</c> or <c>map</c> for a length (OT-WIRE-011):
    /// a fix form below <paramref name="fixCount"/>, the 8 bit form when the family has one, then 16 and 32 bits.
    /// </summary>
    private readonly void WriteLength(
        byte fixBase,
        int fixCount,
        byte marker8,
        byte marker16,
        byte marker32,
        int length
    )
    {
        if (length < fixCount)
        {
            var span = _output.GetSpan(1);
            span[0] = (byte)(fixBase + length);
            _output.Advance(1);
            return;
        }

        if (marker8 != 0 && length <= byte.MaxValue)
        {
            var span = _output.GetSpan(2);
            span[0] = marker8;
            span[1] = (byte)length;
            _output.Advance(2);
            return;
        }

        if (length <= ushort.MaxValue)
        {
            var span = _output.GetSpan(3);
            span[0] = marker16;
            BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)length);
            _output.Advance(3);
            return;
        }

        var wide = _output.GetSpan(5);
        wide[0] = marker32;
        BinaryPrimitives.WriteUInt32BigEndian(wide[1..], (uint)length);
        _output.Advance(5);
    }
}
