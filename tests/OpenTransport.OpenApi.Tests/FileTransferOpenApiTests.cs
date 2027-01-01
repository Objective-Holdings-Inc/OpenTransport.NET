// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>OpenAPI projection of catalog <c>file-download</c> / <c>file-upload</c> shapes.</summary>
internal sealed class FileTransferOpenApiTests
{
    private const string Catalog = """
        {
          "format": "1.1",
          "info": { "title": "Files", "version": "1.0" },
          "types": [
            {
              "namespace": "Contracts.Files",
              "name": "Note",
              "entry": "object",
              "members": [{ "name": "text", "type": "string", "position": 0 }]
            },
            {
              "namespace": "Contracts.Files",
              "name": "Receipt",
              "entry": "object",
              "members": [{ "name": "ok", "type": "boolean", "position": 0 }]
            }
          ],
          "services": [
            {
              "id": "files",
              "pattern": "v1",
              "mount": "files/.well-known/files",
              "security": { "roles": ["User"] },
              "operations": [
                {
                  "name": "Get",
                  "pattern": "get/{id}",
                  "shape": "file-download",
                  "method": "GET",
                  "transports": ["rest", "websocket", "webtransport"],
                  "parameters": [{ "name": "id", "type": "uuid" }],
                  "problems": [404],
                  "file": { "mediaTypes": ["application/pdf"], "maxBytes": 1024 }
                },
                {
                  "name": "Upload",
                  "pattern": "upload",
                  "shape": "file-upload",
                  "method": "POST",
                  "transports": ["rest", "websocket", "webtransport"],
                  "parameters": [],
                  "request": "Contracts.Files.Note",
                  "response": "Contracts.Files.Receipt",
                  "problems": [413],
                  "file": {
                    "mediaTypes": ["application/pdf"],
                    "maxFileBytes": 1024,
                    "maxTotalBytes": 1024,
                    "minFiles": 1,
                    "maxFiles": 2
                  }
                }
              ]
            }
          ]
        }
        """;

    [Test]
    public void FileDownloadAndUploadAppearInOpenApiPaths()
    {
        var doc = Workspace.Emit(Catalog);
        Expect.That(doc["openapi"]!.GetValue<string>() == "3.2.0", "openapi");
        var paths = doc["paths"]!.AsObject();
        Expect.That(paths.Count > 0, "paths");

        var download = paths
            .SelectMany(p => p.Value!.AsObject())
            .FirstOrDefault(op =>
                op.Value is JsonObject body
                && body["x-opentransport"]?["shape"]?.GetValue<string>() == "file-download"
            );
        Expect.That(download.Value is not null, "file-download operation missing");
        Expect.That(
            download.Value!["responses"]!["200"]!["headers"] is JsonObject,
            "file-download success headers"
        );

        var upload = paths
            .SelectMany(p => p.Value!.AsObject())
            .FirstOrDefault(op =>
                op.Value is JsonObject body
                && body["x-opentransport"]?["shape"]?.GetValue<string>() == "file-upload"
            );
        Expect.That(upload.Value is not null, "file-upload operation missing");
        Expect.That(
            upload.Value!["requestBody"] is JsonObject,
            "file-upload requestBody (framed FilePart)"
        );
    }
}
