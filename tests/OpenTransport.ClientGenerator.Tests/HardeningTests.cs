// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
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
    public void DeepNamespacesExhaustTheFolderBudgetAndAreRefusedThroughTheCli()
    {
        // Each type sits in its own namespace of 121 segments, so it adds 121 output folders. Each folder is charged
        // FOLDER_BUDGET_COST plus its path, about 46 thousand characters per type: 2,000 types exceed the 64 Mi budget on
        // folders alone. The text of the 2,000 types would be about 1.98 MB (1,976,000 bytes, decimal), scaled from 988 bytes
        // per type measured on 100 such types. The control has the same types in one-segment namespaces, writes 1,066,710
        // bytes (1.07 MB, decimal) and must be written, so the refusal comes from the folder charge and not from the text.
        // The old child-process test refused the `check` command with the same code, so both commands are asserted.
        var folder = Workspace.TempFolder("folder-budget");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "deep.json"),
                NamespacedCatalog(2_000, depth: 120)
            );
            var refused = Run(
                folder,
                "generate",
                "--catalog",
                "deep.json",
                "--output",
                "deep",
                "--namespace",
                "A"
            );
            Expect.That(
                refused.Exit == GeneratorCli.REFUSED
                    && refused.Error.Contains(
                        "error OTG0007: output-too-large:",
                        StringComparison.Ordinal
                    ),
                $"expected a refusal with OTG0007, got exit {refused.Exit}: {refused.Error}"
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "deep")), "files were written");
            var checkRefused = Run(
                folder,
                "check",
                "--catalog",
                "deep.json",
                "--output",
                "deep",
                "--namespace",
                "A"
            );
            Expect.That(
                checkRefused.Exit == GeneratorCli.REFUSED
                    && checkRefused.Error.Contains(
                        "error OTG0007: output-too-large:",
                        StringComparison.Ordinal
                    ),
                $"expected the check command to refuse with OTG0007, got exit {checkRefused.Exit}: {checkRefused.Error}"
            );

            File.WriteAllText(
                Path.Combine(folder, "shallow.json"),
                NamespacedCatalog(2_000, depth: 0)
            );
            var written = Run(
                folder,
                "generate",
                "--catalog",
                "shallow.json",
                "--output",
                "shallow",
                "--namespace",
                "A"
            );
            Expect.That(
                written.Exit == GeneratorCli.OK,
                $"the control of the same types in one-segment namespaces was refused: exit {written.Exit}: {written.Error}"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string NamespacedCatalog(int types, int depth)
    {
        var suffix = string.Concat(Enumerable.Repeat(".A", depth));
        var sb = new StringBuilder();
        sb.Append(
            """{ "format": "1.1", "info": { "title": "FolderBudget", "version": "1.0" }, "types": ["""
        );
        for (var i = 0; i < types; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "namespace": "T{{i}}{{suffix}}", "name": "Item", "entry": "object", "members": [] }"""
            );
        }

        sb.Append("""], "services": [] }""");
        return sb.ToString();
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
        var start = new System.Diagnostics.ProcessStartInfo("mkfifo")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(path);
        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, "mkfifo");
        Expect.That(process.ExitCode == 0, "mkfifo failed: " + error.Result);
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
            // In process, measured by the bytes this thread allocates: the count the runtime keeps, which does not depend
            // on the collector's timing or on the process's working set (the old child-process peak did, and varied by host).
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = Run(
                folder,
                "generate",
                "--catalog",
                "c.json",
                "--output",
                "out",
                "--namespace",
                "A"
            );
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Expect.That(
                result.Exit == GeneratorCli.REFUSED
                    && result.Error.Contains(
                        "error OTG0007: output-too-large:",
                        StringComparison.Ordinal
                    ),
                result.Exit + result.Error
            );
            Expect.That(!Directory.Exists(Path.Combine(folder, "out")), "files were written");
            // Measured in Debug and in Release, on Windows and on Linux, each run alone and in the full project: between
            // 3,136,264,384 and 3,136,701,032 bytes (2.92 GiB). The bound is 3.5 GiB, about 1.2 times the largest of those.
            // A mutant in which the size budget never reports itself spent emits to the end and allocates 4,719,470,432
            // bytes, which fails this bound (the refusal itself still holds, so only the bound catches it).
            const long maxBytes = 3_758_096_384L;
            Expect.That(
                allocated < maxBytes,
                $"the refused run allocated {allocated} bytes (limit {maxBytes} bytes)"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
