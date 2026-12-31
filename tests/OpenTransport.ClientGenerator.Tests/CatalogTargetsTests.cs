// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The targets that ship in the generator package (<c>build/OpenTransport.Serialization.Generator.targets</c>), run by MSBuild on a
/// small project: no extraction in a design-time build, the tool's arguments never reach a shell, nothing runs when nothing
/// changed, a title MSBuild would cut is refused, and a project that targets several frameworks writes the file once. Heavy:
/// it builds a project; run it through the build runner.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class CatalogTargetsTests
{
    // The copy's targets: the repository's own would reach the repository's src in place.
    private static string Targets() =>
        Path.Combine(
            ProbeSources.Src(Workspace.Root()),
            "OpenTransport.Serialization.Generator",
            "build",
            "OpenTransport.Serialization.Generator.targets"
        );

    private static string Project(string folder, string? frameworks = null, string extra = "")
    {
        var src = ProbeSources.Src(Workspace.Root());
        File.WriteAllText(
            Path.Combine(folder, "Probe.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>{(frameworks is null ? string.Empty : "<TargetFrameworks>" + frameworks + "</TargetFrameworks>")}
                <GenerateDocumentationFile>false</GenerateDocumentationFile>
                <OpenTransportCatalogTitle>Probe</OpenTransportCatalogTitle>
                <OpenTransportCatalogVersion>1.0</OpenTransportCatalogVersion>{extra}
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

            /// <summary>One contract.</summary>
            [DataContract]
            public sealed record Thing
            {
                /// <summary>The value.</summary>
                [DataMember]
                public required int Value { get; init; }
            }
            """
        );
        return Path.Combine(folder, "Probe.csproj");
    }

    /// <summary>A value for a global MSBuild property: a semicolon would split it into two properties.</summary>
    private static string Global(string name, string value) =>
        $"-p:{name}={value.Replace(";", "%3B", StringComparison.Ordinal)}";

    private static (int Exit, string Output) MsBuild(string folder, params string[] arguments) =>
        CatalogCheckTool.Run(
            folder,
            "dotnet",
            ["msbuild", Path.Combine(folder, "Probe.csproj"), .. arguments]
        );

    private static (int Exit, string Output) Build(string folder, params string[] arguments) =>
        CatalogCheckTool.Run(
            folder,
            "dotnet",
            ["build", Path.Combine(folder, "Probe.csproj"), "-v:n", "--nologo", .. arguments]
        );

    [Test]
    public void ADesignTimeBuildStartsNoToolAndWritesNothing()
    {
        var folder = Workspace.TempFolder("designtime");
        try
        {
            _ = Project(folder);
            var output = Path.Combine(folder, "out", "catalog.json");
            // what an IDE runs on a clean project: the compiler is skipped, so there is no assembly to read
            var result = MsBuild(
                folder,
                "-restore",
                "-t:CoreCompile",
                "-p:DesignTimeBuild=true",
                "-p:SkipCompilerExecution=true",
                "-p:ProvideCommandLineArgs=true",
                Global("OpenTransportCatalogOutput", output)
            );
            Expect.That(result.Exit == 0, result.Output);
            Expect.That(!File.Exists(output), "a design-time build wrote the catalog");
            Expect.That(
                !result.Output.Contains("opentransport-catalog.rsp", StringComparison.Ordinal),
                "a design-time build started the tool: " + result.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ThePathsReachTheToolAsTheyAreAndAnUnchangedBuildDoesNotStartItAgain()
    {
        var folder = Workspace.TempFolder("targets");
        try
        {
            _ = Project(folder);
            // a folder name that a shell would act on: a variable, two command substitutions, an ampersand, a semicolon, quotes
            // (a double quote cannot be given to MSBuild on its command line, which strips it; the response file test has one)
            var name = "we ird $USER `echo BACKTICK` $(echo SUBST) & ; 'single'";
            var output = Path.Combine(folder, name, "catalog.json");
            var first = Build(folder, Global("OpenTransportCatalogOutput", output));
            Expect.That(first.Exit == 0, first.Output);
            Expect.That(
                File.Exists(output),
                "the catalog is not at the path as written: " + first.Output
            );
            Expect.That(
                File.ReadAllText(output)
                    .StartsWith(
                        "{\n  \"format\": \"1.1\",\n  \"info\": { \"title\": \"Probe\"",
                        StringComparison.Ordinal
                    ),
                "not the catalog"
            );
            Expect.That(
                Directory.GetFileSystemEntries(Path.Combine(folder, name)).Length == 1,
                "more than the catalog is in the folder: "
                    + string.Join(", ", Directory.GetFileSystemEntries(Path.Combine(folder, name)))
            );
            Expect.That(
                first.Output.Contains("opentransport-catalog.rsp", StringComparison.Ordinal),
                "the tool did not run: " + first.Output
            );

            var stamp = File.GetLastWriteTimeUtc(output);
            var second = Build(folder, Global("OpenTransportCatalogOutput", output));
            Expect.That(second.Exit == 0, second.Output);
            Expect.That(
                !second.Output.Contains("opentransport-catalog.rsp", StringComparison.Ordinal),
                "the tool ran on a build that changed nothing: " + second.Output
            );
            Expect.That(File.GetLastWriteTimeUtc(output) == stamp, "the file was written again");

            File.Delete(output);
            var third = Build(folder, Global("OpenTransportCatalogOutput", output));
            Expect.That(
                third.Exit == 0 && File.Exists(output),
                "a deleted catalog is not written again: " + third.Output
            );

            // the stamp and the response file are build outputs: Clean removes them
            var intermediate = Path.Combine(folder, "obj", "Debug", "net11.0");
            Expect.That(
                File.Exists(Path.Combine(intermediate, "opentransport-catalog.stamp"))
                    && File.Exists(Path.Combine(intermediate, "opentransport-catalog.rsp")),
                "the stamp and the response file are not in " + intermediate
            );
            var clean = MsBuild(folder, "-t:Clean", Global("OpenTransportCatalogOutput", output));
            Expect.That(clean.Exit == 0, clean.Output);
            Expect.That(
                !File.Exists(Path.Combine(intermediate, "opentransport-catalog.stamp"))
                    && !File.Exists(Path.Combine(intermediate, "opentransport-catalog.rsp")),
                "Clean left the stamp or the response file"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [Arguments("OpenTransportCatalogTitle", "My API; v2")]
    [Arguments("OpenTransportCatalogTitle", "My API #1")]
    [Arguments("OpenTransportCatalogTitle", " padded")]
    [Arguments("OpenTransportCatalogVersion", "1.0;2")]
    [Arguments("OpenTransportCatalogVersion", "1.0 # x")]
    public void AValueThatMsBuildWouldCutIsRefusedAndNeverCutInSilence(
        string property,
        string value
    )
    {
        var folder = Workspace.TempFolder("title");
        try
        {
            _ = Project(folder);
            var result = Build(
                folder,
                Global("OpenTransportCatalog", "true"),
                Global(property, value)
            );
            Expect.That(result.Exit != 0, "the build accepted " + value + ": " + result.Output);
            Expect.That(
                result.Output.Contains(
                    "error OTS0029: catalog-info: " + property + " holds",
                    StringComparison.Ordinal
                ),
                result.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [Arguments("net11.0;net10.0")]
    [Arguments("\n      net11.0;\n      net10.0\n    ")]
    [Arguments("  net11.0 ;  net10.0  ")]
    [Arguments("net11.0;net10.0;")]
    [Arguments(";net11.0;net10.0")]
    [Arguments("net11.0\r\n;\r\nnet10.0")]
    public void AProjectOfSeveralFrameworksWritesTheFileFromOneOfThem(string frameworks)
    {
        var folder = Workspace.TempFolder("frameworks");
        try
        {
            _ = Project(folder, frameworks);
            string Writes(string framework, params string[] more) =>
                MsBuild(
                    folder,
                    [
                        "-getProperty:OpenTransportCatalogWrites",
                        Global("OpenTransportCatalogOutput", Path.Combine(folder, "c.json")),
                        Global("TargetFramework", framework),
                        .. more,
                    ]
                )
                    .Output.Trim();
            Expect.That(Writes("net11.0") == "true", "the first framework writes");
            Expect.That(Writes("net10.0") == "false", "the second does not");
            Expect.That(
                Writes("net10.0", Global("OpenTransportCatalogTargetFramework", "net10.0"))
                    == "true",
                "the one that is named writes"
            );
            Expect.That(
                Writes("net11.0", Global("OpenTransportCatalogTargetFramework", "net10.0"))
                    == "false",
                "the first does not write when another is named"
            );
            // named in the project file across lines (a global property is read as it is given, so it is not tested with spaces)
            _ = Project(
                folder,
                frameworks,
                "<OpenTransportCatalogTargetFramework>\n   net10.0\n  </OpenTransportCatalogTargetFramework>"
            );
            Expect.That(
                Writes("net10.0") == "true" && Writes("net11.0") == "false",
                "a writer named across lines is not found"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AFrameworkThatTheProjectDoesNotTargetCannotBeTheWriterAndTheBuildSaysSo()
    {
        var folder = Workspace.TempFolder("noframework");
        try
        {
            _ = Project(folder, "\n  net11.0;\n  net10.0\n");
            var result = MsBuild(
                folder,
                "-t:OpenTransportCatalogFramework",
                Global("OpenTransportCatalog", "true"),
                Global("OpenTransportCatalogOutput", Path.Combine(folder, "c.json")),
                Global("OpenTransportCatalogTargetFramework", "net9.0")
            );
            Expect.That(
                result.Exit != 0,
                "the build accepted a writer that no build is: " + result.Output
            );
            Expect.That(
                result.Output.Contains(
                    "error OTS0029: catalog-info: OpenTransportCatalogTargetFramework 'net9.0' is not one of TargetFrameworks (net11.0;net10.0)",
                    StringComparison.Ordinal
                ),
                result.Output
            );
            var fine = MsBuild(
                folder,
                "-t:OpenTransportCatalogFramework",
                Global("OpenTransportCatalog", "true"),
                Global("OpenTransportCatalogOutput", Path.Combine(folder, "c.json"))
            );
            Expect.That(fine.Exit == 0, fine.Output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AFrameworkThatDoesNotWriteSaysWhichOneDoes()
    {
        var folder = Workspace.TempFolder("notwriter");
        try
        {
            _ = Project(folder, "net11.0;net10.0");
            var result = MsBuild(
                folder,
                "-t:OpenTransportCatalogNotWriter",
                "-v:diag",
                Global("OpenTransportCatalogOutput", Path.Combine(folder, "c.json")),
                Global("TargetFramework", "net10.0")
            );
            Expect.That(
                result.Exit == 0
                    && result.Output.Contains("net10.0 does not write", StringComparison.Ordinal)
                    && result.Output.Contains(
                        "net11.0 is the framework that writes it",
                        StringComparison.Ordinal
                    ),
                result.Output
            );
            var writer = MsBuild(
                folder,
                "-t:OpenTransportCatalogNotWriter",
                "-v:diag",
                Global("OpenTransportCatalogOutput", Path.Combine(folder, "c.json")),
                Global("TargetFramework", "net11.0")
            );
            Expect.That(
                !writer.Output.Contains("does not write", StringComparison.Ordinal),
                "the writing framework said it does not write"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [Arguments("OpenTransportCatalogTitle", "A\u0085B")]
    [Arguments("OpenTransportCatalogTitle", "A\u2028B")]
    [Arguments("OpenTransportCatalogTitle", "A\u2029B")]
    [Arguments("OpenTransportCatalogVersion", "1\u2028.0")]
    public void AnEditorconfigLineBreakInAValueIsRefusedToo(string property, string value)
    {
        var folder = Workspace.TempFolder("linebreak");
        try
        {
            _ = Project(folder);
            var result = MsBuild(
                folder,
                "-t:OpenTransportCatalogOptions",
                Global("OpenTransportCatalog", "true"),
                Global(property, value)
            );
            Expect.That(result.Exit != 0, "accepted: " + result.Output);
            Expect.That(
                result.Output.Contains(
                    "error OTS0029: catalog-info: " + property + " holds",
                    StringComparison.Ordinal
                ),
                result.Output
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
