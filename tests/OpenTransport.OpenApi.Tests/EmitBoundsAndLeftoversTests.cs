// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// Total per-emit bounds on the size of one OpenAPI document (#173), and structural invariants of emitted Golden
/// documents (#58 item 4: unique operationIds and resolved <c>$ref</c> targets).
/// </summary>
internal sealed class EmitBoundsAndLeftoversTests
{
    /// <summary>
    /// Thirty-three independent use sites each closing 500 distinct types stay under the per-use-site bound (512)
    /// but exceed the total emit bound (16,384 closed schemas, OT-CAT-022): refused with
    /// <c>generic-instantiation-limit</c> (#173).
    /// </summary>
    [Test]
    public void TotalClosedSchemasAcrossUseSitesAreBounded()
    {
        const int Chains = 33;
        const int PerChain = 500;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        for (var c = 0; c < Chains; c++)
        {
            for (var i = 1; i < PerChain; i++)
            {
                catalog.Append(
                    CultureInfo.InvariantCulture,
                    $$"""{ "name": "C{{c}}T{{i}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "next", "type": "C{{c}}T{{i + 1}}<T>" }] },"""
                );
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "C{{c}}T{{PerChain}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T" }] },"""
            );
        }

        // Remove trailing comma after last type.
        catalog.Length--;
        catalog.Append(""" ], "closedUses": [ """);
        for (var c = 0; c < Chains; c++)
        {
            if (c > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(CultureInfo.InvariantCulture, $$""" "C{{c}}T1<int32>" """);
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog.ToString());
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// Declared subtypes copying a large ancestor chain cannot emit an unbounded number of properties in one
    /// document (#173): refused with <c>document-size-limit</c> at 1,048,576 properties. The closed-use bound of
    /// OT-CAT-022 does not count them, so the refusal does not name it.
    /// </summary>
    [Test]
    public void TotalEmittedPropertiesAcrossDeclaredTypesAreBounded()
    {
        const int BaseMembers = 1000;
        const int Subtypes = 1050;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        catalog.Append("""{ "name": "Base", "entry": "object", "abstract": true, "members": [ """);
        for (var m = 0; m < BaseMembers; m++)
        {
            if (m > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "m{{m}}", "type": "int32", "position": {{m}} }"""
            );
        }

        catalog.Append(" ] }");
        for (var s = 0; s < Subtypes; s++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "Sub{{s}}", "entry": "object", "parent": "Base", "members": [] }"""
            );
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog.ToString());
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains("document-size-limit", StringComparison.Ordinal),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// Subtypes that copy a base with long descriptions stay under the property total but exceed the document's byte
    /// budget (#173): 2,000 inherited members of 4,096 characters each, copied by 20 subtypes, is about 160 MB of text.
    /// Refused with <c>document-size-limit</c> while the properties are built, not after the document is written.
    /// </summary>
    [Test]
    public void LongDescriptionsAcrossSubtypesAreBoundedByDocumentBytes()
    {
        const int BaseMembers = 2000;
        const int Subtypes = 20;
        var description = new string('d', 4096);
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        catalog.Append("""{ "name": "Base", "entry": "object", "abstract": true, "members": [ """);
        for (var m = 0; m < BaseMembers; m++)
        {
            if (m > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "m{{m}}", "type": "int32", "position": {{m}}, "description": "{{description}}" }"""
            );
        }

        catalog.Append(" ] }");
        for (var s = 0; s < Subtypes; s++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "Sub{{s}}", "entry": "object", "parent": "Base", "members": [] }"""
            );
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog.ToString());
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains("document-size-limit", StringComparison.Ordinal),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// The writer counts the bytes it writes, so a tree of more than the document budget is refused whatever the
    /// emitter counted before it (#173).
    /// </summary>
    [Test]
    public void WriterRefusesOutputLargerThanTheDocumentBudget()
    {
        // 65 blocks of 1 MiB of text: 65 MiB, one block more than the 64 MiB budget.
        const int Blocks = 65;
        var text = new string('x', 1024 * 1024);
        var array = new JsonArray();
        for (var i = 0; i < Blocks; i++)
        {
            array.Add(text);
        }

        OpenApiException? caught = null;
        try
        {
            _ = JsonUtf8.Write(array);
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Message.Contains("document-size-limit", StringComparison.Ordinal),
            caught is null
                ? "the writer wrote more than the budget"
                : $"{caught.Code}: {caught.Message}"
        );
    }

    [Test]
    [Arguments("notes")]
    [Arguments("shapes")]
    public void GoldenDocumentsHaveUniqueOperationIdsAndResolvedRefs(string name)
    {
        var document = Workspace.Emit(Workspace.Golden(name)).AsObject();
        var schemas = document["components"]!["schemas"]!.AsObject();
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, pathItem) in document["paths"]!.AsObject())
        {
            foreach (var (key, value) in pathItem!.AsObject())
            {
                if (key is "parameters" or "x-opentransport")
                {
                    continue;
                }

                var operationId = value!["operationId"]!.GetValue<string>();
                Expect.That(
                    operationIds.Add(operationId),
                    $"duplicate operationId '{operationId}' in {name}"
                );
            }
        }

        const string SchemaPrefix = "#/components/schemas/";
        var refs = new List<string>();
        CollectRefs(document, refs);
        Expect.That(refs.Count > 0, $"expected at least one $ref in {name}");
        foreach (var reference in refs)
        {
            Expect.That(
                reference.StartsWith(SchemaPrefix, StringComparison.Ordinal)
                    && schemas.ContainsKey(reference[SchemaPrefix.Length..]),
                $"unresolved $ref '{reference}' in {name}"
            );
        }
    }

    private static void CollectRefs(JsonNode? node, List<string> refs)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue refValue && refValue.TryGetValue<string>(out var target))
            {
                refs.Add(target);
            }

            foreach (var (_, child) in obj)
            {
                CollectRefs(child, refs);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                CollectRefs(child, refs);
            }
        }
    }
}
