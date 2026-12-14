// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The one place that writes catalog free text (a description, an obsolete message, a title) into a documentation comment and
/// renders it for a terminal. The catalog reader has already refused every character that could hide or fake text (OT-CAT-011,
/// <c>Catalog/TextRules.cs</c>); this writer does not rely on it: every C# line terminator starts a new <c>///</c> line, and
/// <c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> are escaped, so the text cannot leave its comment.
/// </summary>
internal static class FreeText
{
    /// <summary>The text as the lines of a documentation comment, split at every C# line terminator.</summary>
    public static IReadOnlyList<string> Lines(string text)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
                c = '\n';
            }

            if (IsLineTerminator(c))
            {
                lines.Add(line.ToString());
                _ = line.Clear();
            }
            else
            {
                _ = line.Append(c);
            }
        }

        lines.Add(line.ToString());
        return lines;
    }

    /// <summary>XML text for a documentation comment: <c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> (so <c>]]&gt;</c> too) are escaped.</summary>
    public static string EscapeXml(string line) =>
        line.Replace("&", "&amp;", System.StringComparison.Ordinal)
            .Replace("<", "&lt;", System.StringComparison.Ordinal)
            .Replace(">", "&gt;", System.StringComparison.Ordinal);

    /// <summary>
    /// The text for a terminal or a log: a control, format or line-separator character is written as <c>\uXXXX</c>, so a
    /// catalog cannot send an escape sequence or reorder what the person reads.
    /// </summary>
    public static string ForTerminal(string text)
    {
        var rendered = new StringBuilder(text.Length);
        var units = new char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsRefused(rune) || IsLineTerminator(rune.Value) || rune.Value == '\t')
            {
                _ = rendered
                    .Append("\\u")
                    .Append(rune.Value.ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                _ = rendered.Append(units, 0, rune.EncodeToUtf16(units));
            }
        }

        return rendered.ToString();
    }

    /// <summary>A C# line terminator: line feed, carriage return, NEL, line separator, paragraph separator.</summary>
    public static bool IsLineTerminator(int c) => c is '\n' or '\r' or 0x85 or 0x2028 or 0x2029;

    private static bool IsRefused(Rune rune)
    {
        if (IsLineTerminator(rune.Value) || rune.Value == '\t')
        {
            return false;
        }

        if (rune.Value is 0xFFFE or 0xFFFF)
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format;
    }
}
