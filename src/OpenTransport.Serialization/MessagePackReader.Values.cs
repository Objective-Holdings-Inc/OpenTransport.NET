// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text.Unicode;

namespace OpenTransport.Serialization;

// The non-numeric kinds: boolean, string, bytes, uuid, the date and time kinds, nullable, list and map.
public ref partial struct MessagePackReader
{
    private const byte FALSE = 0xc2;
    private const byte TRUE = 0xc3;
    private const byte EXT_UUID = 0x11;

    /// <summary>Reads a boolean (<c>c2</c> or <c>c3</c>).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBoolean(out bool value)
    {
        value = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var marker = _input[_position];
        if (marker is not (FALSE or TRUE))
        {
            return OtherToken(marker);
        }

        value = marker == TRUE;
        _position++;
        return WireReason.None;
    }

    /// <summary>
    /// Looks at a nullable slot (OT-WIRE-550): consumes the nil (<c>c0</c>) when it is there, and leaves any other
    /// token to be read with the inner kind's reader.
    /// </summary>
    /// <param name="isNull"><see langword="true"/> when the slot held nil and it has been consumed.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UnderRead"/> when no byte is left.</returns>
    public WireReason ReadNullable(out bool isNull)
    {
        isNull = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] == NIL)
        {
            _position++;
            isNull = true;
        }

        return WireReason.None;
    }

    /// <summary>Reads a string: a <c>str</c> in its shortest header whose payload is well-formed UTF-8 (OT-WIRE-014).</summary>
    /// <param name="value">The string when the read succeeds; it points into the input.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadString(out WireString value)
    {
        value = default;
        var reason = ReadStringPayload(out var payload);
        if (reason == WireReason.None)
        {
            value = new WireString(payload, escaped: false);
        }

        return reason;
    }

    /// <summary>Reads bytes: a <c>bin</c> in its shortest header.</summary>
    /// <param name="value">The bytes when the read succeeds; they point into the input.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadBytes(out ReadOnlySpan<byte> value)
    {
        value = default;
        var reason = ReadLength(
            0,
            0,
            marker8: 0xc4,
            marker16: 0xc5,
            marker32: 0xc6,
            out var length
        );
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (length > (uint)Remaining)
        {
            return WireReason.UnderRead;
        }

        value = _input.Slice(_position, (int)length);
        _position += (int)length;
        return WireReason.None;
    }

    /// <summary>Reads a uuid (<c>fixext 16</c>, code <c>0x11</c>, 16 bytes in RFC 9562 order).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadUuid(out Guid value)
    {
        value = default;
        var reason = ReadFixext(FIXEXT16, EXT_UUID, out var payload);
        if (reason == WireReason.None)
        {
            value = new Guid(payload, bigEndian: true);
        }

        return reason;
    }

    /// <summary>
    /// Reads a uri: a <c>str</c> in its shortest header that holds an absolute URI with an authority of at most 8,192 bytes
    /// (OT-WIRE-420, OT-WIRE-421). The value is built from the text and keeps it: <see cref="Uri.OriginalString"/> is the text read.
    /// </summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused: the <c>str</c> reasons, <see cref="WireReason.TooLong"/> on the declared length, then <see cref="WireReason.NonCanonicalText"/>.</returns>
    /// <exception cref="InvalidOperationException">The grammar accepts a text that <see cref="Uri"/> does not hold as written, a defect to report against the specification (OT-WIRE-422).</exception>
    public WireReason ReadUri(out Uri? value)
    {
        value = null;
        var reason = ReadStringPayload(out var payload, WireUri.MAX_BYTES);
        return reason == WireReason.None ? WireUri.Parse(payload, out value) : reason;
    }

    /// <summary>Reads a date: a <c>str</c> holding <c>yyyy-MM-dd</c> (OT-WIRE-412, OT-WIRE-414).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadDate(out DateOnly value)
    {
        value = default;
        var reason = ReadStringPayload(out var payload);
        return reason == WireReason.None ? WireTimes.ParseDate(payload, out value) : reason;
    }

    /// <summary>Reads a time of day: a <c>str</c> holding <c>HH:mm:ss.ffffff</c> (OT-WIRE-413, OT-WIRE-414).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadTime(out TimeOnly value)
    {
        value = default;
        var reason = ReadStringPayload(out var payload);
        return reason == WireReason.None ? WireTimes.ParseTime(payload, out value) : reason;
    }

    /// <summary>Reads a date and time: a <c>str</c> holding the strict RFC 3339 text with its offset (OT-WIRE-410, OT-WIRE-411, OT-WIRE-414).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadDateTime(out DateTimeOffset value)
    {
        value = default;
        var reason = ReadStringPayload(out var payload);
        return reason == WireReason.None ? WireTimes.ParseDateTime(payload, out value) : reason;
    }

    /// <summary>
    /// Reads the header of a list (<c>array</c>) in its shortest form and opens one level of nesting. Read exactly
    /// <paramref name="count"/> items, then call <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="count">The number of items; every item needs at least one byte, so it never exceeds the bytes left (OT-WIRE-601).</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused; <see cref="WireReason.Depth"/> for the 65th level (OT-WIRE-600).</returns>
    public WireReason ReadArrayHeader(out int count) =>
        ReadContainerHeader(0x90, 16, marker16: 0xdc, marker32: 0xdd, 1, out count);

    /// <summary>
    /// Reads the header of a map (<c>map</c>) in its shortest form and opens one level of nesting. Read exactly
    /// <paramref name="count"/> entries, each a key (<see cref="ReadMapKey"/>) and a value, then call
    /// <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="count">The number of entries; every entry needs at least two bytes, so twice it never exceeds the bytes left (OT-WIRE-601).</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused; <see cref="WireReason.Depth"/> for the 65th level (OT-WIRE-600).</returns>
    public WireReason ReadMapHeader(out int count) =>
        ReadContainerHeader(0x80, 16, marker16: 0xde, marker32: 0xdf, 2, out count);

    /// <summary>Reads the key of a map entry: a <c>str</c>, in ascending order of the keys' UTF-8 bytes (OT-WIRE-511).</summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key when the read succeeds; it points into the input.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one, or another reason for a bad string.</returns>
    public WireReason ReadMapKey(int index, WireString previous, out WireString key)
    {
        var reason = ReadString(out key);
        if (reason != WireReason.None || index == 0)
        {
            return reason;
        }

        var order = previous.CompareTo(key);
        if (order == 0)
        {
            reason = WireReason.DuplicateKey;
        }
        else if (order > 0)
        {
            reason = WireReason.UnsortedKey;
        }

        if (reason != WireReason.None)
        {
            key = default;
        }

        return reason;
    }

    /// <summary>
    /// Reads the key of an entry of a map whose keys are uuids (OT-WIRE-513): a <c>fixext 16</c> with code <c>0x11</c>,
    /// judged as a uuid is, then in strictly ascending order of the 16 bytes (<see cref="WireUuid.Compare"/>).
    /// </summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one, or the reason a uuid is refused (<see cref="WireReason.WrongType"/>, <see cref="WireReason.NullNotAllowed"/>, <see cref="WireReason.ExtMismatch"/>, <see cref="WireReason.Length"/>, <see cref="WireReason.UnderRead"/>).</returns>
    public WireReason ReadMapUuidKey(int index, Guid previous, out Guid key)
    {
        var reason = ReadUuid(out key);
        if (reason != WireReason.None || index == 0)
        {
            return reason;
        }

        var order = WireUuid.Compare(previous, key);
        if (order == 0)
        {
            reason = WireReason.DuplicateKey;
        }
        else if (order > 0)
        {
            reason = WireReason.UnsortedKey;
        }

        if (reason != WireReason.None)
        {
            key = default;
        }

        return reason;
    }

    /// <summary>Closes the list or map that the last unclosed <see cref="ReadArrayHeader"/> or <see cref="ReadMapHeader"/> opened.</summary>
    public void EndContainer()
    {
        if (_depth == 0)
        {
            throw new InvalidOperationException("No list or map is open.");
        }

        _depth--;
    }

    /// <summary>
    /// Reads the header and the payload of a <c>str</c>. A payload longer than <paramref name="maxLength"/> is
    /// <see cref="WireReason.TooLong"/> on the declared length, after the header checks and before a payload byte is read.
    /// </summary>
    private WireReason ReadStringPayload(
        out ReadOnlySpan<byte> payload,
        int maxLength = int.MaxValue
    )
    {
        payload = default;
        var reason = ReadLength(
            0xa0,
            32,
            marker8: 0xd9,
            marker16: 0xda,
            marker32: 0xdb,
            out var length
        );
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (length > (uint)Remaining)
        {
            return WireReason.UnderRead;
        }

        if (length > (uint)maxLength)
        {
            return WireReason.TooLong;
        }

        var text = _input.Slice(_position, (int)length);
        if (!Utf8.IsValid(text))
        {
            return WireReason.InvalidUtf8;
        }

        payload = text;
        _position += (int)length;
        return WireReason.None;
    }

    private WireReason ReadContainerHeader(
        byte fixBase,
        int fixCount,
        byte marker16,
        byte marker32,
        int bytesPerItem,
        out int count
    )
    {
        count = 0;
        var reason = ReadLength(fixBase, fixCount, 0, marker16, marker32, out var length);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (length > (uint)Remaining / (uint)bytesPerItem)
        {
            return WireReason.UnderRead;
        }

        if (_depth >= WireLimits.MAX_DEPTH)
        {
            return WireReason.Depth;
        }

        _depth++;
        count = (int)length;
        return WireReason.None;
    }

    /// <summary>
    /// Reads the header of a <c>str</c>, <c>bin</c>, <c>array</c> or <c>map</c> and the length it declares. The
    /// shortest header that holds the length is the only one accepted (OT-WIRE-011): a fix form for
    /// <paramref name="fixCount"/> lengths from 0, then the 8, 16 and 32 bit forms (a family without an 8 bit form
    /// has marker8 0).
    /// </summary>
    private WireReason ReadLength(
        byte fixBase,
        int fixCount,
        byte marker8,
        byte marker16,
        byte marker32,
        out uint length
    )
    {
        length = 0;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var rest = _input[_position..];
        var marker = rest[0];
        if (fixCount > 0 && marker >= fixBase && marker < fixBase + fixCount)
        {
            length = (uint)(marker - fixBase);
            _position++;
            return WireReason.None;
        }

        int headerLength;
        uint shortest;
        if (marker8 != 0 && marker == marker8)
        {
            headerLength = 2;
            shortest = (uint)fixCount;
        }
        else if (marker == marker16)
        {
            headerLength = 3;
            shortest = marker8 != 0 ? 256u : (uint)fixCount;
        }
        else if (marker == marker32)
        {
            headerLength = 5;
            shortest = 65536;
        }
        else
        {
            return OtherToken(marker);
        }

        if (rest.Length < headerLength)
        {
            return WireReason.UnderRead;
        }

        var declared = headerLength switch
        {
            2 => rest[1],
            3 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(rest[1..]),
            _ => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(rest[1..]),
        };
        if (declared < shortest)
        {
            return WireReason.NonShortest;
        }

        length = declared;
        _position += headerLength;
        return WireReason.None;
    }
}
