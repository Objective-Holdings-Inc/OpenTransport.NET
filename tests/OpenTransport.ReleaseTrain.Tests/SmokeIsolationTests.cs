// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// The consumer smoke of <c>Scripts/PackAll.cs</c> runs with a dotnet home of its own. <c>dotnet tool install</c> keeps
/// one entry per tool id and version in the tool-resolver cache of the dotnet home; an entry left by an earlier run of
/// the same version points at a folder that is gone, and <c>dotnet tool run</c> then answers "Run dotnet tool restore".
/// Heavy: it packs the client generator and runs the smoke up to the build of the consumer.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class SmokeIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(15);

    [Test]
    public void AStaleToolResolverCacheEntryOfTheOuterDotnetHomeDoesNotReachTheSmoke()
    {
        var root = RepositoryRoot();
        var scratch = Path.Combine(
            Path.GetTempPath(),
            "ot-smoke-isolation-" + Guid.NewGuid().ToString("N")[..12]
        );
        var version = "0.0.0-smoke." + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var packages = Path.Combine(scratch, "packages");
            var packed = Run(
                root,
                new Dictionary<string, string>(),
                "pack",
                Path.Combine(
                    root,
                    "src",
                    "OpenTransport.ClientGenerator",
                    "OpenTransport.ClientGenerator.csproj"
                ),
                "-c",
                "Release",
                "-o",
                packages,
                "--artifacts-path",
                Path.Combine(scratch, "build"),
                $"-p:Version={version}",
                "--nologo"
            );
            Expect.That(packed.Exit == 0, packed.Output);

            // The outer dotnet home holds a cache entry for this tool id and version whose executable does not exist.
            var outerHome = Path.Combine(scratch, "outer-home");
            var cache = Path.Combine(outerHome, ".dotnet", "toolResolverCache", "1");
            Directory.CreateDirectory(cache);
            var gone = Path.Combine(scratch, "gone", "OpenTransport.ClientGenerator.dll");
            File.WriteAllText(
                Path.Combine(cache, "opentransport.clientgenerator"),
                "[{\"Version\":\""
                    + version
                    + "\",\"TargetFramework\":\"net11.0\",\"RuntimeIdentifier\":\"any\",\"Name\":\"opentransport-gen\",\"Runner\":\"dotnet\",\"PathToExecutable\":\""
                    + gone.Replace("\\", "\\\\", StringComparison.Ordinal)
                    + "\"}]"
            );

            var smoke = Run(
                root,
                new Dictionary<string, string> { ["DOTNET_CLI_HOME"] = outerHome },
                "Scripts/PackAll.cs",
                "--smoke-only",
                packages,
                version
            );

            // The folder holds only the client generator, so the smoke ends at the build of the consumer, whose
            // other packages are missing. Getting that far means the packed opentransport-gen ran.
            Expect.That(
                smoke.Exit == 1
                    && smoke.Output.Contains("opentransport-gen: ", StringComparison.Ordinal)
                    && smoke.Output.Contains(" file(s) in ", StringComparison.Ordinal),
                smoke.Output
            );
            Expect.That(
                !smoke.Output.Contains("dotnet tool restore", StringComparison.Ordinal),
                smoke.Output
            );
            Expect.That(
                smoke.Output.Contains(
                    "The package consumer failed to build.",
                    StringComparison.Ordinal
                ),
                smoke.Output
            );
        }
        finally
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static string RepositoryRoot()
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "OpenTransport.NET.slnx")))
            {
                return dir;
            }
        }

        throw new InvalidOperationException(
            "OpenTransport.NET.slnx was not found above the test output folder."
        );
    }

    private static (int Exit, string Output) Run(
        string directory,
        Dictionary<string, string> environment,
        params string[] arguments
    )
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(Limit))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException(
                $"dotnet {string.Join(' ', arguments)} ran longer than {Limit}."
            );
        }

        process.WaitForExit();
        return (process.ExitCode, output.Result + error.Result);
    }
}
