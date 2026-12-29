// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

internal sealed class DeterminismTests
{
    [Test]
    public void ASecondRunIsByteIdentical()
    {
        var catalog = Workspace.Golden("shapes");
        var first = OpenApiEmitter.Emit(catalog);
        var second = OpenApiEmitter.Emit(catalog);
        Expect.That(first.AsSpan().SequenceEqual(second), "second run differed");
        var text = Encoding.UTF8.GetString(first);
        Expect.That(!text.Contains('\r', StringComparison.Ordinal), "CR in output");
        Expect.That(
            text.StartsWith("{\n  \"openapi\": \"3.2.0\"", StringComparison.Ordinal),
            "leading keys"
        );
    }

    [Test]
    public void TypeAndServiceOrderDoesNotChangeTheBytes()
    {
        var original = JsonNode.Parse(Workspace.Golden("shapes"))!.AsObject();
        var shuffled = original.DeepClone().AsObject();
        var types = shuffled["types"]!.AsArray();
        Reverse(types);
        var services = shuffled["services"]!.AsArray();
        Reverse(services);
        foreach (var service in services.OfType<JsonObject>())
        {
            Reverse(service["hubs"]!.AsArray());
            Reverse(service["operations"]!.AsArray());
            foreach (var hub in service["hubs"]!.AsArray().OfType<JsonObject>())
            {
                Reverse(hub["operations"]!.AsArray());
            }
        }

        var a = OpenApiEmitter.Emit(original.ToJsonString());
        var b = OpenApiEmitter.Emit(shuffled.ToJsonString());
        Expect.That(a.AsSpan().SequenceEqual(b), "order of catalog arrays changed the document");
    }

    private static void Reverse(JsonArray array)
    {
        var items = array.Select(n => n?.DeepClone()).Reverse().ToList();
        array.Clear();
        foreach (var item in items)
        {
            array.Add(item);
        }
    }
}
