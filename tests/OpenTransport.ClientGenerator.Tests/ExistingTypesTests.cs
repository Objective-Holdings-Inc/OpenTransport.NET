// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Config;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Generator.Tests;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The stubs-only mode: the contract types already exist (hand-written in a Contracts project, here
/// <c>tests/AotSmoke.ExistingTypes.Contracts</c>) and <c>--types-namespace</c> makes the tool write the hub stubs, the
/// dispatcher, the catalog, the binding and the clients that refer to them, and no type. The goldens of
/// <c>Golden/existing-types</c> are the files the tool writes: regenerate them with
/// <c>opentransport-gen generate --catalog tests/AotSmoke.ExistingTypes/links.catalog.json --output &lt;folder&gt; --namespace Acme.Links --types-namespace Acme.Links.Contracts</c>
/// and copy each <c>*.g.cs</c> as <c>*.g.cs.txt</c>.
/// </summary>
internal sealed class ExistingTypesTests
{
    private const string NAMESPACE = "Acme.Links";
    private const string TYPES = "Acme.Links.Contracts";
    private const string CHECKS = "ExistingTypeChecks.g.cs";

    private static string Catalog() => Path.Combine(AppContext.BaseDirectory, "links.catalog.json");

    private static string ContractsSource() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkContracts.cs.txt"));

    private static string Scenario() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ExistingTypesScenario.cs.txt"));

    private static string Golden() =>
        Path.Combine(AppContext.BaseDirectory, "Golden", "existing-types");

    private static (
        int Exit,
        string Output,
        string Error,
        IReadOnlyList<GeneratedFile> Files
    ) Generate(string catalog, params string[] extra)
    {
        var folder = Workspace.TempFolder("existing-types");
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(
                [
                    "generate",
                    "--catalog",
                    catalog,
                    "--output",
                    "out",
                    "--namespace",
                    NAMESPACE,
                    .. extra,
                ],
                output,
                error,
                folder
            );
            var written = Path.Combine(folder, "out");
            IReadOnlyList<GeneratedFile> files = Directory.Exists(written)
                ?
                [
                    .. Directory
                        .GetFiles(written, "*.g.cs")
                        .Order(StringComparer.Ordinal)
                        .Select(p => new GeneratedFile(Path.GetFileName(p), File.ReadAllText(p))),
                ]
                : [];
            return (exit, output.ToString(), error.ToString(), files);
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    private static IReadOnlyList<GeneratedFile> Stubs()
    {
        var (exit, _, error, files) = Generate(Catalog(), "--types-namespace", TYPES);
        Expect.That(exit == GeneratorCli.OK, error);
        return files;
    }

    private static PortableExecutableReference Reference(string contracts) =>
        MetadataReference.CreateFromImage(S2Compiler.Image(contracts, "Acme.Links.Contracts"));

    private static string ReplaceOnce(string source, string old, string replacement)
    {
        var at = source.IndexOf(old, StringComparison.Ordinal);
        Expect.That(at >= 0, "the contract source has no '" + old + "'");
        return source[..at] + replacement + source[(at + old.Length)..];
    }

    [Test]
    public void TheToolWritesExactlyTheGoldenStubsAndNoContractType()
    {
        var files = Stubs();
        var expected = Directory
            .GetFiles(Golden(), "*.txt")
            .ToDictionary(p => Path.GetFileName(p)[..^".txt".Length], File.ReadAllText);
        Expect.That(
            files
                .Select(f => f.Name)
                .Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Keys.Order(StringComparer.Ordinal)),
            string.Join(", ", files.Select(f => f.Name))
        );
        foreach (var file in files)
        {
            Expect.That(
                expected[file.Name] == file.Text,
                file.Name + " differs from its golden file"
            );
        }

        foreach (
            var type in new[]
            {
                "ConnectorGrantDto",
                "ConnectorOperations",
                "LinkAdded",
                "LinkEntryDto",
                "LinkEvent",
                "LinkRemoved",
                "LinkState",
                "LinkStreamDto",
            }
        )
        {
            Expect.That(
                files.All(f => f.Name != type + ".g.cs")
                    && files.All(f => !f.Text.Contains(" record " + type, StringComparison.Ordinal))
                    && files.All(f => !f.Text.Contains(" enum " + type, StringComparison.Ordinal)),
                type + " is written although it exists"
            );
        }
    }

