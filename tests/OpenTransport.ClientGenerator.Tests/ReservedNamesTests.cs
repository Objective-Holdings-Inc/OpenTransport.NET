// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>The list of names a catalog type may not take (OT-CAT-091) covers every name of the C# and Dart columns of the slot table.</summary>
internal sealed class ReservedNamesTests
{
    private static readonly string[] _languages = ["csharp", "dart"];

    [Test]
    public void EveryCapitalisedIdentifierOfTheCSharpAndDartColumnsIsReserved()
    {
        var path = Path.Combine(SpecLocator.Find(), "spec", "slots.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var missing = document
            .RootElement.GetProperty("kinds"u8)
            .EnumerateArray()
            .SelectMany(kind =>
                _languages.Select(language =>
                    kind.GetProperty("languages"u8)
                        .GetProperty(language)
                        .GetProperty("type"u8)
                        .GetString()!
                )
            )
            .SelectMany(type => Regex.Matches(type, "[A-Z][A-Za-z0-9]*").Select(m => m.Value))
            .Where(name => name.Length > 1 && !ReservedNames.CoreTypeNames.Contains(name))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        Expect.That(
            missing.Count == 0,
            "not in ReservedNames.CoreTypeNames: " + string.Join(", ", missing)
        );
    }

    [Test]
    public void TheWordListsAreTheOnesOfTheSpecText()
    {
        var text = File.ReadAllText(Path.Combine(SpecLocator.Find(), "spec", "catalog.md"));
        Same(
            "the Dart reserved words",
            Between(text, "are: `assert`", ". A wire member name"),
            ReservedNames.DartReservedWords
        );
        Same(
            "the C# keywords",
            Between(text, "has an escape: `abstract`", ". A wire name that is one of them"),
            ReservedNames.CSharpKeywords
        );
        Same(
            "the member names of System.Object, records and dart:core",
            Between(text, "`equals`, `getHashCode`", " (`reserved-member-name`): these are"),
            ReservedNames.ReservedMemberNames
        );
        Same(
            "the lower-case core types of Dart",
            Between(
                text,
                "`int`, `double`, `num`, `bool` and `dynamic`",
                ", are no reserved words"
            ),
            ReservedNames.DartCoreTypeIdentifiers
        );
        Same(
            "the member names of a Dart enum",
            Between(text, "`values`, `index`", ", which a Dart `enum` defines itself"),
            ReservedNames.ReservedEnumMemberNames
        );
        Same(
            "the type names generated code uses",
            Between(text, "The list: `ArgumentError`", ". The format\n"),
            ReservedNames.CoreTypeNames
        );
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Expect.That(from >= 0, "the spec text no longer has: " + start);
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Expect.That(to > from, "the spec text no longer has: " + end);
        return text[from..to];
    }

    private static void Same(
        string what,
        string specText,
        System.Collections.Generic.IReadOnlySet<string> ours
    )
    {
        var spec = Regex
            .Matches(specText, "`([A-Za-z0-9]+)`")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        Expect.That(
            spec.SetEquals(ours),
            $"{what}: only in the spec: {string.Join(", ", spec.Except(ours))}; only here: {string.Join(", ", ours.Except(spec))}"
        );
    }
}
