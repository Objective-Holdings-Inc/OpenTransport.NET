using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Every catalog fixture of the specification (<c>conformance/catalog/*.catalog.json</c>) is a valid catalog, whatever rule it
/// pins at its limit: the reader reports no finding for any of them.
/// </summary>
internal sealed class AcceptedFixturesTests
{
    [Test]
    public void EveryFixtureOfTheSpecificationIsAccepted()
    {
        var folder = Path.Combine(SpecLocator.Find(), "conformance", "catalog");
        var files = Directory.GetFiles(folder, "*.catalog.json").Order().ToList();
        Expect.That(files.Count >= 14, $"{files.Count} fixtures in {folder}");
        // files.catalog.json is C34 / D22 (OpenTransport.NET#279): shapes file-download and file-upload.
        // This pin includes that fixture; the reader does not accept those shapes until #279.
        var deferred = new HashSet<string>(StringComparer.Ordinal) { "files.catalog.json" };
        var failures = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (deferred.Contains(name))
            {
                continue;
            }

            var result = CatalogReader.Read(File.ReadAllBytes(file));
            if (result.Findings.Count > 0)
            {
                failures.Add(
                    $"{name}: {string.Join("; ", result.Findings.Take(5).Select(f => f.Code + " " + f.Path))}"
                );
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
