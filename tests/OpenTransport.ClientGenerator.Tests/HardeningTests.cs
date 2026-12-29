// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>The non-blockers of review round 1: links, names that are devices, nesting depth, output size.</summary>
internal sealed class HardeningTests
{
    private static (int Exit, string Output, string Error) Run(string folder, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = GeneratorCli.Run(args, output, error, folder);
        return (exit, output.ToString(), error.ToString());
    }

    private static string Project(string purpose)
    {
        var folder = Workspace.TempFolder(purpose);
        File.WriteAllBytes(Path.Combine(folder, "n.json"), Workspace.GoldenCatalog("notes"));
        return folder;
    }

    private static readonly string[] _generate =
    [
        "generate",
        "--catalog",
        "n.json",
        "--output",
        "out",
        "--namespace",
        "A",
    ];

    [Test]
    public void AGeneratedFilePlantedAsALinkIsNotFollowed()
    {
        var folder = Project("link-file");
        try
        {
            _ = Directory.CreateDirectory(Path.Combine(folder, "out"));
            var outside = Path.Combine(folder, "outside.txt");
            File.WriteAllText(outside, "precious");
            File.CreateSymbolicLink(Path.Combine(folder, "out", "Circle.g.cs"), outside);
            var result = Run(folder, _generate);
            Expect.That(
                result.Exit == GeneratorCli.REFUSED
                    && result.Error.Contains(
                        "error OTG0009: unsafe-output:",
                        StringComparison.Ordinal
                    )
                    && result.Error.Contains("symbolic link", StringComparison.Ordinal),
                result.Output + result.Error
            );
            Expect.That(File.ReadAllText(outside) == "precious", "the link was followed");
            Expect.That(
                Directory.GetFiles(Path.Combine(folder, "out")).Length == 1,
                "a refusal writes nothing"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnOutputFolderThatIsALinkIsRefused()
    {
        var folder = Project("link-folder");
        try
        {
            var real = Path.Combine(folder, "real");
            _ = Directory.CreateDirectory(real);
            _ = Directory.CreateSymbolicLink(Path.Combine(folder, "out"), real);
            var result = Run(folder, _generate);
            Expect.That(
                result.Exit == GeneratorCli.REFUSED
                    && result.Error.Contains("is a symbolic link", StringComparison.Ordinal),
                result.Output + result.Error
            );
            Expect.That(
                Directory.GetFiles(real).Length == 0,
                "files were written through the link"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [Arguments("Con")]
    [Arguments("CON")]
    [Arguments("Nul")]
    [Arguments("Aux")]
    [Arguments("Prn")]
    [Arguments("Com1")]
    [Arguments("Com9")]
    [Arguments("Lpt1")]
    [Arguments("LPT9")]
    public void AWindowsDeviceNameIsNoTypeName(string name)
    {
        var catalog = $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [ { "name": "{{name}}", "entry": "object", "members": [] } ], "services": [] }
            """;
        var result = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog));
        Expect.That(
            result
                .Findings.Select(f => (f.Code, f.Path))
                .SequenceEqual([("reserved-type-name", "/types/0/name")]),
            string.Join("; ", result.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    [Arguments("A.Con")]
    [Arguments("Com1.X")]
    [Arguments("A.__arglist")]
    [Arguments("__makeref")]
    [Arguments("A.__reftype.B")]
    [Arguments("__refvalue")]
    [Arguments("Nul")]
    public void ANamespaceThatCannotBeAFileNameOrCompileIsRefused(string ns)
    {
        var folder = Project("namespace");
        try
        {
            var result = Run(
                folder,
                "generate",
                "--catalog",
                "n.json",
                "--output",
                "out",
                "--namespace",
                ns
            );
            Expect.That(
                result.Exit == GeneratorCli.USAGE
                    && result.Error.Contains("error OTG0002:", StringComparison.Ordinal),
                result.Exit + result.Error
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "out")), "files were written");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Nested(int depth) =>
        string.Concat(Enumerable.Repeat("list<", depth)) + "int32" + new string('>', depth);

    private static byte[] Deep(int depth) =>
        Encoding.UTF8.GetBytes(
            $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [ { "name": "Deep", "entry": "object", "members": [ { "name": "x", "type": "{{Nested(
                depth
            )}}", "position": 0 } ] } ],
              "services": [] }
            """
        );

    [Test]
    public void ATypeExpressionNestedMoreThan64DeepIsRefusedAtItsPointer()
    {
        Expect.That(CatalogReader.Read(Deep(64)).Model is not null, "64 deep is accepted");
        var refused = CatalogReader.Read(Deep(65));
        Expect.That(
            refused.Model is null
                && refused
                    .Findings.Select(f => (f.Code, f.Path))
                    .SequenceEqual([("type-nesting-too-deep", "/types/0/members/0/type")]),
            string.Join("; ", refused.Findings.Select(f => f.Code + " " + f.Path))
        );
        Expect.That(
            CatalogReader.Read(Deep(600)).Findings.Any(f => f.Code == "type-nesting-too-deep"),
            "600 deep"
        );
    }

    [Test]
    public void NestingIsCountedOnTheTextAsOtCat053DoesANullableIsNoLevel()
    {
        string Member(string type) =>
            $$"""
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [
                    { "name": "Page", "entry": "object", "parameters": ["T"], "members": [ { "name": "items", "type": "list<T>", "position": 0 } ] },
                    { "name": "Deep", "entry": "object", "members": [ { "name": "x", "type": "{{type}}", "position": 0 } ] } ],
                  "services": [] }
                """;
        var list64 = Nested(64);
        Expect.That(
            Workspace.Findings(Member($"nullable<{list64}>")).Count == 0,
            "nullable<list^64<int32>> nests 64 levels, the nullable none"
        );
        Expect.That(
            Workspace
                .Findings(Member($"nullable<{Nested(65)}>"))
                .SequenceEqual([("type-nesting-too-deep", "/types/1/members/0/type")]),
            "65 levels under a nullable"
        );
        // A closed generic is a level too: Page<Page<...>> 64 deep is the limit, and closing a template that wraps its argument in a list counts.
        var pages = string.Concat(Enumerable.Repeat("Page<", 64)) + "int32" + new string('>', 64);
        Expect.That(Workspace.Findings(Member(pages)).Count == 0, "Page 64 deep");
        Expect.That(
            Workspace
                .Findings(Member("Page<" + pages + ">"))
                .SequenceEqual([("type-nesting-too-deep", "/types/1/members/0/type")]),
            "Page 65 deep"
        );
    }

    [Test]
    public void OutputBeyondTheLimitIsRefusedBeforeAnythingIsWritten()
    {
        // Every distinct shape of a record gets its own helpers, so 8 records of 26 members that nest a different kind 64 deep
        // are tens of megabytes: the run refuses them instead of writing.
        var kinds = new[]
        {
            "int8",
            "int16",
            "int32",
            "int64",
            "int128",
            "uint8",
            "uint16",
            "uint32",
            "uint64",
            "uint128",
            "binary16",
            "binary32",
            "binary64",
            "binary128",
            "decimal32",
            "decimal64",
            "decimal128",
            "boolean",
            "string",
            "bytes",
            "uuid",
            "datetime",
            "date",
            "time",
            "duration",
            "json",
        };
        var types = string.Join(
            ",",
            Enumerable
                .Range(0, 8)
                .Select(t =>
                    $$"""{ "name": "T{{t}}", "entry": "object", "members": [ {{string.Join(",", kinds.Select((k, i) => $$"""{ "name": "m{{(char)('a' + i)}}", "type": "{{string.Concat(Enumerable.Repeat("list<", 64))}}{{k}}{{new string('>', 64)}}", "position": {{i}} }"""))}} ] }"""
                )
        );
        var folder = Workspace.TempFolder("big");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "big.json"),
                $$"""{ "format": "1.0", "info": { "title": "t", "version": "1.0" }, "types": [ {{types}} ], "services": [] }"""
            );
            var result = Run(
                folder,
                "generate",
                "--catalog",
                "big.json",
                "--output",
                "out",
                "--namespace",
                "A"
            );
            Expect.That(
                result.Exit == GeneratorCli.REFUSED
                    && result.Error.Contains(
                        "error OTG0007: output-too-large:",
                        StringComparison.Ordinal
                    ),
                result.Exit + result.Error
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "out")), "files were written");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AManifestEntryThatIsNotAPlainFileNameIsRefusedAndNothingOutsideTheFolderIsDeleted()
    {
        var folder = Project("manifest");
        try
        {
            Expect.That(Run(folder, _generate).Exit == GeneratorCli.OK, "first run");
            var victim = Path.Combine(folder, "victim");
            _ = Directory.CreateDirectory(victim);
            var marker = DtoEmitter.MARKER + ": another folder </auto-generated>\nclass Other;\n";
            var relative = Path.Combine(victim, "Other.g.cs");
            var absolute = Path.Combine(folder, "Abs.g.cs");
            File.WriteAllText(relative, marker);
            File.WriteAllText(absolute, marker);
            var manifest = Path.Combine(folder, "out", OutputFolder.MANIFEST);
            foreach (
                var entry in new[]
                {
                    "../victim/Other.g.cs",
                    absolute,
                    "sub/../../victim/Other.g.cs",
                    "sub/../X.g.cs",
                    "s.b/X.g.cs",
                    "sub//X.g.cs",
                    "sub/.g.cs",
                    "..\\\\victim\\\\Other.g.cs",
                    "X.txt",
                    "..",
                    ".g.cs",
                }
            )
            {
                var original = File.ReadAllText(manifest);
                File.WriteAllText(
                    manifest,
                    original.Replace(
                        "\"files\": [",
                        "\"files\": [\n    " + DtoEmitter.JsonString(entry) + ",",
                        StringComparison.Ordinal
                    )
                );
                var result = Run(folder, _generate);
                Expect.That(
                    result.Exit == GeneratorCli.REFUSED
                        && result.Error.Contains(
                            "error OTG0009: unsafe-output:",
                            StringComparison.Ordinal
                        ),
                    $"'{entry}': " + result.Output + result.Error
                );
                Expect.That(
                    File.Exists(relative) && File.Exists(absolute),
                    $"'{entry}' deleted a file outside the output folder"
                );
                Expect.That(
                    Directory.GetFiles(Path.Combine(folder, "out"), "*.g.cs").Length == 9,
                    $"'{entry}' removed a generated file"
                );
                File.WriteAllText(manifest, original);
            }

            Expect.That(
                Run(folder, _generate).Exit == GeneratorCli.OK,
                "a restored manifest works again"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void MakeFifo(string path)
    {
        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("mkfifo", path) { RedirectStandardError = true }
        )!;
        process.WaitForExit();
        Expect.That(process.ExitCode == 0, "mkfifo failed: " + process.StandardError.ReadToEnd());
    }

    [Test]
    public void ANamedPipeInTheOutputFolderIsRefusedWithoutBeingOpened()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Project("fifo");
        try
        {
            _ = Directory.CreateDirectory(Path.Combine(folder, "out"));
            MakeFifo(Path.Combine(folder, "out", "Circle.g.cs"));
            var run = System.Threading.Tasks.Task.Run(() => Run(folder, _generate));
            Expect.That(run.Wait(TimeSpan.FromSeconds(30)), "the run blocked on a pipe");
            Expect.That(
                run.Result.Exit == GeneratorCli.REFUSED
                    && run.Result.Error.Contains(
                        "error OTG0009: unsafe-output:",
                        StringComparison.Ordinal
                    )
                    && run.Result.Error.Contains("not a regular file", StringComparison.Ordinal),
                run.Result.Output + run.Result.Error
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ANamedPipeThatTheManifestListsIsNotOpenedOrRemoved()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Project("fifo-manifest");
        try
        {
            Expect.That(Run(folder, _generate).Exit == GeneratorCli.OK, "first run");
            var pipe = Path.Combine(folder, "out", "Old.g.cs");
            MakeFifo(pipe);
            var manifest = Path.Combine(folder, "out", OutputFolder.MANIFEST);
            File.WriteAllText(
                manifest,
                File.ReadAllText(manifest)
                    .Replace(
                        "\"files\": [",
                        "\"files\": [\n    \"Old.g.cs\",",
                        StringComparison.Ordinal
                    )
            );
            var run = System.Threading.Tasks.Task.Run(() => Run(folder, _generate));
            Expect.That(run.Wait(TimeSpan.FromSeconds(30)), "the run blocked on a pipe");
            Expect.That(
                run.Result.Exit == GeneratorCli.OK && File.Exists(pipe),
                run.Result.Output + run.Result.Error
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ThreeHundredTypesOfDeeplyNestedListsStopAtTheBudgetAndKeepMemoryBounded()
    {
        var types = string.Join(
            ",",
            Enumerable
                .Range(0, 300)
                .Select(t =>
                    $$"""{ "name": "T{{t}}", "entry": "object", "members": [ { "name": "x", "type": "{{Nested(64)}}", "position": 0 } ] }"""
                )
        );
        var folder = Workspace.TempFolder("budget");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "c.json"),
                $$"""{ "format": "1.0", "info": { "title": "t", "version": "1.0" }, "types": [ {{types}} ], "services": [] }"""
            );
            // A child process, so that its own peak is what is measured (the other tests share this one).
            var configuration = new DirectoryInfo(
                AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
            )
                .Parent!
                .Name;
            var tool = Path.Combine(
                Workspace.Root(),
                "src",
                "OpenTransport.ClientGenerator",
                "bin",
                configuration,
                "net11.0",
                "OpenTransport.ClientGenerator.dll"
            );
            var start = new System.Diagnostics.ProcessStartInfo(
                "dotnet",
                [tool, "generate", "--catalog", "c.json", "--output", "out", "--namespace", "A"]
            )
            {
                WorkingDirectory = folder,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            long peak = 0;
            while (!process.HasExited)
            {
                try
                {
                    process.Refresh();
                    peak = Math.Max(peak, process.PeakWorkingSet64);
                }
                catch (InvalidOperationException)
                {
                    break; // the process ended between the two calls
                }

                System.Threading.Thread.Sleep(10);
            }

            process.WaitForExit();
            Expect.That(
                process.ExitCode == GeneratorCli.REFUSED
                    && error.Result.Contains(
                        "error OTG0007: output-too-large:",
                        StringComparison.Ordinal
                    ),
                process.ExitCode + error.Result
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "out")), "files were written");
            // 300 types are about 1.5 GiB of text; writing stops at 64 Mi characters, so the peak is a few hundred MiB at most.
            Expect.That(peak < 600L * 1024 * 1024, $"the run peaked at {peak / (1024 * 1024)} MiB");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
