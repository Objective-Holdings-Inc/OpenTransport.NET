// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// The two packages as a consumer gets them: the runtime <c>OpenTransport.Serialization</c> with no analyzer in it, and the
/// analyzer-only <c>OpenTransport.Serialization.Generator</c>. Both are packed into a folder of the repository (never
/// published), and a project that references the two packages from that folder builds and runs a generated codec. Run
/// this test through the build runner like any heavy job: it packs and builds.
/// </summary>
internal sealed class PackageTests
{
    private static string Root()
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

    private static string Run(string folder, params string[] arguments)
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

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, $"dotnet {string.Join(' ', arguments)}");
        var text = output.Result + error.Result;
        Expect.That(
            process.ExitCode == 0,
            "dotnet " + string.Join(' ', arguments) + " failed:\n" + text
        );
        return text;
    }

    [Test]
    public void TheGeneratorIsItsOwnAnalyzerOnlyPackageAndTheRuntimePackageCarriesNone()
    {
        // The packing and the consumer run in this process's copy of the repository, never in the repository itself.
        var root = ProbeSources.Folder(Root());
        var version = File.ReadAllText(Path.Combine(root, "VERSION")).Trim();
        var packages = Path.Combine(root, "artifacts", "test-packages");
        var consumer = Path.Combine(root, "artifacts", "test-consumer");
        foreach (var folder in new[] { packages, consumer })
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        Directory.CreateDirectory(packages);
        Directory.CreateDirectory(consumer);
        foreach (
            var project in new[]
            {
                "OpenTransport.Serialization",
                "OpenTransport.Serialization.Generator",
            }
        )
        {
            _ = Run(
                root,
                "pack",
                Path.Combine("src", project, project + ".csproj"),
                "-c",
                "Release",
                "-o",
                packages,
                "--nologo",
                "-v",
                "q"
            );
        }

        var runtimeEntries = Entries(
            Path.Combine(packages, $"OpenTransport.Serialization.{version}.nupkg")
        );
        Expect.That(
            runtimeEntries.All(e => !e.StartsWith("analyzers/", StringComparison.Ordinal)),
            "the runtime package carries an analyzer: " + string.Join(", ", runtimeEntries)
        );
        Expect.That(
            runtimeEntries.Contains("lib/net11.0/OpenTransport.Serialization.dll"),
            "the runtime dll"
        );

        var generatorPackage = Path.Combine(
            packages,
            $"OpenTransport.Serialization.Generator.{version}.nupkg"
        );
        var generatorEntries = Entries(generatorPackage);
        Expect.That(
            generatorEntries.Contains(
                "analyzers/dotnet/cs/OpenTransport.Serialization.Generator.dll"
            ) && generatorEntries.All(e => !e.StartsWith("lib/", StringComparison.Ordinal)),
            "the generator package is analyzer-only: " + string.Join(", ", generatorEntries)
        );
        Expect.That(
            generatorEntries.Contains("build/OpenTransport.Serialization.Generator.targets"),
            "the catalog options and the extract target ship in the package: "
                + string.Join(", ", generatorEntries)
        );
        using (var archive = ZipFile.OpenRead(generatorPackage))
        {
            using var reader = new StreamReader(
                archive.GetEntry("OpenTransport.Serialization.Generator.nuspec")!.Open()
            );
            var nuspec = reader.ReadToEnd();
            Expect.That(
                nuspec.Contains(
                    "<developmentDependency>true</developmentDependency>",
                    StringComparison.Ordinal
                ),
                "a development dependency"
            );
            Expect.That(
                !nuspec.Contains("<dependencies>", StringComparison.Ordinal),
                "no dependencies"
            );
            Expect.That(
                nuspec.Contains(
                    "<license type=\"file\">LICENSE.md</license>",
                    StringComparison.Ordinal
                )
                    && nuspec.Contains(
                        "<requireLicenseAcceptance>true</requireLicenseAcceptance>",
                        StringComparison.Ordinal
                    )
                    && generatorEntries.Contains("LICENSE.md"),
                "the licence file is declared, packed and must be accepted"
            );
        }

        File.WriteAllText(
            Path.Combine(consumer, "consumer.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <GenerateDocumentationFile>false</GenerateDocumentationFile>
                <OpenTransportCatalog>true</OpenTransportCatalog>
                <OpenTransportCatalogTitle>Hello API</OpenTransportCatalogTitle>
                <OpenTransportCatalogVersion>3.4</OpenTransportCatalogVersion>
                <RestoreSources>{packages};https://api.nuget.org/v3/index.json</RestoreSources>
                <RestorePackagesPath>{Path.Combine(consumer, "restored")}</RestorePackagesPath>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="OpenTransport.Serialization" Version="{version}" />
                <PackageReference Include="OpenTransport.Serialization.Generator" Version="{version}" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """
        );
        File.WriteAllText(
            Path.Combine(consumer, "Program.cs"),
            """
            using System;
            using System.Buffers;
            using System.Runtime.Serialization;
            using System.Text;
            using OpenTransport.Serialization;
            using OpenTransport.Serialization.Generated;
            using Consumer.Contracts;

            var buffer = new ArrayBufferWriter<byte>();
            var reason = HelloCodec.Json.Write(new Hello { Name = "world", Count = 2 }, buffer);
            Console.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
            Console.WriteLine(OpenTransportCatalog.Json.Split('\n')[2]);
            return reason == WireReason.None ? 0 : 1;

            namespace Consumer.Contracts
            {
                [DataContract]
                internal sealed record Hello
                {
                    [DataMember]
                    public required string Name { get; init; }

                    [DataMember]
                    public required int Count { get; init; }
                }
            }
            """
        );
        var output = Run(
            consumer,
            "run",
            "--project",
            Path.Combine(consumer, "consumer.csproj"),
            "-v",
            "q",
            "--nologo"
        );
        Expect.That(
            output.Contains("{\"count\":2,\"name\":\"world\"}", StringComparison.Ordinal),
            output
        );
        // the options reach the generator through the targets file of the package, with no import by hand
        Expect.That(
            output.Contains(
                "\"info\": { \"title\": \"Hello API\", \"version\": \"3.4\" },",
                StringComparison.Ordinal
            ),
            output
        );
    }

    private static string[] Entries(string package)
    {
        using var archive = ZipFile.OpenRead(package);
        return [.. archive.Entries.Select(e => e.FullName)];
    }
}
