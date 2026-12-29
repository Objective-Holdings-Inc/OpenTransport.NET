// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// A strict JSON reader over one span: one RFC 8259 text in UTF-8, no byte order mark and no whitespace anywhere
/// outside strings (design lock D16), strings in the canonical form of OT-WIRE-022. Every read either returns
/// <see cref="WireReason.None"/> with the value, or names the one reason the bytes are refused; nothing is
/// converted, defaulted or skipped (OT-WIRE-005). After a refusal the reader must not be used again. A read
/// never throws for malformed input. Numbers are read as the exact bytes of their token, which the
/// <see cref="JsonNumbers"/> parsers judge.
/// </summary>
public ref partial struct JsonReader
{
    private static readonly SearchValues<byte> _stringStops = SearchValues.Create(
        StringStopBytes()
    );

    private readonly ReadOnlySpan<byte> _input;
    private int _position;
    private int _depth;
    private ulong _hasEntries;

    /// <summary>Starts reading at the first byte of <paramref name="input"/>.</summary>
    /// <param name="input">The JSON text of one body.</param>
    public JsonReader(ReadOnlySpan<byte> input)
    {
        _input = input;
        _position = 0;
        _depth = 0;
        _hasEntries = 0;
    }

    /// <summary>The number of bytes consumed.</summary>
    public readonly int Position => _position;

    /// <summary>The number of bytes not yet consumed.</summary>
    public readonly int Remaining => _input.Length - _position;

    /// <summary>
    /// Checks that the text ended with its value. A JSON reader reports any byte after the value, whitespace
    /// included, as <see cref="WireReason.Syntax"/> (open point S1a-2), not as <c>trailing-bytes</c>.
    /// </summary>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Syntax"/>.</returns>
    public readonly WireReason Finish() =>
        _position == _input.Length ? WireReason.None : WireReason.Syntax;

    /// <summary>Reads <c>true</c> or <c>false</c>.</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadBoolean(out bool value)
    {
        value = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var first = _input[_position];
        if (first is not ((byte)'t' or (byte)'f'))
        {
            return OtherToken(first);
        }

        var isTrue = first == (byte)'t';
        var reason = MatchLiteral(isTrue ? "true"u8 : "false"u8);
        if (reason == WireReason.None)
        {
            value = isTrue;
            _position += isTrue ? 4 : 5;
        }

        return reason;
    }

    /// <summary>
    /// Looks at a nullable slot (OT-WIRE-550): consumes <c>null</c> when it is there, and leaves any other token to
    /// be read with the inner kind's reader.
    /// </summary>
    /// <param name="isNull"><see langword="true"/> when the slot held <c>null</c> and it has been consumed.</param>
    /// <returns><see cref="WireReason.None"/>, or the reason the text is refused.</returns>
    public WireReason ReadNullable(out bool isNull)
    {
        isNull = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)'n')
        {
            return WireReason.None;
        }

        var reason = MatchLiteral("null"u8);
        if (reason == WireReason.None)
        {
            isNull = true;
            _position += 4;
        }

        return reason;
    }

    /// <summary>
    /// Reads a number as the exact bytes of its token: every byte of <c>-?[0-9.eE+-]*</c> that follows. The token
    /// is not judged here; hand it to the <see cref="JsonNumbers"/> parser of the slot's kind, which refuses what
    /// RFC 8259 or the kind does not allow.
    /// </summary>
    /// <param name="token">The token when the read succeeds; it points into the input.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadNumber(out ReadOnlySpan<byte> token)
    {
        token = default;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var first = _input[_position];
        if (first != (byte)'-' && first is not (>= (byte)'0' and <= (byte)'9'))
        {
            return OtherToken(first);
        }

        var end = _position + 1;
        while (end < _input.Length && IsNumberByte(_input[end]))
        {
            end++;
        }

        token = _input[_position..end];
        _position = end;
        return WireReason.None;
    }

    /// <summary>Reads a string in the canonical form of OT-WIRE-022: well-formed UTF-8, only the canonical escapes.</summary>
    /// <param name="value">The string when the read succeeds; it points into the input.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadString(out WireString value)
    {
        value = default;
        var reason = ReadStringToken(out var raw, out var escaped, isName: false);
        if (reason == WireReason.None)
        {
            value = new WireString(raw, escaped);
        }

        return reason;
    }

    /// <summary>Reads bytes: a string of padded standard base64 with zero unused bits, nothing else in it (OT-WIRE-403).</summary>
    /// <param name="value">The bytes when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadBytes(out byte[]? value)
    {
        value = null;
        var reason = ReadPlainText(out var text);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (text.Length % 4 != 0)
        {
            return WireReason.NonCanonicalText;
        }

        var decoded = new byte[text.Length / 4 * 3];
        var length = 0;
        for (var i = 0; i < text.Length; i += 4)
        {
            var group = text.Slice(i, 4);
            var isLast = i + 4 == text.Length;
            var a = Base64Value(group[0]);
            var b = Base64Value(group[1]);
            var c = 0;
            var d = 0;
            var bytes = 3;
            if (group[2] == (byte)'=')
            {
                // "xx==": only the last group, and the unused 4 bits of the second character are zero.
                if (!isLast || group[3] != (byte)'=' || (b & 0xf) != 0)
                {
                    return WireReason.NonCanonicalText;
                }

                bytes = 1;
            }
            else
            {
                c = Base64Value(group[2]);
                if (group[3] == (byte)'=')
                {
                    // "xxx=": only the last group, and the unused 2 bits of the third character are zero.
                    if (!isLast || (c & 0x3) != 0)
                    {
                        return WireReason.NonCanonicalText;
                    }

                    bytes = 2;
                }
                else
                {
                    d = Base64Value(group[3]);
                }
            }

            if ((a | b | c | d) < 0)
            {
                return WireReason.NonCanonicalText;
            }

            var bits = (a << 18) | (b << 12) | (c << 6) | d;
            decoded[length++] = (byte)(bits >> 16);
            if (bytes > 1)
            {
                decoded[length++] = (byte)(bits >> 8);
            }

            if (bytes > 2)
            {
                decoded[length++] = (byte)bits;
            }
        }

        value = length == decoded.Length ? decoded : decoded[..length];
        return WireReason.None;
    }

    /// <summary>Reads a uuid: the lowercase RFC 9562 text (OT-WIRE-405).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadUuid(out Guid value)
    {
        value = default;
        var reason = ReadPlainText(out var text);
        return reason == WireReason.None ? WireUuid.Parse(text, out value) : reason;
    }

    /// <summary>
    /// Reads a uri: a string that holds an absolute URI with an authority of at most 8,192 bytes, with no escape in it
    /// (OT-WIRE-420, OT-WIRE-421). The value is built from the text and keeps it: <see cref="Uri.OriginalString"/> is the text read.
    /// </summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused: the first fault of the string, an escape, <see cref="WireReason.TooLong"/> at the closing quote, then the grammar.</returns>
    /// <exception cref="InvalidOperationException">The grammar accepts a text that <see cref="Uri"/> does not hold as written, a defect to report against the specification (OT-WIRE-422).</exception>
    public WireReason ReadUri(out Uri? value)
    {
        value = null;
        var reason = ReadPlainText(out var text);
        return reason == WireReason.None ? WireUri.Parse(text, out value) : reason;
    }

    /// <summary>Reads a date: <c>yyyy-MM-dd</c> (OT-WIRE-412).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadDate(out DateOnly value)
    {
        value = default;
        var reason = ReadPlainText(out var text);
        return reason == WireReason.None ? WireTimes.ParseDate(text, out value) : reason;
    }

    /// <summary>Reads a time of day: <c>HH:mm:ss.ffffff</c> (OT-WIRE-413).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadTime(out TimeOnly value)
    {
        value = default;
        var reason = ReadPlainText(out var text);
        return reason == WireReason.None ? WireTimes.ParseTime(text, out value) : reason;
    }

    /// <summary>Reads a date and time: strict RFC 3339 text with its offset (OT-WIRE-410, OT-WIRE-411).</summary>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadDateTime(out DateTimeOffset value)
    {
        value = default;
        var reason = ReadPlainText(out var text);
        return reason == WireReason.None ? WireTimes.ParseDateTime(text, out value) : reason;
    }

    /// <summary>
    /// Reads the <c>[</c> of a list and opens one level of nesting. When the list has items, read the first, then
    /// call <see cref="ReadArrayNext"/> after every item; an empty list is closed here.
    /// </summary>
    /// <param name="hasItems"><see langword="false"/> when the list is empty and has been closed.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused; <see cref="WireReason.Depth"/> for the 65th level (OT-WIRE-600).</returns>
    public WireReason ReadArrayStart(out bool hasItems) =>
        ReadContainerStart((byte)'[', (byte)']', out hasItems);

    /// <summary>Reads the <c>,</c> or <c>]</c> that follows a list item.</summary>
    /// <param name="hasMore"><see langword="true"/> after a comma; <see langword="false"/> when the list has ended and been closed.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadArrayNext(out bool hasMore) => ReadContainerNext((byte)']', out hasMore);

    /// <summary>
    /// Reads the <c>{</c> of a map and opens one level of nesting. When the map has entries, read the first key
    /// with <see cref="ReadMapKey"/>, then its value, then call <see cref="ReadObjectNext"/> after every entry; an
    /// empty map is closed here.
    /// </summary>
    /// <param name="hasEntries"><see langword="false"/> when the map is empty and has been closed.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused; <see cref="WireReason.Depth"/> for the 65th level (OT-WIRE-600).</returns>
    public WireReason ReadObjectStart(out bool hasEntries) =>
        ReadContainerStart((byte)'{', (byte)'}', out hasEntries);

    /// <summary>Reads the <c>,</c> or <c>}</c> that follows an entry.</summary>
    /// <param name="hasMore"><see langword="true"/> after a comma; <see langword="false"/> when the object has ended and been closed.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    public WireReason ReadObjectNext(out bool hasMore) => ReadContainerNext((byte)'}', out hasMore);

    /// <summary>
    /// Reads the key of a map entry and its <c>:</c>. Keys are strings in ascending order of their UTF-8 bytes
    /// (OT-WIRE-511); the order is judged before the colon.
    /// </summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key when the read succeeds; it points into the input.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one, or another reason for bad text.</returns>
    public WireReason ReadMapKey(int index, WireString previous, out WireString key)
    {
        key = default;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)'"')
        {
            // A key that is not a string is not JSON at all.
            return WireReason.Syntax;
        }

        var reason = ReadString(out var read);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (index > 0)
        {
            var order = previous.CompareTo(read);
            if (order == 0)
            {
                return WireReason.DuplicateKey;
            }

            if (order > 0)
            {
                return WireReason.UnsortedKey;
            }
        }

        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)':')
        {
            return WireReason.Syntax;
        }

        _position++;
        key = read;
        return WireReason.None;
    }

    /// <summary>
    /// Reads the key of an entry of a map whose keys are uuids and its <c>:</c> (OT-WIRE-513). The key is judged as a
    /// uuid is (the canonical lowercase text, no escape), then in strictly ascending order of the 16 bytes
    /// (<see cref="WireUuid.Compare"/>, the order of the texts); the order is judged before the colon.
    /// </summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one, <see cref="WireReason.NonCanonicalText"/> for text that is no canonical uuid, or another reason for bad text.</returns>
    public WireReason ReadMapUuidKey(int index, Guid previous, out Guid key)
    {
        key = default;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)'"')
        {
            // A key that is not a string is not JSON at all.
            return WireReason.Syntax;
        }

        var reason = ReadUuid(out var read);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (index > 0)
        {
            var order = WireUuid.Compare(previous, read);
            if (order == 0)
            {
                return WireReason.DuplicateKey;
            }

            if (order > 0)
            {
                return WireReason.UnsortedKey;
            }
        }

        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)':')
        {
            return WireReason.Syntax;
        }

        _position++;
        key = read;
        return WireReason.None;
    }

    /// <summary>The value of a hex digit of either case, or -1 for any other byte.</summary>
    internal static int HexValue(byte digit) =>
        digit switch
        {
            >= (byte)'0' and <= (byte)'9' => digit - (byte)'0',
            >= (byte)'a' and <= (byte)'f' => digit - (byte)'a' + 10,
            >= (byte)'A' and <= (byte)'F' => digit - (byte)'A' + 10,
            _ => -1,
        };

    private static bool IsNumberByte(byte value) =>
        value is >= (byte)'0' and <= (byte)'9'
        || value is (byte)'.' or (byte)'e' or (byte)'E' or (byte)'+' or (byte)'-';

    private static int Base64Value(byte character) =>
        character switch
        {
            >= (byte)'A' and <= (byte)'Z' => character - (byte)'A',
            >= (byte)'a' and <= (byte)'z' => character - (byte)'a' + 26,
            >= (byte)'0' and <= (byte)'9' => character - (byte)'0' + 52,
            (byte)'+' => 62,
            (byte)'/' => 63,
            _ => -1,
        };

    private static byte[] StringStopBytes()
    {
        var stops = new byte[2 + 32 + 128];
        var count = 0;
        stops[count++] = (byte)'"';
        stops[count++] = (byte)'\\';
        for (var i = 0; i < 0x20; i++)
        {
            stops[count++] = (byte)i;
        }

        for (var i = 0x80; i <= 0xff; i++)
        {
            stops[count++] = (byte)i;
        }

        return stops;
    }

    /// <summary>
    /// The refusal for a token that is not the slot's: nothing to read is <c>under-read</c>; a token that starts a
    /// string, array, object, number, <c>true</c> or <c>false</c> is another type; one that starts <c>null</c> is a null
    /// in a slot that is not nullable; anything else is not JSON. The first byte decides, whatever else is wrong
    /// inside the token (OT-WIRE-007, point P24: <c>tru</c> in an <c>int32</c> slot is <c>wrong-type</c>, not
    /// <c>under-read</c>), in the same order as <see cref="JsonNumbers"/>.
    /// </summary>
    private static WireReason OtherToken(byte first)
    {
        switch (first)
        {
            case (byte)'"':
            case (byte)'[':
            case (byte)'{':
            case (byte)'-':
            case >= (byte)'0' and <= (byte)'9':
            case (byte)'t':
            case (byte)'f':
                return WireReason.WrongType;
            case (byte)'n':
                return WireReason.NullNotAllowed;
            default:
                return WireReason.Syntax;
        }
    }

    /// <summary>Checks that the input holds <paramref name="literal"/> at the position: a prefix that the input ends in is <c>under-read</c>.</summary>
    private readonly WireReason MatchLiteral(ReadOnlySpan<byte> literal)
    {
        var rest = _input[_position..];
        if (rest.StartsWith(literal))
        {
            return WireReason.None;
        }

        return literal.StartsWith(rest) ? WireReason.UnderRead : WireReason.Syntax;
    }

    private WireReason ReadContainerStart(byte open, byte close, out bool hasItems)
    {
        hasItems = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != open)
        {
            return OtherToken(_input[_position]);
        }

        if (_depth >= WireLimits.MAX_DEPTH)
        {
            return WireReason.Depth;
        }

        _position++;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] == close)
        {
            _position++;
            return WireReason.None;
        }

        _depth++;
        hasItems = true;
        return WireReason.None;
    }

    private WireReason ReadContainerNext(byte close, out bool hasMore)
    {
        hasMore = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var next = _input[_position];
        if (next == (byte)',')
        {
            _position++;
            hasMore = true;
            return WireReason.None;
        }

        if (next != close)
        {
            return WireReason.Syntax;
        }

        _position++;
        _depth--;
        return WireReason.None;
    }

    /// <summary>Reads a string that holds a kind's text (bytes, uuid, date and time): an escape in it is never canonical.</summary>
    private WireReason ReadPlainText(out ReadOnlySpan<byte> text)
    {
        text = default;
        var reason = ReadStringToken(out var raw, out var escaped, isName: false);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (escaped)
        {
            return WireReason.NonCanonicalText;
        }

        text = raw;
        return WireReason.None;
    }

    /// <summary>
    /// Scans one string in order, so that the first fault decides: a raw control character is <c>syntax</c>, an
    /// escape the writer would not write is <c>non-canonical-text</c> (a <c>\x</c> that is no JSON escape is
    /// <c>syntax</c>), bytes that are not UTF-8 are <c>invalid-utf8</c>, and a text that ends first is <c>under-read</c>.
    /// A member name (<paramref name="isName"/>) may hold no escape at all: the first well-formed escape of one is
    /// <c>escaped-name</c> (OT-WIRE-023), whatever it decodes to and whatever follows it.
    /// </summary>
    private WireReason ReadStringToken(
        out ReadOnlySpan<byte> raw,
        out bool escaped,
        bool isName,
        bool allowNonCanonicalEscapes = false
    )
    {
        raw = default;
        escaped = false;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)'"')
        {
            return OtherToken(_input[_position]);
        }

        var start = _position + 1;
        var i = start;
        while (true)
        {
            var offset = _input[i..].IndexOfAny(_stringStops);
            if (offset < 0)
            {
                return WireReason.UnderRead;
            }

            i += offset;
            var current = _input[i];
            if (current == (byte)'"')
            {
                break;
            }

            if (current < 0x20)
            {
                return WireReason.Syntax;
            }

            if (current == (byte)'\\')
            {
                var reason = CheckEscape(i, out var length);
                if (isName && reason is WireReason.None or WireReason.NonCanonicalText)
                {
                    return WireReason.EscapedName;
                }

                if (
                    reason != WireReason.None
                    && !(allowNonCanonicalEscapes && reason == WireReason.NonCanonicalText)
                )
                {
                    return reason;
                }

                escaped = true;
                i += length;
                continue;
            }

            var status = System.Text.Rune.DecodeFromUtf8(_input[i..], out _, out var consumed);
            if (status == OperationStatus.NeedMoreData)
            {
                return WireReason.UnderRead;
            }

            if (status != OperationStatus.Done)
            {
                return WireReason.InvalidUtf8;
            }

            i += consumed;
        }

        raw = _input[start..i];
        _position = i + 1;
        return WireReason.None;
    }

    /// <summary>Judges the escape that starts at <paramref name="index"/> against OT-WIRE-022.</summary>
    private readonly WireReason CheckEscape(int index, out int length)
    {
        length = 0;
        if (index + 1 == _input.Length)
        {
            return WireReason.UnderRead;
        }

        switch (_input[index + 1])
        {
            case (byte)'"':
            case (byte)'\\':
            case (byte)'b':
            case (byte)'t':
            case (byte)'n':
            case (byte)'f':
            case (byte)'r':
                length = 2;
                return WireReason.None;
            case (byte)'/':
                length = 2;
                return WireReason.NonCanonicalText;
            case (byte)'u':
                var digits = _input[(index + 2)..];
                for (var k = 0; k < 4; k++)
                {
                    if (k == digits.Length)
                    {
                        return WireReason.UnderRead;
                    }

                    if (HexValue(digits[k]) < 0)
                    {
                        return WireReason.Syntax;
                    }
                }

                length = 6;
                // Canonical: \u00 and two lowercase hex digits, a control character that has no short escape.
                var value = (HexValue(digits[2]) << 4) | HexValue(digits[3]);
                var lowercase = digits[3] is not (>= (byte)'A' and <= (byte)'F');
                if (
                    digits[0] != (byte)'0'
                    || digits[1] != (byte)'0'
                    || digits[2] > (byte)'1'
                    || !lowercase
                    || value is 0x08 or 0x09 or 0x0a or 0x0c or 0x0d
                )
                {
                    return WireReason.NonCanonicalText;
                }

                return WireReason.None;
            default:
                return WireReason.Syntax;
        }
    }
}
