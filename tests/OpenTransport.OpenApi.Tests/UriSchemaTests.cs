// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>The OpenAPI projection of the <c>uri</c> kind (<c>spec/catalog.md</c>, <c>spec/slots.json</c>): the exact schema of the slot table.</summary>
internal sealed class UriSchemaTests
{
    private const string CATALOG = """
        {
          "format": "1.0",
          "info": { "title": "Links", "version": "1.0" },
          "types": [
            {
              "name": "Link",
              "entry": "object",
              "members": [
                { "name": "label", "type": "string", "position": 0 },
                { "name": "mirror", "type": "nullable<uri>", "position": 1 },
                { "name": "more", "type": "list<uri>", "position": 2 },
                { "name": "target", "type": "uri", "position": 3 }
              ]
            }
          ],
          "services": [
            {
              "id": "links",
              "pattern": "links",
              "hubs": [],
              "operations": [
                { "name": "Put", "pattern": "put", "shape": "unary", "method": "POST", "transports": ["rest"], "parameters": [], "request": "Link", "response": "Link", "problems": [] }
              ]
            }
          ]
        }
        """;

    private static JsonObject SlotSchema()
    {
        using var slots = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "spec", "slots.json"))
        );
        var kind = slots
            .RootElement.GetProperty("kinds"u8)
            .EnumerateArray()
            .Single(k => k.GetProperty("id"u8).GetString() == "uri");
        return JsonNode
            .Parse(kind.GetProperty("openapi"u8).GetProperty("schema"u8).GetRawText())!
            .AsObject();
    }

    /// <summary>The schema of every leaf kind is the <c>openapi.schema</c> of the slot table, key for key.</summary>
    [Test]
    public void EveryLeafSchemaIsTheSchemaOfTheSlotTable()
    {
        using var slots = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "spec", "slots.json"))
        );
        var checkedKinds = 0;
        foreach (var kind in slots.RootElement.GetProperty("kinds"u8).EnumerateArray())
        {
            var id = kind.GetProperty("id"u8).GetString()!;
            if (!SlotSchemas.IsLeaf(id))
            {
                continue;
            }

            checkedKinds++;
            var expected = JsonNode.Parse(
                kind.GetProperty("openapi"u8).GetProperty("schema"u8).GetRawText()
            )!;
            Expect.That(
                JsonNode.DeepEquals(SlotSchemas.Leaf(id), expected),
                $"the schema of {id} is not the one of the slot table"
            );
        }

        Expect.That(checkedKinds == 27, $"{checkedKinds} leaf kinds were compared, expected 27");
    }

    [Test]
    public void AUriMemberIsAStringWithTheFormatTheBoundAndTheExactPattern()
    {
        var properties = Workspace.Emit(CATALOG)["components"]!["schemas"]!["Link"]!["properties"]!;
        var expected = SlotSchema();
        Expect.That(JsonNode.DeepEquals(properties["target"], expected), "target");
        Expect.That(
            JsonNode.DeepEquals(properties["more"]!["items"], expected),
            "the item of a list of uri"
        );
        var nullable = JsonNode.Parse("""{"anyOf":[{},{"type":"null"}]}"""u8)!.AsObject();
        nullable["anyOf"]!.AsArray()[0] = expected.DeepClone();
        Expect.That(
            JsonNode.DeepEquals(properties["mirror"], nullable),
            "a nullable uri is anyOf the schema and null: " + properties["mirror"]!.ToJsonString()
        );
    }
}
