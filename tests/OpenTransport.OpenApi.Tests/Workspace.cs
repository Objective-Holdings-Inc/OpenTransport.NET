// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;

namespace OpenTransport.OpenApi.Tests;

internal static class Workspace
{
    internal static string Root()
    {
        for (
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            folder is not null;
            folder = folder.Parent
        )
        {
            if (File.Exists(Path.Combine(folder.FullName, "OpenTransport.NET.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException(
            "No OpenTransport.NET.slnx above " + AppContext.BaseDirectory
        );
    }

    internal static string Golden(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", name + ".catalog.json"));

    internal static string Vendor(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Vendor", name);

    internal static JsonNode Emit(string catalog, OpenApiEmitOptions? options = null)
    {
        var bytes = OpenApiEmitter.Emit(catalog, options);
        return JsonNode.Parse(Encoding.UTF8.GetString(bytes))
            ?? throw new InvalidOperationException("emitter wrote empty JSON");
    }

    internal static string TempFolder(string purpose)
    {
        var folder = Path.Combine(
            Root(),
            "artifacts",
            "s7-tests",
            purpose + "-" + Guid.NewGuid().ToString("N")
        );
        _ = Directory.CreateDirectory(folder);
        return folder;
    }

    internal static string ToolDll()
    {
        var configuration = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
        )
            .Parent!
            .Name;
        var dll = Path.Combine(
            Root(),
            "src",
            "OpenTransport.ClientGenerator",
            "bin",
            configuration,
            "net11.0",
            "OpenTransport.ClientGenerator.dll"
        );
        Expect.That(File.Exists(dll), "the tool is not built: " + dll);
        return dll;
    }
}