    [Test]
    public void TheStubsNameEveryTypeWithItsNamespaceAndGlobalSoNothingCanCaptureIt()
    {
        var text = string.Concat(Stubs().Select(f => f.Text));
        Expect.That(
            text.Contains(
                "IAsyncEnumerable<global::Acme.Links.Contracts.LinkStreamDto> StreamAsync(",
                StringComparison.Ordinal
            )
                && text.Contains(
                    "global::Acme.Links.Contracts.LinkEvent> WatchAsync(",
                    StringComparison.Ordinal
                ),
            text
        );
        Expect.That(
            !System.Text.RegularExpressions.Regex.IsMatch(text, @"[^.\w]LinkStreamDto[^\w]"),
            "a type name is written without its namespace"
        );
    }

    [Test]
    public void TheCodecsOfTheExistingTypesAreWrittenInTheCompilationOfTheStubs()
    {
        var codecs = S2Compiler.CodecFiles(Stubs(), [Reference(ContractsSource())]);
        Expect.That(
            codecs.SequenceEqual([
                "ConnectorGrantDtoCodec.g.cs",
                "ConnectorOperationsCodec.g.cs",
                "LinkAddedCodec.g.cs",
                "LinkEntryDtoCodec.g.cs",
                "LinkEventCodec.g.cs",
                "LinkRemovedCodec.g.cs",
                "LinkStateCodec.g.cs",
                "LinkStreamDtoCodec.g.cs",
            ]),
            string.Join(", ", codecs)
        );
    }

    [Test]
    public void AReferencedAssemblyAloneGivesNoCodecBecauseTheAnalyzerFindsDataContractTypesInSourceOnly()
    {
        var withoutRoots = Stubs().Where(f => f.Name != CHECKS).ToList();
        Expect.That(withoutRoots.Count == Stubs().Count - 1, "the checks file is not there");
        var codecs = S2Compiler.CodecFiles(withoutRoots, [Reference(ContractsSource())]);
        Expect.That(codecs.Count == 0, string.Join(", ", codecs));
    }

    [Test]
    public void AContractsProjectThatWritesItsOwnCodecsDoesNotCollideWithTheCodecsOfTheStubs()
    {
        var contracts = MetadataReference.CreateFromImage(
            S2Compiler.Image(ContractsSource(), "Acme.Links.Contracts", withCodecs: true)
        );
        var problems = S2Compiler.Problems(Stubs(), Scenario(), references: [contracts]);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
        var codecs = S2Compiler.CodecFiles(Stubs(), [contracts]);
        Expect.That(codecs.Count == 8, string.Join(", ", codecs));
    }

