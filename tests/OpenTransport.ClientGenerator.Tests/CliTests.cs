// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>The command line, in process: exit codes, what is written, what is refused, and a second run that changes nothing.</summary>
internal sealed class CliTests
{
    private const string CONFIG = """
        { "catalog": "notes.catalog.json", "output": "Contracts", "namespace": "Acme.Notes" }
        """;

    private static (int Exit, string Output, string Error) Run(string folder, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = GeneratorCli.Run(args, output, error, folder);
        return (exit, output.ToString(), error.ToString());
    }

    private static string Project(string purpose, string config = CONFIG)
    {
        var folder = Workspace.TempFolder(purpose);
        File.WriteAllBytes(
            Path.Combine(folder, "notes.catalog.json"),
            Workspace.GoldenCatalog("notes")
        );
        File.WriteAllText(Path.Combine(folder, "opentransport.generator.json"), config);
        return folder;
    }

    [Test]
    public void GenerateWritesTheFilesAndASecondRunChangesNothing()
    {
        var folder = Project("generate");
        try
        {
            var first = Run(folder, "generate");
            Expect.That(first.Exit == GeneratorCli.OK, first.Error);
            var output = Path.Combine(folder, "Contracts");
            var files = Directory
                .GetFiles(output, "*.g.cs")
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            Expect.That(files.Count == 9, "nine files: " + files.Count);
            Expect.That(
                first.Output.Contains(
                    "9 written, 0 unchanged, 0 removed",
                    StringComparison.Ordinal
                ),
                first.Output
            );
            var bytes = files.ToDictionary(f => f, File.ReadAllBytes);
            var times = files.ToDictionary(f => f, File.GetLastWriteTimeUtc);
            System.Threading.Thread.Sleep(50);
            var second = Run(folder, "generate");
            Expect.That(second.Exit == GeneratorCli.OK, second.Error);
            Expect.That(
                second.Output.Contains(
                    "0 written, 9 unchanged, 0 removed",
                    StringComparison.Ordinal
                ),
                second.Output
            );
            foreach (var file in files)
            {
                Expect.That(
                    File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes[file]),
                    file + " changed"
                );
                Expect.That(
                    File.GetLastWriteTimeUtc(file) == times[file],
                    file + " was written again"
                );
            }

            var text = File.ReadAllBytes(files[0]);
            Expect.That(
                text.Length > 3 && !(text[0] == 0xEF && text[1] == 0xBB),
                "UTF-8 without a byte-order mark"
            );
            Expect.That(
                !Encoding.UTF8.GetString(text).Contains('\r', StringComparison.Ordinal),
                "no carriage return"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void CheckWritesNothingAndFailsOnStaleOutput()
    {
        var folder = Project("check");
        try
        {
            var fresh = Run(folder, "check");
            Expect.That(
                fresh.Exit == GeneratorCli.REFUSED
                    && fresh.Error.Contains(
                        "error OTG0008: output-stale:",
                        StringComparison.Ordinal
                    )
                    && fresh.Output.Contains("is accepted", StringComparison.Ordinal),
                fresh.Output + fresh.Error
            );
            Expect.That(
                !Directory.Exists(Path.Combine(folder, "Contracts")),
                "check wrote a folder"
            );

            Expect.That(Run(folder, "generate").Exit == GeneratorCli.OK, "generate");
            var current = Run(folder, "check");
            Expect.That(
                current.Exit == GeneratorCli.OK
                    && current.Output.Contains("is current", StringComparison.Ordinal),
                current.Output + current.Error
            );

            // Drift: a changed generated file, a missing one, and a catalog that now has one type less.
            var circle = Path.Combine(folder, "Contracts", "Circle.g.cs");
            File.AppendAllText(circle, "// edited by hand\n");
            var drift = Run(folder, "check");
            Expect.That(
                drift.Exit == GeneratorCli.REFUSED
                    && drift.Error.Contains("Circle.g.cs", StringComparison.Ordinal),
                drift.Error
            );
            Expect.That(
                File.ReadAllText(circle).EndsWith("// edited by hand\n", StringComparison.Ordinal),
                "check changed a file"
            );
            File.Delete(circle);
            Expect.That(
                Run(folder, "check").Exit == GeneratorCli.REFUSED,
                "a missing file is drift"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ARefusedCatalogWritesNoFileAndNamesTheCodeAndThePointer()
    {
        var folder = Project("refused");
        try
        {
            var catalog = Path.Combine(folder, "notes.catalog.json");
            File.WriteAllText(
                catalog,
                File.ReadAllText(catalog)
                    .Replace("\"position\": 5", "\"position\": 4", StringComparison.Ordinal)
            );
            var result = Run(folder, "generate");
            Expect.That(result.Exit == GeneratorCli.REFUSED, "exit " + result.Exit);
            Expect.That(
                result.Error.Contains(
                    "notes.catalog.json#/types/2/members/5/position: error invalid-position:",
                    StringComparison.Ordinal
                ),
                result.Error
            );
            Expect.That(
                !Directory.Exists(Path.Combine(folder, "Contracts")),
                "a refusal wrote files"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ARefusalKeepsTheFilesOfAnEarlierRunAsTheyWere()
    {
        var folder = Project("keep");
        try
        {
            Expect.That(Run(folder, "generate").Exit == GeneratorCli.OK, "first run");
            var before = Directory
                .GetFiles(Path.Combine(folder, "Contracts"))
                .ToDictionary(f => f, File.ReadAllBytes);
            File.WriteAllText(Path.Combine(folder, "notes.catalog.json"), "{ not json");
            var result = Run(folder, "generate");
            Expect.That(
                result.Exit == GeneratorCli.REFUSED
                    && result.Error.Contains("error schema:", StringComparison.Ordinal),
                result.Error
            );
            foreach (var (file, bytes) in before)
            {
                Expect.That(
                    File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes),
                    file + " changed after a refusal"
                );
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AStaleFileOfThisRunIsRemovedAndNoOtherFileIsEverTouched()
    {
        var folder = Project("stale");
        try
        {
            var output = Path.Combine(folder, "Contracts");
            Expect.That(Run(folder, "generate").Exit == GeneratorCli.OK, "first run");
            // An earlier run of this config wrote one more file (the catalog has lost that type since): it is in the manifest.
            var manifest = Path.Combine(output, OutputFolder.MANIFEST);
            File.WriteAllText(
                manifest,
                File.ReadAllText(manifest)
                    .Replace(
                        "\"files\": [",
                        "\"files\": [\n    \"Old.g.cs\",",
                        StringComparison.Ordinal
                    )
            );
            File.WriteAllText(
                Path.Combine(output, "Old.g.cs"),
                DtoEmitter.MARKER + ": earlier run </auto-generated>\nclass Old;\n"
            );
            // Files that are not this run's: one with the marker that no manifest lists, one of the user's.
            File.WriteAllText(
                Path.Combine(output, "Foreign.g.cs"),
                DtoEmitter.MARKER + ": another config </auto-generated>\nclass Foreign;\n"
            );
            File.WriteAllText(
                Path.Combine(output, "Mine.g.cs"),
                "// written by hand\nclass Mine;\n"
            );
            File.WriteAllText(Path.Combine(output, "Mine.cs"), "class Mine2;\n");
            var result = Run(folder, "generate");
            Expect.That(
                result.Exit == GeneratorCli.OK
                    && result.Output.Contains("1 removed", StringComparison.Ordinal),
                result.Output + result.Error
            );
            Expect.That(
                !File.Exists(Path.Combine(output, "Old.g.cs")),
                "the stale generated file stays"
            );
            Expect.That(
                File.Exists(Path.Combine(output, "Foreign.g.cs"))
                    && File.Exists(Path.Combine(output, "Mine.g.cs"))
                    && File.Exists(Path.Combine(output, "Mine.cs")),
                "a file that is not this run's was removed"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TwoConfigsThatShareAFolderCannotRemoveEachOthersFiles()
    {
        var folder = Project("shared");
        try
        {
            Expect.That(Run(folder, "generate").Exit == GeneratorCli.OK, "config A");
            File.WriteAllText(
                Path.Combine(folder, "b.json"),
                """{ "catalog": "notes.catalog.json", "output": "Contracts", "namespace": "Other.Space" }"""
            );
            var b = Run(folder, "generate", "--config", "b.json");
            Expect.That(
                b.Exit == GeneratorCli.REFUSED
                    && b.Error.Contains("error OTG0009: unsafe-output:", StringComparison.Ordinal),
                b.Output + b.Error
            );
            Expect.That(
                Directory.GetFiles(Path.Combine(folder, "Contracts"), "*.g.cs").Length == 9,
                "A's files are all still there"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [Arguments("""{ "catalog": "notes.catalog.json", "output": "o" }""", "namespace")]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A.B", "prefix": "X" }""",
        "/prefix"
    )]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A.class" }""",
        "/namespace"
    )]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A..B" }""",
        "/namespace"
    )]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A", "layout": "many" }""",
        "/layout"
    )]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A", "visibility": "private" }""",
        "/visibility"
    )]
    [Arguments(
        """{ "catalog": "notes.catalog.json", "output": "o", "namespace": "A", "client": {} }""",
        "reserved for the client generator"
    )]
    [Arguments(
        """{ "catalog": "a", "catalog": "b", "output": "o", "namespace": "A" }""",
        "occurs twice"
    )]
    [Arguments("""{ "catalog": 3, "output": "o", "namespace": "A" }""", "/catalog")]
    [Arguments("""[]""", "JSON object")]
    public void AConfigFaultIsRefusedWithExitTwoAndTheKey(string config, string expected)
    {
        var folder = Project("config", config);
        try
        {
            var result = Run(folder, "generate");
            Expect.That(
                result.Exit == GeneratorCli.USAGE,
                "exit " + result.Exit + " " + result.Error
            );
            Expect.That(
                result.Error.Contains("error OTG0002:", StringComparison.Ordinal)
                    && result.Error.Contains(expected, StringComparison.Ordinal),
                result.Error
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "o")), "a config fault wrote files");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void UsageFaultsHaveExitTwoAndInputFaultsExitThree()
    {
        var folder = Workspace.TempFolder("usage");
        try
        {
            Expect.That(Run(folder).Exit == GeneratorCli.USAGE, "no command");
            Expect.That(Run(folder, "frobnicate").Exit == GeneratorCli.USAGE, "unknown command");
            Expect.That(
                Run(folder, "generate", "--config").Exit == GeneratorCli.USAGE,
                "--config without a file"
            );
            Expect.That(
                Run(folder, "generate", "--nope").Exit == GeneratorCli.USAGE,
                "unknown option"
            );
            var missing = Run(folder, "generate");
            Expect.That(
                missing.Exit == GeneratorCli.USAGE
                    && missing.Error.Contains("does not exist", StringComparison.Ordinal),
                missing.Error
            );
            File.WriteAllText(Path.Combine(folder, "opentransport.generator.json"), CONFIG);
            var noCatalog = Run(folder, "generate");
            Expect.That(
                noCatalog.Exit == GeneratorCli.IO
                    && noCatalog.Error.Contains("OTG0003", StringComparison.Ordinal),
                noCatalog.Exit + noCatalog.Error
            );
            var help = Run(folder, "--help");
            Expect.That(
                help.Exit == GeneratorCli.OK
                    && help.Output.Contains("opentransport-gen generate", StringComparison.Ordinal),
                help.Output
            );
            Expect.That(Run(folder, "--version").Exit == GeneratorCli.OK, "version");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheGeneratorRefusesWhatCSharpCannotCarryWithExitOne()
    {
        var folder = Project("limits");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "notes.catalog.json"),
                """
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [ { "name": "Box", "entry": "object", "parameters": ["T"], "members": [
                    { "name": "maybe", "type": "nullable<T>", "position": 0 } ] } ],
                  "services": [] }
                """
            );
            var result = Run(folder, "generate");
            Expect.That(result.Exit == GeneratorCli.REFUSED, "exit " + result.Exit);
            Expect.That(
                result.Error.Contains(
                    "#/types/0/members/0/type: error nullable-type-parameter:",
                    StringComparison.Ordinal
                ),
                result.Error
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheBaseCatalogOfTheRefusalCasesGeneratesAndPassesTheSerializationGenerator()
    {
        // Every case of refusals.json is a fault added to one valid base catalog; with services ignored the base is accepted.
        var path = Path.Combine(
            OpenTransport.Serialization.Tests.SpecLocator.Find(),
            "conformance",
            "catalog",
            "refusals.json"
        );
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
        var folder = Workspace.TempFolder("base");
        try
        {
            var catalog = document
                .RootElement.GetProperty("cases"u8)
                .EnumerateArray()
                .First(c => c.GetProperty("id"u8).GetString() == "duplicate-service-id");
            File.WriteAllText(
                Path.Combine(folder, "c.json"),
                catalog.GetProperty("catalog"u8).GetRawText()
            );
            var refused = Run(
                folder,
                "generate",
                "--catalog",
                "c.json",
                "--output",
                "o",
                "--namespace",
                "A"
            );
            Expect.That(refused.Exit == GeneratorCli.REFUSED, refused.Output + refused.Error);
            var result = Run(
                folder,
                "generate",
                "--catalog",
                "c.json",
                "--output",
                "o",
                "--namespace",
                "A",
                "--services",
                "ignored"
            );
            Expect.That(result.Exit == GeneratorCli.OK, result.Output + result.Error);
            var files = Directory
                .GetFiles(Path.Combine(folder, "o"), "*.g.cs")
                .Select(f => new OpenTransport.ClientGenerator.Emit.GeneratedFile(
                    Path.GetFileName(f),
                    File.ReadAllText(f)
                ));
            var problems = S2Compiler.Problems(files);
            Expect.That(problems.Count == 0, string.Join("\n", problems.Take(5)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
