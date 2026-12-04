using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Json.Schema;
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
    [Test]
    [Arguments("notes")]
    [Arguments("shapes")]
    public void EmittedDocumentMatchesOpenApi32Schema(string catalog)
    {
        var bytes = OpenApiEmitter.Emit(
            Workspace.Golden(catalog),
            new OpenApiEmitOptions { Servers = ["/"] }
        );
        var instance = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!;
        var schema = Load("openapi-3.2-schema.json");
        Register(
            "https://spec.openapis.org/oas/3.2/dialect/2025-09-17",
            "openapi-3.2-dialect.json"
        );
        Register("https://spec.openapis.org/oas/3.2/meta/2025-09-17", "openapi-3.2-meta.json");
        var result = schema.Evaluate(
            instance,
            new EvaluationOptions { OutputFormat = OutputFormat.List }
        );
        Expect.That(result.IsValid, Explain(result));
    }

    private static JsonSchema Load(string file) => JsonSchema.FromFile(Workspace.Vendor(file));

    private static void Register(string id, string file)
    {
        var schema = Load(file);
        SchemaRegistry.Global.Register(new Uri(id), schema);
    }

    private static string Explain(EvaluationResults result)
    {
        if (result.IsValid)
        {
            return "valid";
        }

        var parts = new System.Collections.Generic.List<string>();
        Collect(result, parts);
        return parts.Count == 0 ? "invalid with no details" : string.Join("\n", parts);
    }

    private static void Collect(
        EvaluationResults result,
        System.Collections.Generic.List<string> parts
    )
    {
        if (result.HasErrors && result.Errors is not null)
        {
            foreach (var error in result.Errors)
            {
                parts.Add(result.InstanceLocation + " " + error);
            }
        }

        if (!result.HasDetails)
        {
            return;
        }

        foreach (var nested in result.Details.Where(d => !d.IsValid))
        {
            Collect(nested, parts);
        }
    }
}
