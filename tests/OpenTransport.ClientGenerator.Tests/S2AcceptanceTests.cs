// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>The output of the generator is the input of S2: it compiles next to the serialization generator with no <c>OTS</c> diagnostic and no warning.</summary>
internal sealed class S2AcceptanceTests
{
    [Test]
    [Arguments("notes")]
    [Arguments("objects")]
    [Arguments("rich")]
    public void TheOutputPassesTheSerializationGeneratorWithoutAWarning(string name)
    {
        var catalog = Workspace.GeneratorCatalog(name);
        var problems = S2Compiler.Problems(Workspace.Generate(catalog));
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void InternalAndPerNamespaceOutputPassToo()
    {
        var catalog = Workspace.GeneratorCatalog("rich");
        Expect.That(
            S2Compiler.Problems(Workspace.Generate(catalog, publicTypes: false)).Count == 0,
            "internal"
        );
        Expect.That(
            S2Compiler
                .Problems(Workspace.Generate(catalog, layout: Config.Layout.PerNamespace))
                .Count == 0,
            "per-namespace"
        );
    }

    [Test]
    public void ACatalogOfSingleAndBoundaryKindsPassesToo()
    {
        const string catalog = """
            {
              "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Nested", "entry": "object", "members": [
                  { "name": "a", "type": "list<nullable<list<nullable<bytes>>>>", "position": 0 },
                  { "name": "b", "type": "map<uuid,map<list<json>>>", "position": 1 },
                  { "name": "c", "type": "nullable<map<uuid,list<uuid>>>", "position": 2 } ] },
                { "name": "Empty", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var problems = S2Compiler.Problems(
            Workspace.Generate(System.Text.Encoding.UTF8.GetBytes(catalog))
        );
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void AUnionWithAnAbstractLevelBetweenItAndItsCasePassesToo()
    {
        const string catalog = """
            {
              "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Anim", "entry": "union",
                  "members": [ { "name": "legs", "type": "int32", "position": 0 } ],
                  "cases": [ { "id": "dog", "type": "Dog", "tag": 0 } ] },
                { "name": "Mammal", "entry": "object", "abstract": true, "parent": "Anim",
                  "members": [ { "name": "fur", "type": "boolean", "position": 1 } ] },
                { "name": "Dog", "entry": "object", "parent": "Mammal",
                  "members": [ { "name": "bark", "type": "string", "position": 2 } ] }
              ],
              "services": []
            }
            """;
        var problems = S2Compiler.Problems(
            Workspace.Generate(System.Text.Encoding.UTF8.GetBytes(catalog))
        );
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void AHostileCatalogOfDeepExpressionsAndManyTypesIsRefusedOrAcceptedWithoutCrashing()
    {
        var deep = string.Concat(Enumerable.Repeat("list<", 64)) + "int32" + new string('>', 64);
        var catalog = $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [ { "name": "Deep", "entry": "object", "members": [ { "name": "x", "type": "{{deep}}", "position": 0 } ] } ],
              "services": [] }
            """;
        var result = OpenTransport.ClientGenerator.Catalog.CatalogReader.Read(
            System.Text.Encoding.UTF8.GetBytes(catalog)
        );
        Expect.That(
            result.Model is not null,
            "a deep list is a catalog: " + string.Join(", ", result.Findings.Select(f => f.Code))
        );
        var problems = S2Compiler.Problems(
            Workspace.Generate(System.Text.Encoding.UTF8.GetBytes(catalog))
        );
        Expect.That(
            problems.Count == 0,
            "64 deep passes S2: " + string.Join("; ", problems.Take(3))
        );
        var tooDeep =
            "{\"a\":"
            + string.Concat(Enumerable.Repeat("[", 300))
            + string.Concat(Enumerable.Repeat("]", 300))
            + "}";
        var refused = OpenTransport.ClientGenerator.Catalog.CatalogReader.Read(
            System.Text.Encoding.UTF8.GetBytes(tooDeep)
        );
        Expect.That(
            refused.Model is null && refused.Findings[0].Code == "schema",
            "a document nested 300 levels deep is refused as not JSON"
        );
    }
}
