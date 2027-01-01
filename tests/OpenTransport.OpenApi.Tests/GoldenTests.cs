// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

internal sealed class GoldenTests
{
    [Test]
    public void NotesCatalogWritesOpenApi32WithNamedSchemas()
    {
        var doc = Workspace.Emit(Workspace.Golden("notes"));
        Expect.That(doc["openapi"]!.GetValue<string>() == "3.2.0", "openapi");
        var schemas = doc["components"]!["schemas"]!.AsObject();
        foreach (
            var name in new[]
            {
                "Note",
                "Page",
                "Page_Note",
                "Shape",
                "Circle",
                "Level",
                "Permission",
                "Problem",
                "ProblemError",
            }
        )
        {
            Expect.That(schemas[name] is not null, "missing schema " + name);
        }

        Expect.That(
            schemas["Level"]!["x-enum-varnames"] is JsonArray names
                && names.Any(n => n!.GetValue<string>() == "high"),
            "enum varnames"
        );
        Expect.That(
            schemas["Permission"]!["x-opentransport-kind"]!.GetValue<string>() == "flags",
            "flags"
        );
        Expect.That(schemas["Shape"]!["oneOf"] is JsonArray, "union oneOf");
        Expect.That(
            schemas["Shape"]!["discriminator"]!["propertyName"]!.GetValue<string>() == "$type",
            "discriminator"
        );
        Expect.That(
            schemas["Note"]!["required"]!.AsArray().Any(n => n!.GetValue<string>() == "id"),
            "required members"
        );
        Expect.That(
            schemas["Note"]!["additionalProperties"]!.GetValue<bool>() == false,
            "additionalProperties"
        );
        var attachments = schemas["Note"]!["properties"]!["attachments"]!.AsObject();
        Expect.That(attachments["propertyNames"] is not null, "uuid map propertyNames");
        var body = schemas["Note"]!["properties"]!["body"]!.AsObject();
        Expect.That(body["anyOf"] is JsonArray any && any.Count == 2, "nullable anyOf");
    }

    [Test]
    public void NoInjectedServersOmitsServersAndNamesNoHostOrPort()
    {
        // The document needs no host or port (issue 74): servers come from the injected
        // OpenTransportOpenApiServers or are omitted.
        foreach (var name in new[] { "notes", "shapes" })
        {
            var doc = Workspace.Emit(Workspace.Golden(name));
            Expect.That(doc["servers"] is null, name + " emitted servers nobody injected");
            var text = doc.ToJsonString();
            Expect.That(
                !text.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                    && !text.Contains("127.0.0.1", StringComparison.Ordinal),
                name + " names a default host"
            );
        }
    }

    [Test]
    public void ShapesCatalogProjectsUnaryAndStreamsAndLeavesDuplexUnprojected()
    {
        var doc = Workspace.Emit(
            Workspace.Golden("shapes"),
            new OpenApiEmitOptions { Servers = ["https://example.test"] }
        );
        Expect.That(
            doc["servers"]![0]!["url"]!.GetValue<string>() == "https://example.test",
            "servers"
        );
        var paths = doc["paths"]!.AsObject();
        Expect.That(paths["/v1/notes/get/{id}"]!["get"] is JsonObject, "unary GET");
        Expect.That(paths["/v1/notes/get/{id}"]!["get"]!["requestBody"] is null, "GET has no body");
        Expect.That(
            paths["/v1/notes/patch/{id}"]!["patch"]!["requestBody"]!["content"]!["application/json"]
                is not null,
            "PATCH json body"
        );
        var watch = paths["/v1/notes/watch/{id}"]!["post"]!.AsObject();
        var watchFrames = watch["responses"]!["200"]!["content"]![
            "application/vnd.opentransport.json-frames"
        ]!.AsObject();
        Expect.That(
            watchFrames["x-opentransport-frames"]!["item"] is not null,
            "server-stream frames"
        );
        Expect.That(watchFrames["schema"] is null, "frames media type has no schema");
        Expect.That(
            watch["requestBody"]!["content"]!["application/json"] is not null,
            "server-stream request is json"
        );
        var ingest = paths["/v1/notes/ingest"]!["post"]!.AsObject();
        var ingestFrames = ingest["requestBody"]!["content"]![
            "application/vnd.opentransport.json-frames"
        ]!.AsObject();
        Expect.That(ingestFrames["schema"] is null, "client-stream frames have no schema");
        Expect.That(
            ingest["requestBody"]!["content"]!["application/vnd.opentransport.msgpack-frames"]
                is not null,
            "client-stream frames request"
        );
        Expect.That(
            ingest["responses"]!["200"]!["content"]!["application/json"] is not null,
            "client-stream response is json"
        );
        var open = paths["/v1/notes/open/{id}"]!.AsObject();
        Expect.That(open["get"] is null && open["post"] is null, "duplex has no method");
        Expect.That(
            open["x-opentransport"]!["sessionKey"]!.GetValue<string>() == "v1/notes/open/{id}",
            "duplex session key"
        );
        Expect.That(
            open["x-opentransport"]!["shape"]!.GetValue<string>() == "duplex",
            "duplex shape"
        );
        var push = paths["/v1/notes/changed"]!.AsObject();
        Expect.That(push["get"] is null, "push has no method");
        Expect.That(
            push["x-opentransport"]!["sessionKey"]!.GetValue<string>() == "v1/notes/changed",
            "push session key"
        );
        Expect.That(paths["/v1/notes/client"] is null, "client channel is not a path");
        var get = paths["/v1/notes/get/{id}"]!["get"]!.AsObject();
        Expect.That(get["operationId"]!.GetValue<string>() == "Notes_Notes_Get", "operationId");
        Expect.That(get["responses"]!["405"] is null, "405 is not listed");
        Expect.That(get["responses"]!["200"] is not null, "200 success");
        Expect.That(get["responses"]!["400"] is not null, "implied 400");
        Expect.That(get["responses"]!["500"] is not null, "implied 500");
        Expect.That(get["responses"]!["503"] is not null, "implied 503");
        Expect.That(get["security"] is JsonArray, "bearer on the operation");
        Expect.That(
            get["x-roles"]!.AsArray().Any(n => n!.GetValue<string>() == "reader"),
            "x-roles"
        );
        Expect.That(
            paths["/v1/ping"]!["get"]!["operationId"]!.GetValue<string>() == "Notes_Ping",
            "service op"
        );
        Expect.That(
            doc["components"]!["schemas"]!["QueryResultDto_ContactDto_ContactFields"] is not null,
            "closed generic name"
        );
        Expect.That(
            doc["components"]!["schemas"]!["Page_Note"]!["x-opentransport-generic"]![
                "template"
            ]!.GetValue<string>() == "Page",
            "generic template link"
        );
    }

    [Test]
    public void UnsupportedFormatIsRefused()
    {
        try
        {
            _ = OpenApiEmitter.Emit(
                """{"format":"0.9","info":{"title":"x","version":"1.0"},"types":[],"services":[]}"""u8
            );
            throw new InvalidOperationException("unsupported format was accepted");
        }
        catch (OpenApiException e)
        {
            Expect.That(e.Code == "unsupported-format", e.Code);
        }
    }
}
