// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    // The copy's targets: the repository's own would reach the repository's src in place.
    private static string Targets() =>
        Path.Combine(
            ProbeSources.Src(Workspace.Root()),
            "OpenTransport.Serialization.Generator",
            "build",
            "OpenTransport.Serialization.Generator.targets"
        );

    private static string ServerTargets() =>
        Path.Combine(
            ProbeSources.Src(Workspace.Root()),
            "OpenTransport.Server.Generator",
            "build",
            "OpenTransport.Server.Generator.targets"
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
                text.Contains("\"Probe.Thing\"", System.StringComparison.Ordinal),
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
            var src = ProbeSources.Src(Workspace.Root());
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
                    src,
                    "OpenTransport.Serialization",
                    "OpenTransport.Serialization.csproj"
                )}" />
                    <ProjectReference
                      Include="{Path.Combine(
                    src,
                    "OpenTransport.Serialization.Generator",
                    "OpenTransport.Serialization.Generator.csproj"
                )}"
                      OutputItemType="Analyzer"
                      ReferenceOutputAssembly="false"
                    />
                  </ItemGroup>
                  <Import Project="{Targets()}" />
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

    private static void WriteProbe(
        string folder,
        string? catalogOutput = "wwwroot/help/v1/spec.json",
        string openApiOutput = "wwwroot/help/v1/openapi.json"
    )
    {
        WriteProject(
            folder,
            Targets(),
            Path.Combine(
                ProbeSources.Src(Workspace.Root()),
                "OpenTransport.Serialization.Generator",
                "OpenTransport.Serialization.Generator.csproj"
            ),
            catalogOutput,
            openApiOutput
        );
    }

    private static void WriteServerProbe(
        string folder,
        string catalogOutput = "docs/catalog.json",
        string openApiOutput = "docs/openapi.json"
    )
    {
        WriteProject(
            folder,
            ServerTargets(),
            Path.Combine(
                ProbeSources.Src(Workspace.Root()),
                "OpenTransport.Server.Generator",
                "OpenTransport.Server.Generator.csproj"
            ),
            catalogOutput,
            openApiOutput
        );
    }

    private static void WriteProject(
        string folder,
        string targets,
        string generator,
        string? catalogOutput,
        string openApiOutput
    )
    {
        var src = ProbeSources.Src(Workspace.Root());
        var catalogProperty = catalogOutput is null
            ? ""
            : $"\n                <OpenTransportCatalogOutput>{catalogOutput}</OpenTransportCatalogOutput>";
        File.WriteAllText(
            Path.Combine(folder, "Probe.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <GenerateDocumentationFile>false</GenerateDocumentationFile>
                <OpenTransportCatalogTitle>Probe</OpenTransportCatalogTitle>
                <OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>{catalogProperty}
                <OpenTransportOpenApiOutput>{openApiOutput}</OpenTransportOpenApiOutput>
                <OpenTransportOpenApiServers>/</OpenTransportOpenApiServers>
                <OpenTransportGenCommand>dotnet "{Workspace.ToolDll()}"</OpenTransportGenCommand>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{Path.Combine(
                src,
                "OpenTransport.Serialization",
                "OpenTransport.Serialization.csproj"
            )}" />
                <ProjectReference
                  Include="{generator}"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false"
                />
              </ItemGroup>
              <Import Project="{targets}" />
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

    // OpenTransport.NET-archive#114: the servers and the output path are inputs of the emit: changing either with no
    // catalog change runs the emit again, and the document matches.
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

    [Test]
    public void GetTargetsReturnTheEmittedDocumentsAndContentIsCopied()
    {
        var folder = Workspace.TempFolder("openapi-get");
        try
        {
            WriteProbe(
                folder,
                catalogOutput: "docs/catalog.json",
                openApiOutput: "docs/openapi.json"
            );
            var first = Build(folder);
            Expect.That(first.Exit == 0, first.Output);
            var catalog = Path.GetFullPath(Path.Combine(folder, "docs/catalog.json"));
            var openapi = Path.GetFullPath(Path.Combine(folder, "docs/openapi.json"));
            Expect.That(File.Exists(catalog), "catalog missing: " + first.Output);
            Expect.That(File.Exists(openapi), "openapi missing: " + first.Output);

            var getCatalog = GetTarget(folder, "GetOpenTransportCatalog");
            Expect.That(getCatalog.Exit == 0, getCatalog.Output);
            Expect.That(
                ReturnedPaths(getCatalog.Stdout, "GetOpenTransportCatalog")
                    .Contains(catalog, StringComparer.Ordinal),
                "GetOpenTransportCatalog did not return the catalog: " + getCatalog.Output
            );
            var getOpenApi = GetTarget(folder, "GetOpenTransportOpenApi");
            Expect.That(getOpenApi.Exit == 0, getOpenApi.Output);
            Expect.That(
                ReturnedPaths(getOpenApi.Stdout, "GetOpenTransportOpenApi")
                    .Contains(openapi, StringComparer.Ordinal),
                "GetOpenTransportOpenApi did not return the OpenAPI document: " + getOpenApi.Output
            );

            var outputCatalog = Path.Combine(
                folder,
                "bin",
                "Debug",
                "net11.0",
                "docs",
                "catalog.json"
            );
            var outputOpenApi = Path.Combine(
                folder,
                "bin",
                "Debug",
                "net11.0",
                "docs",
                "openapi.json"
            );
            Expect.That(File.Exists(outputCatalog), "catalog was not copied to output");
            Expect.That(File.Exists(outputOpenApi), "openapi was not copied to output");

            var publish = Path.Combine(folder, "publish-out");
            var published = Proc.Run(
                folder,
                "dotnet",
                "publish",
                Path.Combine(folder, "Probe.csproj"),
                "-o",
                publish,
                "--nologo"
            );
            Expect.That(published.Exit == 0, published.Output);
            Expect.That(
                File.Exists(Path.Combine(publish, "docs", "catalog.json")),
                "catalog was not copied to publish: " + published.Output
            );
            Expect.That(
                File.Exists(Path.Combine(publish, "docs", "openapi.json")),
                "openapi was not copied to publish: " + published.Output
            );

            var stamp = File.GetLastWriteTimeUtc(catalog);
            var second = Build(folder);
            Expect.That(second.Exit == 0, second.Output);
            Expect.That(
                !second.Output.Contains(
                    "opentransport-catalog.rsp",
                    System.StringComparison.Ordinal
                ),
                "the catalog tool ran on an unchanged incremental build: " + second.Output
            );
            Expect.That(
                File.GetLastWriteTimeUtc(catalog) == stamp,
                "incremental build rewrote the catalog"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheServerGeneratorTargetsEmitDocumentsAndGetOpenApiReturnsThePath()
    {
        var folder = Workspace.TempFolder("openapi-server-gen");
        try
        {
            WriteServerProbe(folder);
            var built = Build(folder);
            Expect.That(built.Exit == 0, built.Output);
            Expect.That(
                File.Exists(Path.Combine(folder, "docs/catalog.json")),
                "server generator catalog missing: " + built.Output
            );
            Expect.That(
                File.Exists(Path.Combine(folder, "docs/openapi.json")),
                "server generator openapi missing: " + built.Output
            );
            var get = GetTarget(folder, "GetOpenTransportOpenApi");
            Expect.That(get.Exit == 0, get.Output);
            Expect.That(
                ReturnedPaths(get.Stdout, "GetOpenTransportOpenApi")
                    .Contains(
                        Path.GetFullPath(Path.Combine(folder, "docs/openapi.json")),
                        StringComparer.Ordinal
                    ),
                get.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheServerGeneratorTargetsRefuseACatalogPathEscape()
    {
        var folder = Workspace.TempFolder("openapi-server-escape");
        try
        {
            WriteServerProbe(
                folder,
                catalogOutput: "../outside-server-catalog.json",
                openApiOutput: "docs/openapi.json"
            );
            var result = Build(folder);
            Expect.That(result.Exit != 0, "server catalog escape succeeded: " + result.Output);
            Expect.That(
                result.Output.Contains("OTG0009", System.StringComparison.Ordinal)
                    && result.Output.Contains(
                        "escapes the project directory",
                        System.StringComparison.Ordinal
                    ),
                result.Output
            );
            Expect.That(
                !File.Exists(
                    Path.GetFullPath(Path.Combine(folder, "../outside-server-catalog.json"))
                ),
                "wrote server catalog outside"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ACatalogPathThatEscapesTheProjectIsRefused()
    {
        var folder = Workspace.TempFolder("catalog-escape");
        try
        {
            WriteProbe(
                folder,
                catalogOutput: "../outside-catalog.json",
                openApiOutput: "openapi.json"
            );
            var result = Build(folder);
            Expect.That(result.Exit != 0, "catalog escape succeeded: " + result.Output);
            Expect.That(
                result.Output.Contains("OTG0009", System.StringComparison.Ordinal)
                    && result.Output.Contains(
                        "escapes the project directory",
                        System.StringComparison.Ordinal
                    ),
                result.Output
            );
            Expect.That(
                !File.Exists(Path.GetFullPath(Path.Combine(folder, "../outside-catalog.json"))),
                "wrote catalog outside"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnAbsoluteCatalogPathOutsideTheProjectIsRefused()
    {
        var folder = Workspace.TempFolder("catalog-abs-escape");
        var evilRoot = Path.Combine(
            Path.GetTempPath(),
            "ot-catalog-evil-" + Guid.NewGuid().ToString("N")
        );
        var evil = Path.Combine(evilRoot, "catalog.json");
        try
        {
            _ = Directory.CreateDirectory(evilRoot);
            WriteProbe(folder, catalogOutput: evil, openApiOutput: "openapi.json");
            var result = Build(folder);
            Expect.That(result.Exit != 0, "absolute catalog escape succeeded: " + result.Output);
            Expect.That(
                result.Output.Contains("OTG0009", System.StringComparison.Ordinal)
                    && result.Output.Contains(
                        "escapes the project directory",
                        System.StringComparison.Ordinal
                    ),
                result.Output
            );
            Expect.That(!File.Exists(evil), "wrote absolute catalog outside");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            if (Directory.Exists(evilRoot))
            {
                Directory.Delete(evilRoot, recursive: true);
            }
        }
    }

    [Test]
    public void ADotDotNamedCatalogInsideTheProjectIsAllowed()
    {
        var folder = Workspace.TempFolder("catalog-dotdot-name");
        try
        {
            WriteProbe(
                folder,
                catalogOutput: "..hidden-catalog.json",
                openApiOutput: "openapi.json"
            );
            var result = Build(folder);
            Expect.That(result.Exit == 0, result.Output);
            Expect.That(
                File.Exists(Path.Combine(folder, "..hidden-catalog.json")),
                "dotdot-named catalog missing: " + result.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnAbsoluteCatalogPathInsideTheProjectIsAllowed()
    {
        var folder = Workspace.TempFolder("catalog-abs-inside");
        try
        {
            var inside = Path.GetFullPath(Path.Combine(folder, "docs", "catalog.json"));
            WriteProbe(folder, catalogOutput: inside, openApiOutput: "docs/openapi.json");
            var result = Build(folder);
            Expect.That(result.Exit == 0, result.Output);
            Expect.That(File.Exists(inside), "absolute inside catalog missing: " + result.Output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheDefaultObjCatalogIsNotCopiedToOutput()
    {
        var folder = Workspace.TempFolder("catalog-obj-skip");
        try
        {
            WriteProbe(folder, catalogOutput: null, openApiOutput: "docs/openapi.json");
            var result = Build(folder);
            Expect.That(result.Exit == 0, result.Output);
            Expect.That(
                File.Exists(Path.Combine(folder, "docs", "openapi.json")),
                "openapi missing: " + result.Output
            );
            var copied = Path.Combine(
                folder,
                "bin",
                "Debug",
                "net11.0",
                "opentransport.catalog.json"
            );
            Expect.That(!File.Exists(copied), "default obj catalog was copied to output");
            var outputOpenApi = Path.Combine(
                folder,
                "bin",
                "Debug",
                "net11.0",
                "docs",
                "openapi.json"
            );
            Expect.That(File.Exists(outputOpenApi), "openapi was not copied to output");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ASymbolicLinkOutputIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Workspace.TempFolder("openapi-symlink");
        try
        {
            WriteProbe(folder, catalogOutput: "catalog.json", openApiOutput: "openapi.json");
            var real = Path.Combine(folder, "precious.json");
            File.WriteAllText(real, "precious");
            var link = Path.Combine(folder, "openapi.json");
            _ = File.CreateSymbolicLink(link, real);
            var result = Build(folder);
            Expect.That(result.Exit != 0, "symlink write succeeded: " + result.Output);
            Expect.That(
                result.Output.Contains("OTG0009", System.StringComparison.Ordinal),
                result.Output
            );
            Expect.That(
                File.ReadAllText(real) == "precious",
                "the file behind the link was written"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// The <c>FullPath</c> of each item a target returned, read from the JSON that
    /// <c>dotnet msbuild -getTargetResult</c> prints. The JSON escapes every backslash of a Windows path, so the
    /// path is compared as a parsed string, not as text.
    /// </summary>
    private static string[] ReturnedPaths(string output, string target)
    {
        using var document = JsonDocument.Parse(output);
        var result = document.RootElement.GetProperty("TargetResults"u8).GetProperty(target);
        Expect.That(
            result.GetProperty("Result"u8).GetString() == "Success",
            "the target did not succeed: " + output
        );
        return
        [
            .. result
                .GetProperty("Items"u8)
                .EnumerateArray()
                .Select(item => item.GetProperty("FullPath"u8).GetString()!),
        ];
    }

    private static (int Exit, string Output, string Stdout) GetTarget(string folder, string target)
    {
        var result = Proc.Run(
            folder,
            "dotnet",
            "msbuild",
            Path.Combine(folder, "Probe.csproj"),
            "-nologo",
            "-v:q",
            "-t:" + target,
            "-getTargetResult:" + target
        );
        return (result.Exit, result.Output, result.Stdout);
    }
}
