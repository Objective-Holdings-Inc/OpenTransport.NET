// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// The faults the catalog format finds in a contract that S2 accepts (<c>OTS0029</c> to <c>OTS0036</c>): the exact text of every
/// message, that nothing is emitted after one, that each code is a code of the format, and that the same contract written
/// right is accepted.
/// </summary>
internal sealed class CatalogDiagnosticTests
{
    private static string[] Messages(Run run) =>
        [
            .. run.GeneratorDiagnostics.Select(d =>
                d.Id + "|" + d.GetMessage(CultureInfo.InvariantCulture)
            ),
        ];

    [Test]
    public void EveryFaultHasItsExactMessageAndNothingElse()
    {
        var failures = new List<string>();
        foreach (var (id, name, source, expected) in CatalogDiagnosticCases.All())
        {
            var actual = Messages(
                Harness.GenerateRaw(
                    Harness.Contracts(source),
                    buildProperties: Harness.CatalogProperties()
                )
            );
            if (!actual.SequenceEqual(expected))
            {
                failures.Add(
                    $"{id} ({name}):\n  expected {string.Join("\n           ", expected)}\n  actual   {string.Join("\n           ", actual)}"
                );
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void AFaultOfTheCatalogEmitsNoCodeAndEveryFaultIsAnErrorAtASymbol()
    {
        var failures = new List<string>();
        foreach (var (id, name, source, _) in CatalogDiagnosticCases.All())
        {
            var run = Harness.GenerateRaw(
                Harness.Contracts(source),
                buildProperties: Harness.CatalogProperties()
            );
            if (
                run.Files.Keys.Any(f =>
                    f.EndsWith("Codec.g.cs", StringComparison.Ordinal)
                    || f.Contains("Catalog", StringComparison.Ordinal)
                )
            )
            {
                failures.Add($"{id} ({name}) emitted code: {string.Join(", ", run.Files.Keys)}");
            }

            foreach (var diagnostic in run.GeneratorDiagnostics)
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    failures.Add($"{id} ({name}) is not an error");
                }

                if (diagnostic.Location == Location.None && diagnostic.Id != "OTS0033")
                {
                    failures.Add($"{id} ({name}) has no location");
                }
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void TheCatalogOptionsAreChecked()
    {
        var contract =
            "[DataContract] public sealed record A { [DataMember] public required int X { get; init; } }";
        var cases = new (string Name, Dictionary<string, string> Properties, string Message)[]
        {
            (
                "no title",
                new()
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogVersion"] = "1.0",
                },
                "catalog-info: the title is missing; set the MSBuild property OpenTransportCatalogTitle"
            ),
            (
                "no version",
                new()
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogTitle"] = "T",
                },
                "catalog-info: the version is missing; set the MSBuild property OpenTransportCatalogVersion to <major>.<minor>"
            ),
            (
                "a leading zero",
                new()
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogTitle"] = "T",
                    ["build_property.OpenTransportCatalogVersion"] = "1.01",
                },
                "catalog-info: the version '1.01' is not <major>.<minor> with decimal integers and no leading zero (OT-CAT-003)"
            ),
            (
                "three parts",
                new()
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogTitle"] = "T",
                    ["build_property.OpenTransportCatalogVersion"] = "1.0.0",
                },
                "catalog-info: the version '1.0.0' is not <major>.<minor> with decimal integers and no leading zero (OT-CAT-003)"
            ),
            (
                "a title of two lines",
                new()
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogTitle"] = "a\nb",
                    ["build_property.OpenTransportCatalogVersion"] = "1.0",
                },
                "catalog-info: the title has U+000A at index 1, a line feed in a field of one line (OT-CAT-011)"
            ),
        };
        foreach (var (name, properties, message) in cases)
        {
            var run = Harness.GenerateRaw(Harness.Contracts(contract), buildProperties: properties);
            var actual = Messages(run);
            Expect.That(
                actual.SequenceEqual(["OTS0029|" + message]),
                $"{name}: {string.Join("\n", actual)}"
            );
            Expect.That(
                !run.Files.ContainsKey("OpenTransportCatalog.g.cs"),
                name + " emitted a catalog"
            );
        }
    }

    [Test]
    public void WithoutTheOptionThereIsNoCatalogAndNothingChangesForAConsumerOfS2()
    {
        // a contract the catalog format refuses (a member named class) still gets its codecs when no catalog is wanted
        var source = Harness.Contracts(
            "[DataContract] public sealed record A { [DataMember] public required int Class { get; init; } }"
        );
        var run = Harness.GenerateRaw(source);
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", Messages(run)));
        Expect.That(run.Files.ContainsKey("ACodec.g.cs"), "no codec");
        Expect.That(!run.Files.ContainsKey("OpenTransportCatalog.g.cs"), "a catalog was written");
        var off = Harness.GenerateRaw(
            source,
            buildProperties: new Dictionary<string, string>
            {
                ["build_property.OpenTransportCatalog"] = "false",
            }
        );
        Expect.That(!off.Files.ContainsKey("OpenTransportCatalog.g.cs"), "false wrote a catalog");
    }

    [Test]
    public void EveryCodeTheWriterReportsIsACodeOfTheFormat()
    {
        var spec = Path.Combine(SpecLocator.Find(), "conformance", "catalog", "refusals.json");
        using var document = JsonDocument.Parse(File.ReadAllText(spec));
        var codes = document
            .RootElement.GetProperty("cases")
            .EnumerateArray()
            .SelectMany(c => c.GetProperty("expect").EnumerateArray())
            .Select(e => e.GetProperty("code").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var reported = CatalogDiagnosticCases
            .All()
            .SelectMany(c => c.Expected)
            .Select(m => m.Substring(m.IndexOf('|', StringComparison.Ordinal) + 1))
            .Select(m => m.Substring(0, m.IndexOf(':', StringComparison.Ordinal)))
            .Where(code => code != "catalog-info")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var unknown = reported.Where(c => !codes.Contains(c)).ToList();
        Expect.That(
            unknown.Count == 0,
            "codes the format's refusals do not use: " + string.Join(", ", unknown)
        );
    }

    [Test]
    public void ContractsWrittenRightAreAcceptedByTheSameRules()
    {
        // the control of every case above: the same kinds of names and shapes, written so that the format accepts them
        var run = Harness.GenerateCatalog(
            """
            namespace Cases;
            [DataContract] public sealed record Item { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record Page<TItem> { [DataMember] public required TItem Value { get; init; } }
            [DataContract] public sealed record Node<T> { [DataMember] public Node<T>? Next { get; init; } [DataMember] public required T Value { get; init; } }
            [DataContract] public sealed record Box<T> { [DataMember] public required T Content { get; init; } }
            [DataContract] [System.Flags] public enum F { [EnumMember] None = 0, [EnumMember] Red = 1, [EnumMember] Green = 2 }
            [DataContract] public sealed record Holder
            {
                [DataMember] public required Page<Item> P { get; init; }
                [DataMember] public required Node<string> N { get; init; }
                [DataMember] public required Box<int?> B { get; init; }
                [DataMember] public required F Flags { get; init; }
                [DataMember, ClientDefault] public required int Level { get; init; } = 7;
                [DataMember, ClientDefault] public required string Literal { get; init; } = "say \"hi\" \\ $ {x} café";
            }
            """
        );
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", Messages(run)));
        Expect.That(run.Files.ContainsKey("OpenTransportCatalog.g.cs"), "no catalog");
    }

    [Test]
    public void EveryCatalogDescriptorIsDocumentedAndHasACase()
    {
        var documented = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "diagnostics.md.txt")
        );
        var tested = CatalogDiagnosticCases
            .All()
            .Select(c => c.Id)
            .Append("OTS0029")
            .ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (
            var id in new[]
            {
                "OTS0029",
                "OTS0030",
                "OTS0031",
                "OTS0032",
                "OTS0033",
                "OTS0034",
                "OTS0035",
                "OTS0036",
            }
        )
        {
            if (!documented.Contains("## " + id, StringComparison.Ordinal))
            {
                missing.Add(id + " has no entry in docs/diagnostics.md");
            }

            if (!tested.Contains(id))
            {
                missing.Add(id + " has no case");
            }
        }

        Expect.That(missing.Count == 0, string.Join("\n", missing));
    }
}
