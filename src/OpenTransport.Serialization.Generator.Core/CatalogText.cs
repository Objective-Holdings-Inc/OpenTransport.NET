// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Globalization;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// OT-CAT-011: the free text of a catalog (<c>info.title</c> and every <c>description</c>) is text for people that generators
/// write into comments. It may not hold a character that ends a line, hides text or is not text, and it has a length limit. A
/// line feed is the one line break, and a title refuses it too. The writer is never looser than the format; the reader of the
/// C# contract-type generator holds the same rule, and a test fails when they differ.
/// </summary>
internal static class CatalogText
{
    /// <summary>The most UTF-16 code units of a <c>description</c>.</summary>
    internal const int MAX_DESCRIPTION_LENGTH = 4096;

    /// <summary>The most UTF-16 code units of a <c>title</c>.</summary>
    internal const int MAX_TITLE_LENGTH = 256;

    /// <summary>The code points of the general category Cf (format characters) of Unicode 17.0, as inclusive ranges.</summary>
    private static readonly (int First, int Last)[] _formatCharacters =
    [
        (0x00AD, 0x00AD),
        (0x0600, 0x0605),
        (0x061C, 0x061C),
        (0x06DD, 0x06DD),
        (0x070F, 0x070F),
        (0x0890, 0x0891),
        (0x08E2, 0x08E2),
        (0x180E, 0x180E),
        (0x200B, 0x200F),
        (0x202A, 0x202E),
        (0x2060, 0x2064),
        (0x2066, 0x206F),
        (0xFEFF, 0xFEFF),
        (0xFFF9, 0xFFFB),
        (0x110BD, 0x110BD),
        (0x110CD, 0x110CD),
        (0x13430, 0x1343F),
        (0x1BCA0, 0x1BCA3),
        (0x1D173, 0x1D17A),
        (0xE0001, 0xE0001),
        (0xE0020, 0xE007F),
    ];

    /// <summary>
    /// The fault of a free text, or <see langword="null"/> when it conforms; <paramref name="singleLine"/> also refuses a
    /// line feed. <paramref name="allowTab"/> is true for a comment field (OT-CAT-011) and false for a string
    /// <c>clientDefault</c>, which refuses every control character.
    /// </summary>
    internal static string? Fault(string text, int maxLength, bool singleLine, bool allowTab = true)
    {
        if (text.Length > maxLength)
        {
            return "is "
                + text.Length.ToString(CultureInfo.InvariantCulture)
                + " UTF-16 code units long and the limit is "
                + maxLength.ToString(CultureInfo.InvariantCulture)
                + " (OT-CAT-011)";
        }

        var index = 0;
        while (index < text.Length)
        {
            int codePoint;
            var consumed = 1;
            var unit = text[index];
            if (
                char.IsHighSurrogate(unit)
                && index + 1 < text.Length
                && char.IsLowSurrogate(text[index + 1])
            )
            {
                codePoint = char.ConvertToUtf32(unit, text[index + 1]);
                consumed = 2;
            }
            else if (char.IsSurrogate(unit))
            {
                return "has a lone surrogate at index "
                    + index.ToString(CultureInfo.InvariantCulture)
                    + " (OT-CAT-011)";
            }
            else
            {
                codePoint = unit;
            }

            if (Refusal(codePoint, singleLine, allowTab) is { } reason)
            {
                return "has U+"
                    + codePoint.ToString("X4", CultureInfo.InvariantCulture)
                    + " at index "
                    + index.ToString(CultureInfo.InvariantCulture)
                    + ", "
                    + reason
                    + " (OT-CAT-011)";
            }

            index += consumed;
        }

        return null;
    }

    private static string? Refusal(int codePoint, bool singleLine, bool allowTab)
    {
        if (codePoint == 0x09)
        {
            return allowTab ? null : "a control character";
        }

        if (codePoint == 0x0A)
        {
            return singleLine ? "a line feed in a field of one line" : null;
        }

        if (codePoint < 0x20 || (codePoint >= 0x7F && codePoint <= 0x9F))
        {
            return "a control character";
        }

        if (codePoint == 0x2028 || codePoint == 0x2029)
        {
            return "a line or paragraph separator";
        }

        if (
            (codePoint >= 0xE000 && codePoint <= 0xF8FF)
            || (codePoint >= 0xF0000 && codePoint <= 0xFFFFD)
            || (codePoint >= 0x100000 && codePoint <= 0x10FFFD)
        )
        {
            return "a private-use character";
        }

        if ((codePoint >= 0xFDD0 && codePoint <= 0xFDEF) || (codePoint & 0xFFFE) == 0xFFFE)
        {
            return "a noncharacter";
        }

        foreach (var (first, last) in _formatCharacters)
        {
            if (codePoint >= first && codePoint <= last)
            {
                return "a format character (invisible or bidirectional control)";
            }
        }

        return null;
    }
}
