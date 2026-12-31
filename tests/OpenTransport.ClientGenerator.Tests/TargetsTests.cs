// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <c>tests/GenerateContracts.targets</c> passes every path to the tool as an argument and never pastes one into JSON (review
/// round 1, B4). The project below sits in a folder whose name holds a space, parentheses, an apostrophe and an ampersand, and
/// names its catalog with a Windows backslash (<c>data\notes.catalog.json</c>), the way a Windows checkout breaks a JSON
/// string (<c>D:\a\repo</c>: <c>\a</c> is no escape, <c>\n</c> is a line feed). Heavy: it builds a project; run it through the build runner.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class TargetsTests
{
    [Test]
    public void TheTargetsBuildAProjectInAnAwkwardFolderWithAWindowsStyleCatalogPath()
    {
        var root = Workspace.Root();
        // The copy's targets and projects only: the repository's own tests/GenerateContracts.targets would build the
        // repository's own src in place.
        var copy = ProbeSources.Folder(root);
        var src = Path.Combine(copy, "src");
        var temp = Workspace.TempFolder("targets");
        var folder = Path.Combine(temp, "odd dir (x86) o'neil & co");
        var data = Path.Combine(folder, "data");
        _ = Directory.CreateDirectory(data);
        try
        {
            File.WriteAllBytes(
                Path.Combine(data, "notes.catalog.json"),
                Workspace.GoldenCatalog("notes")
            );
            File.WriteAllText(
                Path.Combine(folder, "probe.csproj"),
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                    <ContractsCatalog>data\notes.catalog.json</ContractsCatalog>
                    <ContractsNamespace>Acme.Notes</ContractsNamespace>
                    <ContractsVisibility>internal</ContractsVisibility>
                    <OpenTransportSpec>{SpecLocator.Find()}</OpenTransportSpec>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{Path.Combine(
                    src,
                    "OpenTransport.Serialization",
                    "OpenTransport.Serialization.csproj"
                )}" />
                    <ProjectReference Include="{Path.Combine(
                    src,
                    "OpenTransport.Serialization.Generator",
                    "OpenTransport.Serialization.Generator.csproj"
                )}" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
                  </ItemGroup>
                  <Import Project="{Path.Combine(copy, "tests", "GenerateContracts.targets")}" />
                </Project>
                """
            );
            File.WriteAllText(
                Path.Combine(folder, "Program.cs"),
                """
                using System;
                using System.Buffers;
                using Acme.Notes;
                using OpenTransport.Serialization;
                using OpenTransport.Serialization.Generated;

                var buffer = new ArrayBufferWriter<byte>();
                var reason = CircleCodec.Json.Write(new Circle { Radius = 3 }, buffer);
                Console.WriteLine(reason);
                return reason == WireReason.None ? 0 : 1;
                """
            );
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (
                var argument in new[] { "build", "probe.csproj", "--nologo", "-v", "q", "-m:2" }
            )
            {
                start.ArgumentList.Add(argument);
            }

            using var process = ProbeProcess.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            ProbeProcess.Finish(process, output, error, "dotnet build probe.csproj");
            var text = output.Result + error.Result;
            Expect.That(
                process.ExitCode == 0 && text.Contains("0 Warning(s)", StringComparison.Ordinal),
                "the build failed:\n" + text
            );
            Expect.That(
                Directory.GetFiles(folder, "Circle.g.cs", SearchOption.AllDirectories).Length == 1,
                "the types were generated into the project"
            );
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}
