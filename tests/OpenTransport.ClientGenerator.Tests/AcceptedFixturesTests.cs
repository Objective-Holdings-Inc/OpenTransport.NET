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
        var failures = new List<string>();
        foreach (var file in files)
        {
            var result = CatalogReader.Read(File.ReadAllBytes(file));
            if (result.Findings.Count > 0)
            {
                failures.Add(
                    $"{Path.GetFileName(file)}: {string.Join("; ", result.Findings.Take(5).Select(f => f.Code + " " + f.Path))}"
                );
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
