// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The text of the <c>uuid</c> kind (OT-WIRE-405): RFC 9562 text in lowercase, 8, 4, 4, 4 and 12 hex digits joined
/// by hyphens. It is the JSON form and the form in URL paths and query strings. The MessagePack form is the 16
/// bytes in RFC 9562 order inside <c>fixext 16</c> with code <c>0x11</c>; <see cref="Guid"/> is converted with
/// <c>bigEndian: true</c> in both directions, never with <c>ToByteArray</c>.
/// </summary>
public static class WireUuid
{
    /// <summary>The length of the text, in bytes.</summary>
    public const int TextLength = 36;

    /// <summary>Writes the lowercase canonical text of a uuid.</summary>
    /// <param name="value">The uuid.</param>
    /// <param name="destination">At least <see cref="TextLength"/> bytes.</param>
    /// <returns>The bytes written, always <see cref="TextLength"/>.</returns>
    public static int Format(Guid value, Span<byte> destination)
    {
        if (destination.Length < TextLength)
        {
            throw new ArgumentException(
                $"The destination must hold at least {TextLength} bytes.",
                nameof(destination)
            );
        }

        Span<byte> bytes = stackalloc byte[16];
        _ = value.TryWriteBytes(bytes, bigEndian: true, out _);
        var position = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i is 4 or 6 or 8 or 10)
            {
                destination[position++] = (byte)'-';
            }

            destination[position++] = LowercaseDigits[bytes[i] >> 4];
            destination[position++] = LowercaseDigits[bytes[i] & 0xf];
        }

        return TextLength;
    }

    /// <summary>Reads a uuid from the exact bytes of its text.</summary>
    /// <param name="text">The text; uppercase digits, braces, a missing hyphen, a <c>urn:uuid:</c> prefix and every other spelling are refused.</param>
    /// <param name="value">The value when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.NonCanonicalText"/>.</returns>
    public static WireReason Parse(ReadOnlySpan<byte> text, out Guid value)
    {
        value = default;
        if (text.Length != TextLength)
        {
            return WireReason.NonCanonicalText;
        }

        Span<byte> bytes = stackalloc byte[16];
        var position = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i is 4 or 6 or 8 or 10)
            {
                if (text[position++] != (byte)'-')
                {
                    return WireReason.NonCanonicalText;
                }
            }

            var high = HexValues[text[position++]];
            var low = HexValues[text[position++]];
            if ((high | low) > 0xf)
            {
                return WireReason.NonCanonicalText;
            }

            bytes[i] = (byte)((high << 4) | low);
        }

        value = new Guid(bytes, bigEndian: true);
        return WireReason.None;
    }

    /// <summary>
    /// Compares two uuids by their 16 bytes in RFC 9562 order, unsigned from the first byte: the order of the keys of a
    /// map with uuid keys (OT-WIRE-513), which is also the order of their canonical texts. The rule is the bytes, so it
    /// does not lean on how <see cref="Guid.CompareTo(Guid)"/> compares the fields of a <see cref="Guid"/>.
    /// </summary>
    /// <param name="left">The first uuid.</param>
    /// <param name="right">The second uuid.</param>
    /// <returns>Negative when <paramref name="left"/> sorts first, zero when they are equal, positive when <paramref name="right"/> sorts first.</returns>
    public static int Compare(Guid left, Guid right)
    {
        Span<byte> first = stackalloc byte[16];
        Span<byte> second = stackalloc byte[16];
        _ = left.TryWriteBytes(first, bigEndian: true, out _);
        _ = right.TryWriteBytes(second, bigEndian: true, out _);
        return first.SequenceCompareTo(second);
    }

    private static ReadOnlySpan<byte> LowercaseDigits => "0123456789abcdef"u8;

    /// <summary>The value of each byte as a lowercase hex digit; 255 for every byte that is not one (uppercase included).</summary>
    private static ReadOnlySpan<byte> HexValues =>
        [
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            0,
            1,
            2,
            3,
            4,
            5,
            6,
            7,
            8,
            9,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            10,
            11,
            12,
            13,
            14,
            15,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
            255,
        ];
}