    [Test]
    public void TheTypesOfTheCatalogAreTheTypesTheWriterReadsFromTheHandWrittenSource()
    {
        var (catalog, diagnostics, _) = S2Compiler.Catalog(
            [("LinkContracts.cs", ContractsSource())],
            "Links API",
            "1.0"
        );
        Expect.That(catalog is not null && diagnostics.Count == 0, string.Join("\n", diagnostics));
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(File.ReadAllText(Catalog()), "Acme.Links.Contracts"),
                true,
                true
            ),
            CatalogCompare.Canonical(catalog!, true, true)
        );
        Expect.That(difference is null, difference ?? string.Empty);
    }

    [Test]
    public void TheCatalogOfTheWriterDiffersFromTheCatalogWhenTheFlagsAttributeIsMissingWhichIsWhatACiComparisonSees()
    {
        var (catalog, diagnostics, _) = S2Compiler.Catalog(
            [
                (
                    "LinkContracts.cs",
                    ReplaceOnce(
                        ContractsSource(),
                        "[DataContract]\n[Flags]\npublic enum",
                        "[DataContract]\npublic enum"
                    )
                ),
            ],
            "Links API",
            "1.0"
        );
        Expect.That(catalog is not null && diagnostics.Count == 0, string.Join("\n", diagnostics));
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(File.ReadAllText(Catalog()), "Acme.Links.Contracts"),
                true,
                true
            ),
            CatalogCompare.Canonical(catalog!, true, true)
        );
        Expect.That(
            difference is not null
                && difference.Contains("ConnectorOperations", StringComparison.Ordinal),
            difference ?? "no difference"
        );
    }

    [Test]
    public void TheStubsCompileAgainstTheHandWrittenTypesWithNoDiagnostic()
    {
        var problems = S2Compiler.Problems(
            Stubs(),
            Scenario(),
            references: [Reference(ContractsSource())]
        );
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public async Task ADuplexCallAndAServerStreamRunOnTheHandWrittenTypesOnBothCodecs()
    {
        var image = S2Compiler.Image(ContractsSource(), "Acme.Links.Contracts");
        var context = new ContractsContext(image);
        var (assembly, problems) = S2Compiler.Load(
            Stubs(),
            Scenario(),
            [MetadataReference.CreateFromImage(image)],
            context
        );
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType(NAMESPACE + ".ExistingTypesScenario")!
            .GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = await (
            (Task<IReadOnlyList<string>>)run.Invoke(null, [CancellationToken.None])!
        ).ConfigureAwait(false);
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>The load context of the run: the Contracts assembly, which the stubs refer to by name, and the platform.</summary>
    private sealed class ContractsContext : AssemblyLoadContext
    {
        private readonly Assembly _contracts;

        internal ContractsContext(byte[] image)
            : base(isCollectible: true)
        {
            using var stream = new MemoryStream(image);
            _contracts = LoadFromStream(stream);
        }

        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name == _contracts.GetName().Name ? _contracts : null;
    }

    private static void RefusesWith(string contracts, string code, string mention)
    {
        var problems = S2Compiler.Problems(Stubs(), references: [Reference(contracts)]);
        Expect.That(
            problems.Any(p =>
                p.Contains(code, StringComparison.Ordinal)
                && p.Contains(mention, StringComparison.Ordinal)
            ),
            $"expected {code} naming '{mention}', got: " + string.Join("\n", problems.Take(10))
        );
    }

    /// <summary>The compile error is the one of the named constant of <c>ExistingTypeChecks.g.cs</c>, and no other.</summary>
    private static void RefusesAtConstant(string contracts, string code, string constant)
    {
        var checks = Stubs().Single(f => f.Name == CHECKS).Text.Split('\n');
        var line =
            Array.FindIndex(checks, l => l.Contains(constant + " =", StringComparison.Ordinal)) + 1;
        Expect.That(line > 0, "the checks have no " + constant);
        var found = S2Compiler
            .Problems(Stubs(), references: [Reference(contracts)])
            .Where(p => p.Contains(code, StringComparison.Ordinal))
            .ToList();
        Expect.That(
            found.Count == 1
                && found[0].Contains(CHECKS + "(" + line + ",", StringComparison.Ordinal),
            $"expected one {code} at {CHECKS} line {line}, got: " + string.Join("\n", found)
        );
    }

    [Test]
    public void AContractsTypeWithoutAMemberOfTheCatalogFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(
                ContractsSource(),
                "    /// <summary>The label of the link.</summary>\n    [DataMember]\n    public required string Label { get; init; }\n\n",
                string.Empty
            ),
            "CS1061",
            "Label"
        );

    [Test]
    public void ATypeOfTheCatalogThatTheContractsLackFailsToCompile() =>
        RefusesWith(
            ContractsSource().Replace("LinkEntryDto", "LinkEntryRow", StringComparison.Ordinal),
            "CS0234",
            "LinkEntryDto"
        );

    [Test]
    public void AMemberOfAnotherTypeThanTheCatalogNamesFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(
                ContractsSource(),
                "public required Guid Id { get; init; }",
                "public required string Id { get; init; }"
            ),
            "CS0411",
            CHECKS
        );

    [Test]
    public void AnEnumWithoutAMemberOfTheCatalogFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(
                ContractsSource(),
                "\n    /// <summary>Withdrawn.</summary>\n    [EnumMember]\n    Revoked = 2,\n",
                string.Empty
            ),
            "CS0117",
            "Revoked"
        );

    [Test]
    public void ACaseThatDoesNotDeriveFromItsUnionFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(
                ContractsSource(),
                "public sealed record LinkRemoved : LinkEvent",
                "public sealed record LinkRemoved"
            ),
            "CS1503",
            "LinkRemoved"
        );

    [Test]
    public void TheOptionGivesTheSameFilesAsTheConfigKey()
    {
        var folder = Workspace.TempFolder("existing-types-config");
        try
        {
            File.Copy(Catalog(), Path.Combine(folder, "links.catalog.json"));
            File.WriteAllText(
                Path.Combine(folder, "opentransport.generator.json"),
                $$"""
                { "catalog": "links.catalog.json", "output": "out", "namespace": "{{NAMESPACE}}", "typesNamespace": "{{TYPES}}" }
                """
            );
            using var output = new StringWriter();
            using var error = new StringWriter();
            Expect.That(
                GeneratorCli.Run(["generate"], output, error, folder) == GeneratorCli.OK,
                error.ToString()
            );
            var written = Directory
                .GetFiles(Path.Combine(folder, "out"), "*.g.cs")
                .ToDictionary(p => Path.GetFileName(p)!, File.ReadAllText);
            var option = Stubs();
            Expect.That(
                written.Count == option.Count
                    && option.All(f => written.TryGetValue(f.Name, out var text) && text == f.Text),
                "the config key and the option differ"
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void CheckExitsOneWhenAStubFileIsStale()
    {
        var folder = Workspace.TempFolder("existing-types-check");
        try
        {
            File.Copy(Catalog(), Path.Combine(folder, "links.catalog.json"));
            string[] common =
            [
                "--catalog",
                "links.catalog.json",
                "--output",
                "out",
                "--namespace",
                NAMESPACE,
                "--types-namespace",
                TYPES,
            ];
            using var output = new StringWriter();
            using var error = new StringWriter();
            Expect.That(
                GeneratorCli.Run(["generate", .. common], output, error, folder) == GeneratorCli.OK,
                error.ToString()
            );
            Expect.That(
                GeneratorCli.Run(["check", .. common], output, error, folder) == GeneratorCli.OK,
                error.ToString()
            );
            var hub = Path.Combine(folder, "out", "StreamsHub.g.cs");
            File.AppendAllText(hub, "// edited\n");
            Expect.That(
                GeneratorCli.Run(["check", .. common], output, error, folder)
                    == GeneratorCli.REFUSED
                    && error.ToString().Contains("StreamsHub.g.cs", StringComparison.Ordinal),
                error.ToString()
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void AnEnumMemberWithAnotherValueThanTheCatalogFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(ContractsSource(), "Revoked = 2,", "Revoked = 3,"),
            "CS0020",
            CHECKS
        );

    [Test]
    public void AnEnumOfAnotherUnderlyingTypeThanTheCatalogFailsToCompile() =>
        RefusesWith(
            ReplaceOnce(ContractsSource(), "public enum LinkState", "public enum LinkState : long"),
            "CS0411",
            CHECKS
        );

    [Test]
    public void AFlagsEnumOfTheCatalogWithoutTheFlagsAttributeFailsToCompile() =>
        RefusesAtConstant(
            ReplaceOnce(
                ContractsSource(),
                "[DataContract]\n[Flags]\npublic enum",
                "[DataContract]\npublic enum"
            ),
            "CS0020",
            "CheckFlags_ConnectorOperations"
        );

    [Test]
    public void APlainEnumOfTheCatalogWithTheFlagsAttributeFailsToCompile() =>
        RefusesAtConstant(
            ReplaceOnce(
                ContractsSource(),
                "[DataContract]\npublic enum LinkState",
                "[DataContract]\n[Flags]\npublic enum LinkState"
            ),
            "CS0020",
            "CheckFlags_LinkState"
        );

    [Test]
    public void AnEnumMemberCalledFlagsDoesNotCollideWithTheFlagsCheck()
    {
        var folder = Workspace.TempFolder("existing-types-flags-member");
        try
        {
            var catalog = Path.Combine(folder, "links.catalog.json");
            File.WriteAllText(
                catalog,
                ReplaceOnce(
                    File.ReadAllText(Catalog()),
                    "{ \"name\": \"revoked\", \"value\": 2 }",
                    "{ \"name\": \"revoked\", \"value\": 2 }, { \"name\": \"flags\", \"value\": 3 }"
                )
            );
            var (exit, _, error, files) = Generate(catalog, "--types-namespace", TYPES);
            Expect.That(exit == GeneratorCli.OK, error);
            var contracts = ReplaceOnce(
                ContractsSource(),
                "    Revoked = 2,\n",
                "    Revoked = 2,\n\n    /// <summary>A member called like the check.</summary>\n    [EnumMember]\n    Flags = 3,\n"
            );
            var problems = S2Compiler.Problems(files, references: [Reference(contracts)]);
            Expect.That(problems.Count == 0, string.Join("\n", problems.Take(10)));
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void ANullabilityThatDiffersFromTheCatalogIsAWarningAndOnlyThat()
    {
        var contracts = ReplaceOnce(
            ContractsSource(),
            "public string? Label { get; init; }",
            "public string Label { get; init; } = string.Empty;"
        );
        var problems = S2Compiler.Problems(Stubs(), references: [Reference(contracts)]);
        Expect.That(
            problems.Count > 0
                && problems.All(p => p.Contains("warning CS8620", StringComparison.Ordinal)),
            string.Join("\n", problems.Take(10))
        );
    }

    [Test]
    public void EveryStubShapeCompilesAgainstTheTypesTheToolGeneratesForTheSameCatalog()
    {
        // unary, server-stream, client-stream, duplex, push, a record hub, an anonymous operation, unions with members
        byte[][] catalogs =
        [
            Workspace.SpecCatalog("duplex-hub"),
            Workspace.SpecCatalog("session-only-hub"),
            Workspace.SpecCatalog("anonymous"),
            Workspace.GoldenCatalog("shapes"),
            Workspace.GoldenCatalog("notes"),
        ];
        foreach (var bytes in catalogs)
        {
            var types = Workspace.Generate(bytes, "Acme.Types");
            var image = MetadataReference.CreateFromImage(
                S2Compiler.Image(types.Select(f => f.Text), "Acme.Types")
            );
            var model = CatalogReader.Read(bytes).Model!;
            var stubs = DtoEmitter.Emit(
                model,
                new GeneratorConfig(
                    "catalog.json",
                    "out",
                    "Acme.Stubs",
                    Layout.FilePerType,
                    true,
                    ServicesMode.Generate,
                    "Acme.Types"
                ),
                new SizeBudget(long.MaxValue)
            );
            Expect.That(
                stubs.All(f =>
                    !types.Any(t => t.Name == f.Name && t.Name != "ClosedUseRoots.g.cs")
                ),
                "a type is written in the stubs-only mode"
            );
            var problems = S2Compiler.Problems(stubs, references: [image]);
            Expect.That(
                problems.Count == 0,
                model.Title + ": " + string.Join("\n", problems.Take(10))
            );
        }
    }

    [Test]
    public void TheChecksStopAtTheSizeBudgetLikeTheOtherFiles()
    {
        var model = CatalogReader.Read(File.ReadAllBytes(Catalog())).Model!;
        var files = DtoEmitter.Emit(
            model,
            new GeneratorConfig(
                "catalog.json",
                "out",
                NAMESPACE,
                Layout.FilePerType,
                true,
                ServicesMode.Generate,
                TYPES
            ),
            new SizeBudget(200)
        );
        Expect.That(files.Count == 0, "the output is more than the budget and nothing is returned");
    }

    [Test]
    public void TheOptionIsRefusedWithAnInvalidNamespaceAndWithServicesIgnored()
    {
        var invalid = Generate(Catalog(), "--types-namespace", "1.Bad");
        Expect.That(invalid.Exit == GeneratorCli.USAGE && invalid.Files.Count == 0, invalid.Error);
        var ignored = Generate(Catalog(), "--types-namespace", TYPES, "--services", "ignored");
        Expect.That(
            ignored.Exit == GeneratorCli.USAGE
                && ignored.Files.Count == 0
                && ignored.Error.Contains("ignored", StringComparison.Ordinal),
            ignored.Error
        );
        var same = Generate(Catalog(), "--types-namespace", NAMESPACE);
        Expect.That(same.Exit == GeneratorCli.USAGE && same.Files.Count == 0, same.Error);
    }

    [Test]
    public void ANamespaceThatNamesAWindowsDeviceIsAcceptedForTheExistingTypesBecauseNoFileIsNamedAfterIt()
    {
        var (exit, _, error, files) = Generate(
            Catalog(),
            "--types-namespace",
            "Acme.Aux.Contracts"
        );
        Expect.That(exit == GeneratorCli.OK, error);
        Expect.That(
            files.Any(f =>
                f.Text.Contains(
                    "global::Acme.Aux.Contracts.LinkStreamDto",
                    StringComparison.Ordinal
                )
            ),
            "the namespace is not used"
        );
    }

    [Test]
    public void ClosedUsesAreRootedByTheirQualifiedNamesAndAnOpenGenericIsNeverARoot()
    {
        var folder = Workspace.TempFolder("existing-types-generic");
        try
        {
            var catalog = Path.Combine(folder, "pages.catalog.json");
            File.WriteAllText(
                catalog,
                """
                {
                  "format": "1.0",
                  "info": { "title": "Pages", "version": "1.0" },
                  "types": [
                    {
                      "name": "Page",
                      "entry": "object",
                      "parameters": ["T"],
                      "members": [{ "name": "items", "type": "list<T>", "position": 0 }]
                    },
                    {
                      "name": "Row",
                      "entry": "object",
                      "members": [{ "name": "id", "type": "int32", "position": 0 }]
                    }
                  ],
                  "closedUses": ["Page<Row>"],
                  "services": []
                }
                """,
                new UTF8Encoding(false)
            );
            var (exit, _, error, files) = Generate(catalog, "--types-namespace", TYPES);
            Expect.That(exit == GeneratorCli.OK, error);
            var roots = files.Single(f => f.Name == "ClosedUseRoots.g.cs").Text;
            Expect.That(
                roots.Contains(
                    "global::Acme.Links.Contracts.Page<global::Acme.Links.Contracts.Row> use0",
                    StringComparison.Ordinal
                ),
                roots
            );
            var checks = files.Single(f => f.Name == CHECKS).Text;
            Expect.That(
                checks.Contains("global::Acme.Links.Contracts.Row ", StringComparison.Ordinal)
                    && !checks.Contains("Contracts.Page", StringComparison.Ordinal),
                checks
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }
}
