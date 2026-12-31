// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

/// <summary>
/// Writes an OpenAPI 3.2 document from a catalog of format 1.0 or 1.1. The bytes are deterministic: ordinal
/// keys, indent 2, <c>\n</c>, UTF-8 without a BOM.
/// </summary>
public static class OpenApiEmitter
{
    /// <summary>The OpenAPI version this emitter writes.</summary>
    public const string OpenApiVersion = "3.2.0";

    /// <summary>The JSON Schema dialect of OAS 3.2 Schema Objects.</summary>
    public const string JsonSchemaDialect = "https://spec.openapis.org/oas/3.2/dialect/2025-09-17";

    /// <summary>
    /// The largest document the emitter writes: 64 MiB, the output budget the generator also uses. A document that would
    /// be larger is refused with <c>document-size-limit</c>; this is the emitter's own limit, not one of OT-CAT-022.
    /// </summary>
    internal const long MaxDocumentBytes = 64L * 1024 * 1024;

    /// <summary>Emits the document from catalog JSON text.</summary>
    public static byte[] Emit(string catalogJson) => Emit(catalogJson, options: null);

    /// <summary>Emits the document from catalog JSON text and emit options.</summary>
    public static byte[] Emit(string catalogJson, OpenApiEmitOptions? options)
    {
        ArgumentNullException.ThrowIfNull(catalogJson);
        return Emit(Encoding.UTF8.GetBytes(catalogJson), options);
    }

    /// <summary>Emits the document from catalog UTF-8 bytes.</summary>
    public static byte[] Emit(ReadOnlySpan<byte> catalogUtf8) => Emit(catalogUtf8, options: null);

    /// <summary>Emits the document from catalog UTF-8 bytes and emit options.</summary>
    public static byte[] Emit(ReadOnlySpan<byte> catalogUtf8, OpenApiEmitOptions? options) =>
        EmitWithin(catalogUtf8, options, MaxDocumentBytes);

    // The emit with a given document budget. The public entry points use MaxDocumentBytes; a test reaches a limit that sits
    // behind that budget (the property total) by giving the emit a larger one, and asserts the limit's own message.
    internal static byte[] EmitWithBudget(string catalogJson, long documentBytes) =>
        EmitWithin(Encoding.UTF8.GetBytes(catalogJson), options: null, documentBytes);

    private static byte[] EmitWithin(
        ReadOnlySpan<byte> catalogUtf8,
        OpenApiEmitOptions? options,
        long documentBytes
    )
    {
        var catalog = Catalog.Parse(Encoding.UTF8.GetString(catalogUtf8));
        options ??= new OpenApiEmitOptions();
        var schemas = new SchemaBuilder(catalog, documentBytes);
        var components = schemas.Components();
        var paths = new PathBuilder(catalog, schemas);
        var document = Nodes.Obj(
            ("openapi", JsonValue.Create(OpenApiVersion)),
            ("jsonSchemaDialect", JsonValue.Create(JsonSchemaDialect)),
            (
                "info",
                Nodes.Obj(
                    ("title", JsonValue.Create(catalog.Title)),
                    ("version", JsonValue.Create(catalog.Version))
                )
            ),
            ("servers", Servers(options)),
            ("tags", TagsOrNull(paths.Tags())),
            ("paths", paths.Paths()),
            ("components", ComponentsWithSecurity(components)),
            (
                "x-opentransport",
                Nodes.Obj(
                    ("format", JsonValue.Create("1.0")),
                    ("document", JsonValue.Create("OpenTransport"))
                )
            )
        );
        try
        {
            return JsonUtf8.Write(document, documentBytes);
        }
        catch (InvalidOperationException e)
        {
            // Text of the catalog that is not valid UTF-16 (a lone surrogate in a name) cannot be written (#89).
            throw new OpenApiException(
                "invalid-catalog",
                "the catalog holds text that is not valid UTF-16: " + e.Message
            );
        }
    }

    private static JsonArray? Servers(OpenApiEmitOptions options)
    {
        if (options.Servers.Count == 0)
        {
            return null;
        }

        var servers = new JsonArray();
        foreach (var url in options.Servers)
        {
            Nodes.Push(servers, Nodes.Obj(("url", JsonValue.Create(url))));
        }

        return servers;
    }

    private static JsonArray? TagsOrNull(JsonArray tags) => tags.Count == 0 ? null : tags;

    private static JsonObject ComponentsWithSecurity(JsonObject components)
    {
        components["securitySchemes"] = Nodes.Obj(
            (
                "bearer",
                Nodes.Obj(
                    ("type", JsonValue.Create("http")),
                    ("scheme", JsonValue.Create("bearer"))
                )
            )
        );
        return components;
    }
}
