// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenTransport.Serialization.Generator.Tests;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The writer never gives an invalid catalog. A property over the contracts the suite holds (the kitchen sink, the fixture
/// mirror, the contracts a person could plausibly write, every contract the diagnostics refuse and the inputs of the reviews):
/// whatever the generator does with one, it either writes a catalog that <c>tools/CatalogCheck</c> and the strict reader accept,
/// or reports an <c>OTS</c> error and writes none, and it never reports <c>OTS0027</c> (a defect of its own).
/// </summary>
internal sealed class CatalogRefusalTests
{
    private const string PRELUDE =
        "using System;\nusing System.Collections.Generic;\nusing System.Runtime.Serialization;\nusing OpenTransport.Serialization;\n\n";

    private static IEnumerable<(string Name, (string Name, string Text)[] Sources)> Contracts()
    {
        yield return ("kitchen sink", [("sink.cs", CatalogSamples.KITCHEN_SINK)]);
        yield return ("objects mirror", CatalogProofTests.FixtureSources());
        foreach (var (name, source) in CatalogSamples.Plausible())
        {
            yield return (name, [("plausible.cs", source)]);
        }

        foreach (var (id, name, source, _) in CatalogDiagnosticCases.All())
        {
            yield return (
                id + " " + name,
                [("refused.cs", CatalogDiagnosticCases.InNamespace(PRELUDE, source))]
            );
        }
    }

    [Test]
    public void EveryContractGivesAValidCatalogOrAnOtsErrorAndNothingElse()
    {
        var failures = new List<string>();
        var written = 0;
        var refused = 0;
        foreach (var (name, sources) in Contracts())
        {
            var (catalog, diagnostics, _) = S2Compiler.Catalog(sources, "Corpus", "1.0");
            var ots = diagnostics
                .Where(d => d.Contains("error OTS", StringComparison.Ordinal))
                .ToList();
            if (ots.Any(d => d.Contains("OTS0027", StringComparison.Ordinal)))
            {
                failures.Add(name + ": the generator failed: " + string.Join("; ", ots));
            }
            else if (catalog is not null)
            {
                written++;
                try
                {
                    CatalogProofTests.AcceptedByEverything(name, catalog);
                }
                catch (InvalidOperationException e)
                {
                    failures.Add(name + ": " + e.Message);
                }
            }
            else if (ots.Count == 0)
            {
                failures.Add(
                    name
                        + ": no catalog and no OTS error: "
                        + string.Join("; ", diagnostics.Take(3))
                );
            }
            else
            {
                refused++;
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
        Expect.That(
            written >= 12 && refused >= 40,
            $"the corpus shrank: {written} written, {refused} refused"
        );
    }

    /// <summary>The first case of <c>refusals.json</c> for each code of the format, as the catalog text.</summary>
    private static Dictionary<string, string> FormatCases()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(
                Path.Combine(SpecLocator.Find(), "conformance", "catalog", "refusals.json")
            )
        );
        var cases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var @case in document.RootElement.GetProperty("cases"u8).EnumerateArray())
        {
            foreach (var expect in @case.GetProperty("expect"u8).EnumerateArray())
            {
                // eight cases are not JSON documents and hold their text as a string
                var text = @case.TryGetProperty("catalog"u8, out var catalog)
                    ? catalog.GetRawText()
                    : @case.GetProperty("catalogText"u8).GetString()!;
                cases.TryAdd(expect.GetProperty("code"u8).GetString()!, text);
            }
        }

        return cases;
    }

    [Test]
    public void EveryCodeTheWriterReportsIsACodeThatTheReferenceCheckRefusesInTheFormatsOwnCase()
    {
        var codes = CatalogDiagnosticCases
            .All()
            .SelectMany(c => c.Expected)
            .Select(m => m.Substring(m.IndexOf('|', StringComparison.Ordinal) + 1))
            .Select(m => m.Substring(0, m.IndexOf(':', StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var cases = FormatCases();
        var failures = new List<string>();
        foreach (var code in codes)
        {
            if (!cases.TryGetValue(code, out var catalog))
            {
                failures.Add(code + ": the format has no refusal case for it");
                continue;
            }

            var (exit, output) = CatalogCheckTool.Check(catalog);
            if (exit == 0 || !output.Contains(": " + code + ":", StringComparison.Ordinal))
            {
                failures.Add(
                    $"{code}: CatalogCheck did not refuse its case with that code (exit {exit}): {output}"
                );
            }
        }

        Expect.That(
            codes.Count >= 20,
            "the writer reports fewer codes than expected: " + codes.Count
        );
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void TheCatalogThatAContractNestedInAGenericWouldHaveGotIsRefusedByCatalogCheck()
    {
        // what the generator wrote before the refusal: Inner has no parameters and a member typed T (review round 1, B1)
        const string catalog = """
            {
              "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Holder", "entry": "object", "members": [ { "name": "item", "type": "Inner", "position": 0 } ] },
                { "name": "Inner", "entry": "object", "members": [ { "name": "value", "type": "T", "position": 0 } ] }
              ],
              "services": []
            }
            """;
        var (exit, output) = CatalogCheckTool.Check(catalog);
        Expect.That(exit != 0 && output.Contains("unknown-type", StringComparison.Ordinal), output);
    }
}
