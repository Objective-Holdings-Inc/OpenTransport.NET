// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// A strict JSON writer. It writes the one text of each value (no whitespace, strings per OT-WIRE-022, padded
/// base64, lowercase uuids, the date and time texts of <see cref="WireTimes"/>) and refuses a value outside the
/// kind instead of replacing it (OT-WIRE-006): a refusal writes nothing. The writer places the commas and colons;
/// the caller writes the values in order. A number is written from the canonical text that a
/// <see cref="JsonNumbers"/> formatter made.
/// </summary>
public ref partial struct JsonWriter
{
    private const int STRING_CHUNK = 256;
    private const int BYTES_CHUNK = 3072;

    private static readonly SearchValues<char> _plainAscii = SearchValues.Create(
        PlainAsciiCharacters()
    );

    private readonly IBufferWriter<byte> _output;
    private int _depth;
    private ulong _hasItems;
    private bool _afterKey;

    /// <summary>Starts writing into <paramref name="output"/>.</summary>
    /// <param name="output">The buffer the bytes go to.</param>
    public JsonWriter(IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _depth = 0;
        _hasItems = 0;
        _afterKey = false;
    }

    /// <summary>Writes <c>true</c> or <c>false</c>.</summary>
    /// <param name="value">The value.</param>
    public void WriteBoolean(bool value)
    {
        var text = value ? "true"u8 : "false"u8;
        BeginValue();
        text.CopyTo(_output.GetSpan(text.Length));
        _output.Advance(text.Length);
    }

    /// <summary>Writes <c>null</c>, the null of a nullable slot.</summary>
    public void WriteNull()
    {
        BeginValue();
        "null"u8.CopyTo(_output.GetSpan(4));
        _output.Advance(4);
    }

    /// <summary>Writes a number from its canonical text, which a <see cref="JsonNumbers"/> formatter made.</summary>
    /// <param name="text">The text: a minus sign or a digit, then only digits, <c>.</c>, <c>e</c>, <c>E</c>, <c>+</c> and <c>-</c>.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Syntax"/> and nothing written for a text that is no number token.</returns>
    public WireReason WriteNumber(scoped ReadOnlySpan<byte> text)
    {
        if (
            text.IsEmpty || (text[0] != (byte)'-' && text[0] is not (>= (byte)'0' and <= (byte)'9'))
        )
        {
            return WireReason.Syntax;
        }

        foreach (var value in text)
        {
            if (
                value
                is not (
                    >= (byte)'0'
                    and <= (byte)'9'
                    or (byte)'.'
                    or (byte)'e'
                    or (byte)'E'
                    or (byte)'+'
                    or (byte)'-'
                )
            )
            {
                return WireReason.Syntax;
            }
        }

        WriteNumberToken(text);
        return WireReason.None;
    }

    /// <summary>Writes the text of a number that a <see cref="JsonNumbers"/> formatter made; the formatters write only the bytes of a number token.</summary>
    private void WriteNumberToken(scoped ReadOnlySpan<byte> text)
    {
        BeginValue();
        text.CopyTo(_output.GetSpan(text.Length));
        _output.Advance(text.Length);
    }

    /// <summary>Writes a string with the canonical escapes of OT-WIRE-022.</summary>
    /// <param name="value">The string.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UnpairedSurrogate"/> and nothing written (OT-WIRE-024).</returns>
    public WireReason WriteString(ReadOnlySpan<char> value)
    {
        if (!WireLimits.TryMeasureUtf8(value, out _))
        {
            return WireReason.UnpairedSurrogate;
        }

        BeginValue();
        WriteStringCore(value);
        return WireReason.None;
    }

    /// <summary>Writes bytes as a string of padded standard base64 (OT-WIRE-403).</summary>
    /// <param name="value">The bytes.</param>
    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        BeginValue();
        _output.GetSpan(1)[0] = (byte)'"';
        _output.Advance(1);
        do
        {
            var take = Math.Min(value.Length, BYTES_CHUNK);
            var isLast = take == value.Length;
            var span = _output.GetSpan(Base64.GetMaxEncodedToUtf8Length(take));
            _ = Base64.EncodeToUtf8(value[..take], span, out _, out var written, isLast);
            _output.Advance(written);
            value = value[take..];
        } while (!value.IsEmpty);

        _output.GetSpan(1)[0] = (byte)'"';
        _output.Advance(1);
    }

    /// <summary>Writes a uuid as lowercase RFC 9562 text in a string.</summary>
    /// <param name="value">The value.</param>
    public void WriteUuid(Guid value)
    {
        BeginValue();
        var span = _output.GetSpan(WireUuid.TextLength + 2);
        span[0] = (byte)'"';
        _ = WireUuid.Format(value, span[1..]);
        span[WireUuid.TextLength + 1] = (byte)'"';
        _output.Advance(WireUuid.TextLength + 2);
    }

    /// <summary>
    /// Writes a uri as a string of <see cref="Uri.OriginalString"/>, as it is: never <see cref="Uri.ToString"/>,
    /// <see cref="Uri.AbsoluteUri"/> or another normalized form (OT-WIRE-420, OT-WIRE-422).
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.TooLong"/> or <see cref="WireReason.NonCanonicalText"/> (a relative reference, a space, a non-ASCII character, no authority) and nothing written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public WireReason WriteUri(Uri value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var reason = WireUri.Encode(
            value.OriginalString,
            stackalloc byte[WireUri.STACK_BYTES],
            out var text
        );
        if (reason == WireReason.None)
        {
            WriteQuoted(text);
        }

        return reason;
    }

    /// <summary>Writes a date as the string <c>yyyy-MM-dd</c>.</summary>
    /// <param name="value">The value.</param>
    public void WriteDate(DateOnly value)
    {
        Span<byte> text = stackalloc byte[WireTimes.DateLength];
        var length = WireTimes.FormatDate(value, text);
        WriteQuoted(text[..length]);
    }

    /// <summary>Writes a time of day as the string <c>HH:mm:ss.ffffff</c>.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written (OT-WIRE-415).</returns>
    public WireReason WriteTime(TimeOnly value)
    {
        Span<byte> text = stackalloc byte[WireTimes.TimeLength];
        var reason = WireTimes.FormatTime(value, text, out var length);
        if (reason == WireReason.None)
        {
            WriteQuoted(text[..length]);
        }

        return reason;
    }

    /// <summary>Writes a date and time as the string of its strict RFC 3339 text with its offset.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.SubMicrosecond"/> and nothing written (OT-WIRE-415).</returns>
    public WireReason WriteDateTime(DateTimeOffset value)
    {
        Span<byte> text = stackalloc byte[WireTimes.DateTimeMaxLength];
        var reason = WireTimes.FormatDateTime(value, text, out var length);
        if (reason == WireReason.None)
        {
            WriteQuoted(text[..length]);
        }

        return reason;
    }

    /// <summary>Writes the <c>[</c> of a list and opens one level of nesting; close it with <see cref="WriteArrayEnd"/>.</summary>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-600).</returns>
    public WireReason WriteArrayStart() => WriteContainerStart((byte)'[');

    /// <summary>Writes the <c>]</c> that closes the list opened last.</summary>
    public void WriteArrayEnd() => WriteContainerEnd((byte)']');

    /// <summary>Writes the <c>{</c> of a map and opens one level of nesting; close it with <see cref="WriteObjectEnd"/>.</summary>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-600).</returns>
    public WireReason WriteObjectStart() => WriteContainerStart((byte)'{');

    /// <summary>Writes the <c>}</c> that closes the map opened last.</summary>
    public void WriteObjectEnd() => WriteContainerEnd((byte)'}');

    /// <summary>Writes the key of a map entry and its <c>:</c>; the value follows. Keys must be written in ascending order of their UTF-8 bytes (OT-WIRE-511), see <see cref="MapKeyOrder"/>.</summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal with nothing written: <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one.</returns>
    public WireReason WriteMapKey(int index, ReadOnlySpan<char> previous, ReadOnlySpan<char> key)
    {
        if (!WireLimits.TryMeasureUtf8(key, out _))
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

        BeginValue();
        WriteStringCore(key);
        _output.GetSpan(1)[0] = (byte)':';
        _output.Advance(1);
        _afterKey = true;
        return WireReason.None;
    }

    /// <summary>
    /// Writes the key of an entry of a map whose keys are uuids and its <c>:</c> (OT-WIRE-513) as the canonical lowercase
    /// text of a uuid; the value follows. Keys must be written in strictly ascending order of their 16 bytes, see
    /// <see cref="WireUuid.Compare"/>.
    /// </summary>
    /// <param name="index">The 0-based position of the entry in the map.</param>
    /// <param name="previous">The key of entry <paramref name="index"/> - 1; ignored for the first entry.</param>
    /// <param name="key">The key.</param>
    /// <returns><see cref="WireReason.None"/>, or the refusal with nothing written: <see cref="WireReason.DuplicateKey"/> for a key equal to the previous one, <see cref="WireReason.UnsortedKey"/> for a lower one.</returns>
    public WireReason WriteMapUuidKey(int index, Guid previous, Guid key)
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

        BeginValue();
        var span = _output.GetSpan(WireUuid.TextLength + 3);
        span[0] = (byte)'"';
        _ = WireUuid.Format(key, span[1..]);
        span[WireUuid.TextLength + 1] = (byte)'"';
        span[WireUuid.TextLength + 2] = (byte)':';
        _output.Advance(WireUuid.TextLength + 3);
        _afterKey = true;
        return WireReason.None;
    }

    private static char[] PlainAsciiCharacters()
    {
        var plain = new char[0x80 - 0x20 - 2];
        var count = 0;
        for (var c = (char)0x20; c < 0x80; c++)
        {
            if (c is not ('"' or '\\'))
            {
                plain[count++] = c;
            }
        }

        return plain;
    }

    private static byte HexDigit(int nibble) =>
        (byte)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10);

    /// <summary>Places the comma that separates this value (or key) from the one before it in its container.</summary>
    private void BeginValue()
    {
        if (_afterKey)
        {
            _afterKey = false;
            return;
        }

        if (_depth == 0)
        {
            return;
        }

        var bit = 1UL << (_depth - 1);
        if ((_hasItems & bit) == 0)
        {
            _hasItems |= bit;
            return;
        }

        _output.GetSpan(1)[0] = (byte)',';
        _output.Advance(1);
    }

    private WireReason WriteContainerStart(byte open)
    {
        if (_depth >= WireLimits.MAX_DEPTH)
        {
            return WireReason.Depth;
        }

        BeginValue();
        _output.GetSpan(1)[0] = open;
        _output.Advance(1);
        _depth++;
        _hasItems &= ~(1UL << (_depth - 1));
        return WireReason.None;
    }

    private void WriteContainerEnd(byte close)
    {
        if (_depth == 0)
        {
            throw new InvalidOperationException("No list or map is open.");
        }

        _depth--;
        _output.GetSpan(1)[0] = close;
        _output.Advance(1);
    }

    /// <summary>Writes the text of a date or time, which is ASCII and needs no escape, in quotes.</summary>
    private void WriteQuoted(scoped ReadOnlySpan<byte> text)
    {
        BeginValue();
        var span = _output.GetSpan(text.Length + 2);
        span[0] = (byte)'"';
        text.CopyTo(span[1..]);
        span[text.Length + 1] = (byte)'"';
        _output.Advance(text.Length + 2);
    }

    /// <summary>Writes a well-formed string in chunks, so that a long string never asks the buffer for its worst-case size at once.</summary>
    private readonly void WriteStringCore(ReadOnlySpan<char> value)
    {
        var first = true;
        do
        {
            var take = Math.Min(value.Length, STRING_CHUNK);
            if (take < value.Length && char.IsHighSurrogate(value[take - 1]))
            {
                take--;
            }

            var span = _output.GetSpan((take * 6) + 2);
            var written = 0;
            if (first)
            {
                span[written++] = (byte)'"';
                first = false;
            }

            written += EncodeChunk(value[..take], span[written..]);
            value = value[take..];
            if (value.IsEmpty)
            {
                span[written++] = (byte)'"';
            }

            _output.Advance(written);
        } while (!value.IsEmpty);
    }

    private static int EncodeChunk(ReadOnlySpan<char> chunk, Span<byte> destination)
    {
        var written = 0;
        while (!chunk.IsEmpty)
        {
            var run = chunk.IndexOfAnyExcept(_plainAscii);
            if (run != 0)
            {
                var plain = run < 0 ? chunk.Length : run;
                _ = Ascii.FromUtf16(chunk[..plain], destination[written..], out var copied);
                written += copied;
                chunk = chunk[plain..];
                continue;
            }

            var c = chunk[0];
            chunk = chunk[1..];
            if (c < 0x80)
            {
                written += EncodeAsciiSpecial(c, destination[written..]);
            }
            else if (c < 0x800)
            {
                destination[written++] = (byte)(0xc0 | (c >> 6));
                destination[written++] = (byte)(0x80 | (c & 0x3f));
            }
            else if (char.IsHighSurrogate(c))
            {
                var codePoint = char.ConvertToUtf32(c, chunk[0]);
                chunk = chunk[1..];
                destination[written++] = (byte)(0xf0 | (codePoint >> 18));
                destination[written++] = (byte)(0x80 | ((codePoint >> 12) & 0x3f));
                destination[written++] = (byte)(0x80 | ((codePoint >> 6) & 0x3f));
                destination[written++] = (byte)(0x80 | (codePoint & 0x3f));
            }
            else
            {
                destination[written++] = (byte)(0xe0 | (c >> 12));
                destination[written++] = (byte)(0x80 | ((c >> 6) & 0x3f));
                destination[written++] = (byte)(0x80 | (c & 0x3f));
            }
        }

        return written;
    }

    /// <summary>The escape of a quote, a backslash or a control character; every other ASCII character is written raw (DEL and the solidus included).</summary>
    private static int EncodeAsciiSpecial(char c, Span<byte> destination)
    {
        destination[0] = (byte)'\\';
        switch (c)
        {
            case '"':
            case '\\':
                destination[1] = (byte)c;
                return 2;
            case '\b':
                destination[1] = (byte)'b';
                return 2;
            case '\t':
                destination[1] = (byte)'t';
                return 2;
            case '\n':
                destination[1] = (byte)'n';
                return 2;
            case '\f':
                destination[1] = (byte)'f';
                return 2;
            case '\r':
                destination[1] = (byte)'r';
                return 2;
            default:
                destination[1] = (byte)'u';
                destination[2] = (byte)'0';
                destination[3] = (byte)'0';
                destination[4] = HexDigit(c >> 4);
                destination[5] = HexDigit(c & 0xf);
                return 6;
        }
    }
}
