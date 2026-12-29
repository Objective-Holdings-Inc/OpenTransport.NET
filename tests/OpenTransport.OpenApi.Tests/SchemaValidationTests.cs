// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Corvus.Text.Json;
using Corvus.Text.Json.RuntimeEvaluator;
using Corvus.Text.Json.Validator;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// Instance validation against the official OpenAPI 3.2 JSON Schema vendored in <c>Vendor/</c>.
/// That schema proves document grammar, not nested Schema Object validity (see Vendor/README.md).
/// </summary>
internal sealed class SchemaValidationTests
{
    private const string DialectId = "https://spec.openapis.org/oas/3.2/dialect/2025-09-17";
    private const string MetaId = "https://spec.openapis.org/oas/3.2/meta/2025-09-17";

    // The library caches a compiled schema process-wide by its $id, so the schema is compiled once and
    // every test shares it; a second compile of the same $id could pick up the first one's entry.
    private static readonly Lazy<JsonSchema> OpenApi32 = new(Compile);

    [Test]
    [Arguments("notes")]
    [Arguments("shapes")]
    public void EmittedDocumentMatchesOpenApi32Schema(string catalog)
    {
        var bytes = OpenApiEmitter.Emit(
            Workspace.Golden(catalog),
            new OpenApiEmitOptions { Servers = ["/"] }
        );
        using var results = JsonSchemaResultsCollector.CreateUnrented(
            JsonSchemaResultsLevel.Detailed,
            1024
        );
        var valid = OpenApi32.Value.Validate(bytes, results);
        Expect.That(valid, Explain(valid, results));
    }

    /// <summary>
    /// Negative control: the validator refuses a mutated emitted document, so the test above cannot pass for a
    /// validator that accepts everything.
    /// </summary>
    [Test]
    public void EmittedDocumentWithoutTheOpenapiKeyIsRefusedByRequired()
    {
        var bytes = OpenApiEmitter.Emit(
            Workspace.Golden("notes"),
            new OpenApiEmitOptions { Servers = ["/"] }
        );
        var document = JsonNode.Parse(bytes)!.AsObject();
        Expect.That(document.Remove("openapi"), "the emitted document has no openapi key");
        using var results = JsonSchemaResultsCollector.CreateUnrented(
            JsonSchemaResultsLevel.Detailed,
            1024
        );
        var valid = OpenApi32.Value.Validate(document.ToJsonString(), results);
        Expect.That(!valid, "the document without openapi was accepted");
        var refused = new List<string>();
        foreach (var result in results.EnumerateResults())
        {
            if (!result.IsMatch && result.GetMessageText().Length > 0)
            {
                refused.Add(
                    result.GetDocumentEvaluationLocationText()
                        + " "
                        + result.GetSchemaEvaluationLocationText()
                );
            }
        }

        Expect.That(
            refused.Contains("/openapi /required"),
            "expected the refusal at /openapi by required, got: " + string.Join("; ", refused)
        );
    }

    private static JsonSchema Compile()
    {
        // format is an annotation, as the 2020-12 core says; the dialect and meta documents the schema
        // refers to come from Vendor/, and no reference is fetched from a file or over the network.
        var options = new JsonSchema.Options(
            additionalSchemaFiles:
            [
                new AdditionalSchemaFile(DialectId, Workspace.Vendor("openapi-3.2-dialect.json")),
                new AdditionalSchemaFile(MetaId, Workspace.Vendor("openapi-3.2-meta.json")),
            ],
            allowFileSystemAndHttpResolution: false,
            defaultDialect: JsonSchemaDialect.Draft202012,
            alwaysAssertFormat: false,
            additionalDocumentResolver: null
        );
        return JsonSchema.FromFile(Workspace.Vendor("openapi-3.2-schema.json"), options);
    }

    private static string Explain(bool valid, JsonSchemaResultsCollector results)
    {
        if (valid)
        {
            return "valid";
        }

        var parts = new List<string>();
        foreach (var result in results.EnumerateResults())
        {
            var message = result.GetMessageText();
            if (!result.IsMatch && message.Length > 0)
            {
                parts.Add(
                    result.GetDocumentEvaluationLocationText()
                        + " "
                        + result.GetSchemaEvaluationLocationText()
                        + " "
                        + message
                );
            }
        }

        return parts.Count == 0 ? "invalid with no details" : string.Join("\n", parts);
    }
}
