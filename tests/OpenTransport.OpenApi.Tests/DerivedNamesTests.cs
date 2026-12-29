using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// OT-CAT-096: the name of a closed generic in a document, <c>Name_Arg_Arg</c>, is the same for every emitter. The cases of
/// <c>conformance/catalog/derived-names.json</c> are the vectors.
/// </summary>
internal sealed class DerivedNamesTests
{
    private const int SpecCases = 24;

    [Test]
    public void EveryCaseOfTheSpecificationGivesItsName()
    {
        var path = Path.Combine(SpecLocator.Find(), "conformance", "catalog", "derived-names.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var failures = new List<string>();
        var count = 0;
        foreach (var item in document.RootElement.GetProperty("cases"u8).EnumerateArray())
        {
            count++;
            var id = item.GetProperty("id"u8).GetString()!;
            var expression = item.GetProperty("expression"u8).GetString()!;
            var expected = item.GetProperty("name"u8).GetString()!;
            var name = SchemaNamer.Of(
                TypeExpressions.Parse(
                    expression,
                    namespaced: id.StartsWith("qualified.", System.StringComparison.Ordinal)
                )
            );
            if (name != expected)
            {
                failures.Add(
                    $"{item.GetProperty("id"u8).GetString()}: {expression} is {name}, not {expected}"
                );
            }
        }

        Expect.That(
            count == SpecCases,
            $"derived-names.json holds {count} cases, expected {SpecCases}"
        );
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
