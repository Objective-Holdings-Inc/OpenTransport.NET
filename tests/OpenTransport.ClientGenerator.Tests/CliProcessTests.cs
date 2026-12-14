// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The tool as a process, the way an app runs it: a config and a catalog in a folder inside the repository, one command,
/// a second run that changes no byte, and a project that compiles the output next to the S2 generator (warnings are
/// errors, the repository's analyzers on), runs it and gets the wire text back. Heavy: it builds a project. Run it through
/// the build runner.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class CliProcessTests
{
    private static string ToolDll()
    {
        var configuration = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
        )
            .Parent!
            .Name;
        var dll = Path.Combine(
            Workspace.Root(),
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

    private static (int Exit, string Output) Dotnet(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Nothing may outlive the run: no reused build node and no build server.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.Result + error.Result);
    }

    [Test]
    public void TheToolRunAsAProcessGeneratesTypesThatBuildAndRunNextToTheSerializationGenerator()
    {
        var folder = Workspace.TempFolder("process");
        try
        {
            File.WriteAllBytes(
                Path.Combine(folder, "notes.catalog.json"),
                Workspace.GoldenCatalog("notes")
            );
            File.WriteAllText(
                Path.Combine(folder, "opentransport.generator.json"),
                """{ "catalog": "notes.catalog.json", "output": "Contracts", "namespace": "Acme.Notes" }"""
            );
            var tool = ToolDll();
            var first = Dotnet(folder, tool, "generate");
            Expect.That(first.Exit == 0, first.Output);
            var files = Directory
                .GetFiles(Path.Combine(folder, "Contracts"), "*.g.cs")
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            Expect.That(files.Count == 9, "nine files");
            var before = files.ToDictionary(f => f, File.ReadAllBytes);
            var second = Dotnet(folder, tool, "generate");
            Expect.That(
                second.Exit == 0
                    && second.Output.Contains("0 written, 9 unchanged", StringComparison.Ordinal),
                second.Output
            );
            Expect.That(
                files.All(f => File.ReadAllBytes(f).AsSpan().SequenceEqual(before[f])),
                "a second run changed a byte"
            );

            var root = Workspace.Root();
            File.WriteAllText(
                Path.Combine(folder, "consumer.csproj"),
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{Path.Combine(
                    root,
                    "src",
                    "OpenTransport.Serialization",
                    "OpenTransport.Serialization.csproj"
                )}" />
                    <ProjectReference Include="{Path.Combine(
                    root,
                    "src",
                    "OpenTransport.Serialization.Generator",
                    "OpenTransport.Serialization.Generator.csproj"
                )}" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
                  </ItemGroup>
                </Project>
                """
            );
            File.WriteAllText(
                Path.Combine(folder, "Program.cs"),
                """
                using System;
                using System.Buffers;
                using System.Text;
                using Acme.Notes;
                using OpenTransport.Serialization;
                using OpenTransport.Serialization.Generated;

                var note = new Note
                {
                    Id = new Guid("00000000-0000-4000-8000-00000000000a"),
                    Attachments = new System.Collections.Generic.Dictionary<Guid, byte[]>(),
                    Body = null,
                    Level = Level.High,
                    Tags = ["a", "b"],
                    Title = "hello",
                };
                var buffer = new ArrayBufferWriter<byte>();
                if (NoteCodec.Json.Write(note, buffer) != WireReason.None)
                {
                    return 1;
                }

                Console.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
                if (NoteCodec.Json.Read(buffer.WrittenSpan, out var back) != WireReason.None || back is null || !back.Equals(note))
                {
                    return 2;
                }

                Console.WriteLine(back == note);
                return 0;
                """
            );
            var build = Dotnet(folder, "build", "consumer.csproj", "--nologo", "-v", "q", "-m:2");
            Expect.That(
                build.Exit == 0 && build.Output.Contains("0 Warning(s)", StringComparison.Ordinal),
                "the consumer does not build cleanly:\n" + build.Output
            );
            var run = Dotnet(folder, "run", "--no-build", "--project", "consumer.csproj");
            Expect.That(run.Exit == 0, "the consumer failed (" + run.Exit + "):\n" + run.Output);
            Expect.That(
                run.Output.Contains(
                    "{\"id\":\"00000000-0000-4000-8000-00000000000a\",\"attachments\":{},\"body\":null,\"level\":5,\"tags\":[\"a\",\"b\"],\"title\":\"hello\"}",
                    StringComparison.Ordinal
                ) && run.Output.Contains("True", StringComparison.Ordinal),
                run.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
