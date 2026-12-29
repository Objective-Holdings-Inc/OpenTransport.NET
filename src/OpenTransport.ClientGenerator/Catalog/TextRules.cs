// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// OT-CAT-011: the free text of a catalog (<c>info.title</c>, <c>$schema</c>, and every <c>description</c>,
/// <c>summary</c> and <c>obsolete</c>) is text for people that generators write into comments. It may not hold a
/// character that ends a line, hides text or is not text, and it has a length limit. A line feed is the one line break,
/// and the three fields of one line refuse it too. The generator is never looser than the format.
/// </summary>
internal static class TextRules
{
    /// <summary>The most UTF-16 code units of a <c>description</c> or an <c>obsolete</c> message.</summary>
    public const int MAX_DESCRIPTION_LENGTH = 4096;

    /// <summary>The most UTF-16 code units of a <c>title</c>, a <c>summary</c> and the <c>$schema</c> URI.</summary>
    public const int MAX_TITLE_LENGTH = 256;

    /// <summary>The code points of the general category Cf (format characters) of Unicode 17.0, as inclusive ranges.</summary>
    public static readonly IReadOnlyList<(int First, int Last)> FormatCharacters =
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
    /// Walks a catalog document and checks every free-text field. Returns false when a string holds a surrogate escape with no
    /// partner, which no reader can turn into text: the rest of the document is not read then.
    /// </summary>
    public static bool Check(JsonValue root, List<Finding> findings) => Walk(root, null, findings);

    /// <summary>
    /// The fault of a free text, or null when it conforms; <paramref name="singleLine"/> also refuses a line feed.
    /// <paramref name="allowTab"/> is true for a comment field (OT-CAT-011) and false for a string <c>clientDefault</c>.
    /// </summary>
    public static string? Fault(string text, int maxLength, bool singleLine, bool allowTab = true)
    {
        if (text.Length > maxLength)
        {
            return $"is {text.Length.ToString(CultureInfo.InvariantCulture)} UTF-16 code units long and the limit is {maxLength.ToString(CultureInfo.InvariantCulture)} (OT-CAT-011)";
        }

        var index = 0;
        while (index < text.Length)
        {
            if (
                Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var consumed)
                != OperationStatus.Done
            )
            {
                return $"has a lone surrogate at index {index.ToString(CultureInfo.InvariantCulture)} (OT-CAT-011)";
            }

            if (
                Refusal(rune.Value, singleLine, allowTab) is { } reason
                && !(
                    rune.Value is JoinerContexts.NonJoiner or JoinerContexts.Joiner
                    && JoinerContexts.IsAllowed(text, index)
                )
            )
            {
                return $"has U+{rune.Value.ToString("X4", CultureInfo.InvariantCulture)} at index {index.ToString(CultureInfo.InvariantCulture)}, {reason} (OT-CAT-011)";
            }

            index += consumed;
        }

        return null;
    }

    /// <summary>
    /// Why a code point may not occur in a free text, or null when it may. U+200C and U+200D are refused here as any format
    /// character is: <see cref="Fault"/> lets them stand where <see cref="JoinerContexts"/> allows them.
    /// </summary>
    public static string? Refusal(int codePoint, bool singleLine, bool allowTab = true) =>
        codePoint switch
        {
            0x09 => allowTab ? null : "a control character",
            0x0A => singleLine ? "a line feed in a field of one line" : null,
            < 0x20 or (>= 0x7F and <= 0x9F) => "a control character",
            0x2028 or 0x2029 => "a line or paragraph separator",
            (>= 0xE000 and <= 0xF8FF)
            or (>= 0xF0000 and <= 0xFFFFD)
            or (>= 0x100000 and <= 0x10FFFD) => "a private-use character",
            >= 0xFDD0 and <= 0xFDEF => "a noncharacter",
            _ when (codePoint & 0xFFFE) == 0xFFFE => "a noncharacter",
            _ when IsFormat(codePoint) => "a format character (invisible or bidirectional control)",
            _ => null,
        };

    private static bool IsFormat(int codePoint)
    {
        foreach (var (first, last) in FormatCharacters)
        {
            if (codePoint >= first && codePoint <= last)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Walk(JsonValue value, string? key, List<Finding> findings)
    {
        var readable = true;
        switch (value.Kind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.Properties)
                {
                    readable &= Walk(property.Value, property.Name, findings);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in value.Items)
                {
                    readable &= Walk(item, null, findings);
                }

                break;
            case JsonValueKind.String:
                readable = CheckString(value, key, findings);
                break;
            default:
                break;
        }

        return readable;
    }

    private static bool CheckString(JsonValue value, string? key, List<Finding> findings)
    {
        if (value.LoneSurrogate)
        {
            findings.Add(
                new Finding(
                    "invalid-text",
                    value.Path,
                    "holds a surrogate escape with no partner: a catalog string is well-formed UTF-16 (OT-CAT-011)"
                )
            );
            return false;
        }

        (int Max, bool SingleLine, bool AllowTab)? limit = key switch
        {
            "description" or "obsolete" => (MAX_DESCRIPTION_LENGTH, false, true),
            "summary" => (MAX_TITLE_LENGTH, true, true),
            "title" when value.Path == "/info/title" => (MAX_TITLE_LENGTH, true, true),
            "$schema" when value.Path == "/$schema" => (MAX_TITLE_LENGTH, true, true),
            "clientDefault" => (MAX_TITLE_LENGTH, true, false),
            _ => null,
        };
        if (
            limit is { } rule
            && Fault(value.Text, rule.Max, rule.SingleLine, rule.AllowTab) is { } fault
        )
        {
            findings.Add(new Finding("invalid-text", value.Path, fault));
        }

        return true;
    }
}
