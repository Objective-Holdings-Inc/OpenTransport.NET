// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Generator;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The catalog writer (in the serialization generator, which runs in the compiler) and the reader of this tool hold the same
/// name lists and the same free-text rule, because the writer must never emit what the reader refuses (open point S2b-Q6). The
/// two copies are tied here, so a change to one fails until the other follows.
/// </summary>
internal sealed class WriterDriftTests
{
    private static string Difference(
        string name,
        IReadOnlySet<string> reader,
        IEnumerable<string> writer
    )
    {
        var writerSet = writer.ToHashSet(StringComparer.Ordinal);
        var missing = reader
            .Except(writerSet, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var extra = writerSet
            .Except(reader, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return missing.Count == 0 && extra.Count == 0
            ? string.Empty
            : $"{name}: the writer lacks [{string.Join(", ", missing)}] and has too many [{string.Join(", ", extra)}]\n";
    }

    [Test]
    public void TheNameListsOfTheWriterAreTheListsOfTheReader()
    {
        var differences =
            Difference("CoreTypeNames", ReservedNames.CoreTypeNames, CatalogNames.CoreTypeNames)
            + Difference(
                "DartReservedWords",
                ReservedNames.DartReservedWords,
                CatalogNames.DartReservedWords
            )
            + Difference(
                "DartBuiltInTypeNames",
                ReservedNames.DartBuiltInTypeNames,
                CatalogNames.DartBuiltInTypeNames
            )
            + Difference(
                "ReservedMemberNames",
                ReservedNames.ReservedMemberNames,
                CatalogNames.ReservedMemberNames
            )
            + Difference(
                "ReservedEnumMemberNames",
                ReservedNames.ReservedEnumMemberNames,
                CatalogNames.ReservedEnumMemberNames
            )
            + Difference(
                "DartCoreTypeIdentifiers",
                ReservedNames.DartCoreTypeIdentifiers,
                CatalogNames.DartCoreTypeIdentifiers
            )
            + Difference("DeviceNames", ReservedNames.DeviceNames, CatalogNames.DeviceNames)
            + Difference(
                "ClosedUseRoots",
                new HashSet<string> { ReservedNames.CLOSED_USE_ROOTS },
                [CatalogNames.CLOSED_USE_ROOTS]
            );
        Expect.That(differences.Length == 0, differences);
    }

    [Test]
    public void TheTextRuleOfTheWriterIsTheTextRuleOfTheReaderForEveryCodePoint()
    {
        var disagreements = new List<string>();
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            var text = codePoint is >= 0xD800 and <= 0xDFFF
                ? ((char)codePoint).ToString()
                : char.ConvertFromUtf32(codePoint);
            foreach (var singleLine in new[] { false, true })
            {
                var reader = TextRules.Fault(text, 4096, singleLine);
                var writer = CatalogText.Fault(text, 4096, singleLine);
                if (reader != writer && disagreements.Count < 20)
                {
                    disagreements.Add(
                        $"U+{codePoint:X4} singleLine {singleLine}: reader '{reader}' writer '{writer}'"
                    );
                }
            }
        }

        // a pair is one code point, a half of a pair is none, and the limit counts UTF-16 code units
        foreach (
            var text in new[]
            {
                "😀",
                "a\uD83Db",
                "\uDE00",
                new string('x', 4096),
                new string('x', 4097),
                "a\tb\nc",
            }
        )
        {
            foreach (var singleLine in new[] { false, true })
            {
                var reader = TextRules.Fault(text, 4096, singleLine);
                var writer = CatalogText.Fault(text, 4096, singleLine);
                if (reader != writer)
                {
                    disagreements.Add(
                        $"'{text.Length}' units singleLine {singleLine}: reader '{reader}' writer '{writer}'"
                    );
                }
            }
        }

        Expect.That(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    [Test]
    public void TheLimitsOfTheWriterAreTheLimitsOfTheReader()
    {
        int[] writer = [CatalogText.MAX_DESCRIPTION_LENGTH, CatalogText.MAX_TITLE_LENGTH];
        int[] reader = [TextRules.MAX_DESCRIPTION_LENGTH, TextRules.MAX_TITLE_LENGTH];
        Expect.That(writer.SequenceEqual(reader), "the text limits differ");
    }

    [Test]
    public void AStringClientDefaultRefusesATabOnBothSides()
    {
        var reader = TextRules.Fault("\t", 256, singleLine: true, allowTab: false);
        var writer = CatalogText.Fault("\t", 256, singleLine: true, allowTab: false);
        Expect.That(
            reader == writer
                && reader is not null
                && reader.Contains("a control character", StringComparison.Ordinal),
            "reader '" + reader + "' writer '" + writer + "'"
        );
        Expect.That(
            TextRules.Fault("\t", 256, singleLine: true) is null
                && CatalogText.Fault("\t", 256, singleLine: true) is null,
            "a comment field still allows a tab"
        );
    }
}
