// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// OpenTransport.NET-archive#115: every <c>$ref</c> of the document names a schema the document has, also for a generic template whose
/// parent is generic and for one with a generic member.
/// </summary>
internal sealed class RefTests
{
    [Test]
    public void EveryRefResolvesWithGenericParentsAndGenericMembers()
    {
        var catalog = JsonNode.Parse(Workspace.Golden("shapes"))!.AsObject();
        var types = catalog["types"]!.AsArray();
        types.Add(
            JsonNode.Parse(
                """
                { "name": "Box", "entry": "object", "parameters": ["T"],
                  "members": [{ "name": "value", "type": "T", "position": 0 }] }
                """u8
            )
        );
        types.Add(
            JsonNode.Parse(
                """
                { "name": "Derived", "entry": "object", "parent": "Box<T>", "parameters": ["T"],
                  "members": [{ "name": "extra", "type": "int32", "position": 0 }] }
                """u8
            )
        );
        types.Add(
            JsonNode.Parse(
                """
                { "name": "Foo", "entry": "object", "parameters": ["T"],
                  "members": [{ "name": "page", "type": "Page<T>", "position": 0 }] }
                """u8
            )
        );

        var document = Workspace.Emit(catalog.ToJsonString());
        var schemas = document["components"]!["schemas"]!.AsObject();
        var dangling = new List<string>();
        Walk(document, schemas, dangling);
        Expect.That(dangling.Count == 0, "dangling: " + string.Join(", ", dangling.Distinct()));
        Expect.That(schemas["Derived"] is not null, "Derived");
        Expect.That(schemas["Foo"] is not null, "Foo");
    }

    /// <summary>
    /// A generic partly open (an argument that holds an open parameter next to a closed one, or inside a list) leaves no
    /// dangling <c>$ref</c> either (#81).
    /// </summary>
    [Test]
    [Arguments("Pair<T,int32>")]
    [Arguments("Page<list<T>>")]
    [Arguments("Pair<nullable<T>,Page<T>>")]
    public void EveryRefResolvesWithAGenericThatIsOnlyPartlyOpen(string member)
    {
        var catalog = JsonNode.Parse(Workspace.Golden("shapes"))!.AsObject();
        var types = catalog["types"]!.AsArray();
        types.Add(
            JsonNode.Parse(
                """
                { "name": "Pair", "entry": "object", "parameters": ["A", "B"],
                  "members": [
                    { "name": "first", "type": "A", "position": 0 },
                    { "name": "second", "type": "B", "position": 1 }] }
                """u8
            )
        );
        types.Add(
            JsonNode.Parse(
                $$"""
                { "name": "Bar", "entry": "object", "parameters": ["T"],
                  "members": [{ "name": "member", "type": "{{member}}", "position": 0 }] }
                """
            )
        );

        var document = Workspace.Emit(catalog.ToJsonString());
        var schemas = document["components"]!["schemas"]!.AsObject();
        var dangling = new List<string>();
        Walk(document, schemas, dangling);
        Expect.That(dangling.Count == 0, "dangling: " + string.Join(", ", dangling.Distinct()));
        Expect.That(schemas["Bar"] is not null, "Bar");
    }

    private static void Walk(JsonNode? node, JsonObject schemas, List<string> dangling)
    {
        switch (node)
        {
            case JsonObject value:
                foreach (var (key, child) in value)
                {
                    if (
                        key == "$ref"
                        && child?.GetValue<string>() is { } target
                        && target.StartsWith(
                            "#/components/schemas/",
                            System.StringComparison.Ordinal
                        )
                        && !schemas.ContainsKey(target["#/components/schemas/".Length..])
                    )
                    {
                        dangling.Add(target);
                    }

                    Walk(child, schemas, dangling);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Walk(item, schemas, dangling);
                }

                break;
        }
    }
}
