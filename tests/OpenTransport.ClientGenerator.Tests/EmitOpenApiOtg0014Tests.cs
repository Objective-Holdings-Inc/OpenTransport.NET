// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Asserts the <c>OTG0014</c> exit path of <c>emit-openapi</c> when the catalog check accepts a catalog that
/// <c>OpenApiEmitter</c> refuses (#58 item 1), and that <c>--servers</c> values pass through verbatim without path
/// resolution (#58 item 3).
/// </summary>
internal sealed class EmitOpenApiOtg0014Tests
{
    [Test]
    public void EmitterRefusalReportsOtg0014AndWritesNothing()
    {
        // A chain of 513 closings from one use site passes CatalogReader.Read (limit 16,384)
        // and hits OpenApiEmitter's per-use-site bound (512), exercising OTG0014.
        const int Links = 513;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1.0" }, "types": [ """
        );
        for (var i = 1; i < Links; i++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "T{{i}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "next", "type": "T{{i + 1}}<T>", "position": 0 }] },"""
            );
        }

        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "T{{Links}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T", "position": 0 }] } ], "services": [], "closedUses": ["T1<int32>"] }"""
        );

        var folder = Workspace.TempFolder("emit-openapi-otg0014");
        try
        {
            var catalogPath = Path.Combine(folder, "chain.catalog.json");
            var outputPath = Path.Combine(folder, "chain.openapi.json");
            File.WriteAllText(catalogPath, catalog.ToString());

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = GeneratorCli.Run(
                ["emit-openapi", "--catalog", catalogPath, "--output", outputPath],
                stdout,
                stderr,
                folder
            );

            Expect.That(exit == GeneratorCli.REFUSED, $"exit {exit}: {stderr}");
            Expect.That(
                stderr.ToString().Contains("OTG0014", StringComparison.Ordinal)
                    && stderr
                        .ToString()
                        .Contains("generic-instantiation-limit", StringComparison.Ordinal),
                stderr.ToString()
            );
            Expect.That(!File.Exists(outputPath), "a document was written");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ServersOptionWritesExactUrls()
    {
        var folder = Workspace.TempFolder("emit-openapi-servers");
        try
        {
            var catalogPath = Path.Combine(folder, "minimal.catalog.json");
            var outputPath = Path.Combine(folder, "minimal.openapi.json");
            File.WriteAllBytes(catalogPath, Workspace.SpecCatalog("minimal"));

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = GeneratorCli.Run(
                [
                    "emit-openapi",
                    "--catalog",
                    catalogPath,
                    "--output",
                    outputPath,
                    "--servers",
                    "https://api.example.invalid/v1;https://backup.example.invalid/v1",
                ],
                stdout,
                stderr,
                folder
            );

            Expect.That(exit == GeneratorCli.OK, stderr.ToString());
            var doc = JsonNode.Parse(File.ReadAllText(outputPath))!.AsObject();
            var servers = doc["servers"]!.AsArray();
            Expect.That(servers.Count == 2, servers.ToJsonString());
            Expect.That(
                servers[0]!["url"]!.GetValue<string>() == "https://api.example.invalid/v1",
                servers.ToJsonString()
            );
            Expect.That(
                servers[1]!["url"]!.GetValue<string>() == "https://backup.example.invalid/v1",
                servers.ToJsonString()
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
