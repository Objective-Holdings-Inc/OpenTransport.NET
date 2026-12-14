// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// A string that a strict reader has accepted: well-formed UTF-8 on MessagePack, or the canonical JSON string text
/// (OT-WIRE-022), still in the input. Nothing is copied or decoded until it is asked for, so reading a string
/// allocates nothing. The value points into the reader's input and lives no longer than it.
/// </summary>
public readonly ref struct WireString
{
    private readonly ReadOnlySpan<byte> _raw;
    private readonly bool _escaped;

    internal WireString(ReadOnlySpan<byte> raw, bool escaped)
    {
        _raw = raw;
        _escaped = escaped;
    }

    /// <summary>Whether the string has no characters.</summary>
    public bool IsEmpty => _raw.IsEmpty;

    /// <summary>The length of the string in UTF-8 bytes, escapes decoded.</summary>
    public int Utf8Length
    {
        get
        {
            if (!_escaped)
            {
                return _raw.Length;
            }

            var length = 0;
            for (var i = 0; i < _raw.Length; length++)
            {
                Next(_raw, ref i);
            }

            return length;
        }
    }

    /// <summary>Gives the UTF-8 bytes in place when the string holds no JSON escape (a MessagePack string never does).</summary>
    /// <param name="utf8">The bytes, which point into the reader's input.</param>
    /// <returns><see langword="false"/> when the text has escapes and must be copied with <see cref="TryCopyTo"/>.</returns>
    public bool TryGetUtf8(out ReadOnlySpan<byte> utf8)
    {
        utf8 = _escaped ? default : _raw;
        return !_escaped;
    }

    /// <summary>Copies the UTF-8 bytes, escapes decoded, to <paramref name="destination"/>.</summary>
    /// <param name="destination">The buffer to fill.</param>
    /// <param name="written">The bytes written; zero when the buffer is too short.</param>
    /// <returns><see langword="false"/> when <paramref name="destination"/> is shorter than <see cref="Utf8Length"/>.</returns>
    public bool TryCopyTo(Span<byte> destination, out int written)
    {
        written = 0;
        if (!_escaped)
        {
            if (destination.Length < _raw.Length)
            {
                return false;
            }

            _raw.CopyTo(destination);
            written = _raw.Length;
            return true;
        }

        var length = Utf8Length;
        if (destination.Length < length)
        {
            return false;
        }

        for (var i = 0; i < _raw.Length; written++)
        {
            destination[written] = Next(_raw, ref i);
        }

        return true;
    }

    /// <summary>Compares two strings by their UTF-8 bytes, which is the order of map keys (OT-WIRE-511).</summary>
    /// <param name="other">The string to compare with.</param>
    /// <returns>A negative number, zero or a positive number as this string sorts before, equal to or after <paramref name="other"/>.</returns>
    public int CompareTo(WireString other)
    {
        if (!_escaped && !other._escaped)
        {
            return _raw.SequenceCompareTo(other._raw);
        }

        int i = 0,
            j = 0;
        while (i < _raw.Length && j < other._raw.Length)
        {
            var difference = Next(_raw, ref i).CompareTo(Next(other._raw, ref j));
            if (difference != 0)
            {
                return difference;
            }
        }

        return (i < _raw.Length).CompareTo(j < other._raw.Length);
    }

    /// <summary>Whether the string, escapes decoded, is exactly these UTF-8 bytes.</summary>
    /// <param name="utf8">The bytes to compare with.</param>
    /// <returns><see langword="true"/> when they are equal.</returns>
    public bool Equals(ReadOnlySpan<byte> utf8)
    {
        if (!_escaped)
        {
            return _raw.SequenceEqual(utf8);
        }

        var j = 0;
        for (var i = 0; i < _raw.Length; j++)
        {
            if (j == utf8.Length || Next(_raw, ref i) != utf8[j])
            {
                return false;
            }
        }

        return j == utf8.Length;
    }

    /// <summary>Makes the .NET string. This is the one allocation a string read can cost.</summary>
    /// <returns>The string.</returns>
    public override string ToString()
    {
        if (!_escaped)
        {
            return Encoding.UTF8.GetString(_raw);
        }

        var length = Utf8Length;
        byte[]? rented = null;
        var decoded =
            length <= 256
                ? stackalloc byte[256]
                : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan();
        try
        {
            _ = TryCopyTo(decoded, out var written);
            return Encoding.UTF8.GetString(decoded[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    /// <summary>
    /// The next decoded byte of canonical JSON string text. The reader has already refused every other escape, so
    /// the escapes here are <c>\"</c>, <c>\\</c>, <c>\b</c>, <c>\t</c>, <c>\n</c>, <c>\f</c>, <c>\r</c> and
    /// <c>\u00xx</c>.
    /// </summary>
    private static byte Next(ReadOnlySpan<byte> raw, ref int index)
    {
        var current = raw[index++];
        if (current != (byte)'\\')
        {
            return current;
        }

        var escape = raw[index++];
        switch (escape)
        {
            case (byte)'b':
                return 0x08;
            case (byte)'t':
                return 0x09;
            case (byte)'n':
                return 0x0a;
            case (byte)'f':
                return 0x0c;
            case (byte)'r':
                return 0x0d;
            case (byte)'u':
                var high = JsonReader.HexValue(raw[index + 2]);
                var low = JsonReader.HexValue(raw[index + 3]);
                index += 4;
                return (byte)((high << 4) | low);
            default:
                return escape;
        }
    }
}
