// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.IO;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// A project that sets <c>OpenTransportCatalogOutput</c> and <c>OpenTransportOpenApiOutput</c> writes
/// both files after compile, with no service running. Heavy: it builds a project.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class TargetsTests
{
    private static readonly string Targets = Path.Combine(
        Workspace.Root(),
        "src",
        "OpenTransport.Serialization.Generator",
        "build",
        "OpenTransport.Serialization.Generator.targets"
    );

    [Test]
    public void ABuildWritesTheCatalogAndTheOpenApiDocument()
    {
        var folder = Workspace.TempFolder("openapi-e2e");
        try
        {
            WriteProbe(folder);
            var result = Proc.Run(
                folder,
                "dotnet",
                "build",
                Path.Combine(folder, "Probe.csproj"),
                "-v:n",
                "--nologo"
            );
            Expect.That(result.Exit == 0, result.Output);
            var catalog = Path.Combine(folder, "wwwroot/help/v1/spec.json");
            var openapi = Path.Combine(folder, "wwwroot/help/v1/openapi.json");
            Expect.That(File.Exists(catalog), "catalog missing: " + result.Output);
            Expect.That(File.Exists(openapi), "openapi missing: " + result.Output);
            var text = File.ReadAllText(openapi);
            Expect.That(
                text.Contains("\"openapi\": \"3.2.0\"", System.StringComparison.Ordinal),
                text
            );
            Expect.That(
                text.Contains("\"Thing\"", System.StringComparison.Ordinal),
                "schema Thing"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void APathThatEscapesTheProjectIsRefused()
    {
        var folder = Workspace.TempFolder("openapi-escape");
        try
        {
            var root = Workspace.Root();
            File.WriteAllText(
                Path.Combine(folder, "Probe.csproj"),
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <GenerateDocumentationFile>false</GenerateDocumentationFile>
                    <OpenTransportCatalogTitle>Probe</OpenTransportCatalogTitle>
                    <OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>
                    <OpenTransportCatalogOutput>catalog.json</OpenTransportCatalogOutput>
                    <OpenTransportOpenApiOutput>../outside.json</OpenTransportOpenApiOutput>
                    <OpenTransportGenCommand>dotnet "{Workspace.ToolDll()}"</OpenTransportGenCommand>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{Path.Combine(
                    root,
                    "src",
                    "OpenTransport.Serialization",
                    "OpenTransport.Serialization.csproj"
                )}" />
                    <ProjectReference
                      Include="{Path.Combine(
                    root,
                    "src",
                    "OpenTransport.Serialization.Generator",
                    "OpenTransport.Serialization.Generator.csproj"
                )}"
                      OutputItemType="Analyzer"
                      ReferenceOutputAssembly="false"
                    />
                  </ItemGroup>
                  <Import Project="{Targets}" />
                </Project>
                """
            );
            File.WriteAllText(
                Path.Combine(folder, "Probe.cs"),
                """
                using System.Runtime.Serialization;

                namespace Probe;

                [DataContract]
                public sealed record Thing
                {
                    [DataMember]
                    public required int Value { get; init; }
                }
                """
            );
            var result = Proc.Run(
                folder,
                "dotnet",
                "build",
                Path.Combine(folder, "Probe.csproj"),
                "-v:n",
                "--nologo"
            );
            Expect.That(result.Exit != 0, "escape succeeded: " + result.Output);
            Expect.That(
                result.Output.Contains("OTG0009", System.StringComparison.Ordinal)
                    && result.Output.Contains(
                        "escapes the project directory",
                        System.StringComparison.Ordinal
                    ),
                result.Output
            );
            Expect.That(
                !File.Exists(Path.GetFullPath(Path.Combine(folder, "../outside.json"))),
                "wrote outside"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void WriteProbe(string folder)
    {
        var root = Workspace.Root();
        File.WriteAllText(
            Path.Combine(folder, "Probe.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <GenerateDocumentationFile>false</GenerateDocumentationFile>
                <OpenTransportCatalogTitle>Probe</OpenTransportCatalogTitle>
                <OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>
                <OpenTransportCatalogOutput>wwwroot/help/v1/spec.json</OpenTransportCatalogOutput>
                <OpenTransportOpenApiOutput>wwwroot/help/v1/openapi.json</OpenTransportOpenApiOutput>
                <OpenTransportOpenApiServers>/</OpenTransportOpenApiServers>
                <OpenTransportGenCommand>dotnet "{Workspace.ToolDll()}"</OpenTransportGenCommand>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{Path.Combine(
                root,
                "src",
                "OpenTransport.Serialization",
                "OpenTransport.Serialization.csproj"
            )}" />
                <ProjectReference
                  Include="{Path.Combine(
                root,
                "src",
                "OpenTransport.Serialization.Generator",
                "OpenTransport.Serialization.Generator.csproj"
            )}"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false"
                />
              </ItemGroup>
              <Import Project="{Targets}" />
            </Project>
            """
        );
        File.WriteAllText(
            Path.Combine(folder, "Probe.cs"),
            """
            using System.Runtime.Serialization;

            namespace Probe;

            [DataContract]
            public sealed record Thing
            {
                [DataMember]
                public required int Value { get; init; }
            }
            """
        );
    }

    private static (int Exit, string Output) Build(string folder, params string[] properties)
    {
        string[] arguments =
        [
            "build",
            Path.Combine(folder, "Probe.csproj"),
            "-v:n",
            "--nologo",
            .. properties,
        ];
        var result = Proc.Run(folder, "dotnet", arguments);
        return (result.Exit, result.Output);
    }

    // OpenTransport.NET-archive#114: the servers and the output path are inputs of the emit: changing either with no catalog change
    // runs the emit again, and the document matches.
    [Test]
    public void ChangingTheServersOrTheOutputPathRewritesTheDocument()
    {
        var folder = Workspace.TempFolder("openapi-inputs");
        try
        {
            WriteProbe(folder);
            var first = Build(folder);
            Expect.That(first.Exit == 0, first.Output);
            var openapi = Path.Combine(folder, "wwwroot/help/v1/openapi.json");
            Expect.That(
                !File.ReadAllText(openapi)
                    .Contains("https://api.example/", System.StringComparison.Ordinal),
                "the first document already names the new server"
            );

            var servers = Build(folder, "-p:OpenTransportOpenApiServers=https://api.example/");
            Expect.That(servers.Exit == 0, servers.Output);
            Expect.That(
                File.ReadAllText(openapi)
                    .Contains("https://api.example/", System.StringComparison.Ordinal),
                "a new servers value left the document stale: " + servers.Output
            );

            var moved = Build(folder, "-p:OpenTransportOpenApiOutput=wwwroot/help/v2/openapi.json");
            Expect.That(moved.Exit == 0, moved.Output);
            Expect.That(
                File.Exists(Path.Combine(folder, "wwwroot/help/v2/openapi.json")),
                "a new output path wrote nothing: " + moved.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
