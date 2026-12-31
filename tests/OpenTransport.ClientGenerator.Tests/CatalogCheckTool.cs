// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The spec repository's <c>tools/CatalogCheck</c> as a process: the reference check of a whole catalog. It is built
/// once per test process, from a <c>git archive</c> of the committed spec checkout (found as the vectors are:
/// <c>OPENTRANSPORT_SPEC</c>, else the sibling checkout). The build runs in this process's copy of the repository
/// (<see cref="ProbeSources"/>), in its ignored artifacts folder. The spec checkout is only read.
/// </summary>
internal static class CatalogCheckTool
{
    private static readonly Lazy<(string Dll, string Schema)> _tool = new(Prepare);

    /// <summary>The findings of <c>CatalogCheck file</c> for the catalog text: exit code and output; exit 0 is a catalog the reference check accepts.</summary>
    internal static (int Exit, string Output) Check(string catalog)
    {
        var (dll, schema) = _tool.Value;
        var folder = Workspace.TempFolder("catalogcheck");
        try
        {
            var path = Path.Combine(folder, "catalog.json");
            File.WriteAllText(path, catalog);
            return Run(folder, "dotnet", dll, "file", path, "--schema", schema);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static (string Dll, string Schema) Prepare()
    {
        var spec = SpecLocator.Find();
        var commit = Run(spec, "git", "rev-parse", "HEAD");
        Expect.That(commit.Exit == 0, "git rev-parse HEAD in the spec checkout: " + commit.Output);
        var sha = commit.Output.Trim();
        // In this process's copy of the repository: two test processes that built the same commit's tool in one
        // shared folder would write its obj files at the same time.
        var folder = Path.Combine(ProbeSources.Folder(Workspace.Root()), "catalogcheck", sha);
        var dll = FindDll(folder);
        if (dll is null)
        {
            // the checkout is archived at its committed state, so a half-edited working tree cannot change the reference
            _ = Directory.CreateDirectory(folder);
            var tar = Path.Combine(folder, "spec.tar");
            var archive = Run(spec, "git", "archive", "--format=tar", "-o", tar, sha);
            Expect.That(archive.Exit == 0, "git archive: " + archive.Output);
            TarFile.ExtractToDirectory(tar, folder, overwriteFiles: true);
            File.Delete(tar);
            var build = Run(
                Path.Combine(folder, "tools", "CatalogCheck"),
                "dotnet",
                "build",
                "CatalogCheck.csproj",
                "-c",
                "Release",
                "-v",
                "q",
                "--nologo",
                "-m:2"
            );
            Expect.That(build.Exit == 0, "building CatalogCheck: " + build.Output);
            dll = FindDll(folder);
            Expect.That(dll is not null, "CatalogCheck.dll was not built in " + folder);
        }

        return (dll!, Path.Combine(folder, "spec", "catalog.schema.json"));
    }

    private static string? FindDll(string folder)
    {
        var bin = Path.Combine(folder, "tools", "CatalogCheck", "bin");
        return Directory.Exists(bin)
            ? Directory
                .EnumerateFiles(bin, "CatalogCheck.dll", SearchOption.AllDirectories)
                .FirstOrDefault()
            : null;
    }

    internal static (int Exit, string Output) Run(
        string folder,
        string program,
        params string[] arguments
    )
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, $"{program} {string.Join(' ', arguments)}");
        return (process.ExitCode, output.Result + error.Result);
    }
}
