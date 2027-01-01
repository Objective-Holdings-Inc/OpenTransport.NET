// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Generator.Tests;
using OpenTransport.Serialization.Tests;
using OpenTransport.Validation.Testing;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The producer side of the loop (slice S2b): the catalog the serialization generator writes from C# contract types is a
/// catalog the reference check accepts, that the strict reader of this tool accepts, that equals the spec's fixture where a
/// fixture exists, and that this tool turns back into contract types which compile next to the same generator.
/// </summary>
internal sealed class CatalogProofTests
{
    private const string FIXTURE_ROOTS = """


        internal abstract class FixtureRoots
        {
            [global::OpenTransport.Serialization.Generated.WireRoots]
            public abstract void Of(Page<int> a, Page<string> b, Page<Flat5> c);
        }
        """;

    internal static (string Name, string Text)[] FixtureSources() =>
        [
            (
                "FixtureContracts.cs",
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FixtureContracts.cs.txt"))
                    + FIXTURE_ROOTS
            ),
        ];

    private static string Written(
        (string Name, string Text)[] sources,
        string title,
        string version
    )
    {
        var (catalog, diagnostics, _) = S2Compiler.Catalog(sources, title, version);
        Expect.That(
            catalog is not null && diagnostics.Count == 0,
            "no catalog: " + string.Join("\n", diagnostics.Take(20))
        );
        return catalog!;
    }

    /// <summary>The objects fixture as the hand-written mirror writes it.</summary>
    private static string ObjectsMirror() =>
        Written(FixtureSources(), "Fixture of the object vectors", "1.0");

    /// <summary>The kitchen sink as the generator writes it.</summary>
    private static string KitchenSink() =>
        Written([("sink.cs", CatalogSamples.KITCHEN_SINK)], "Sink", "2.1");

    internal static void AcceptedByEverything(string name, string catalog)
    {
        var (exit, output) = CatalogCheckTool.Check(catalog);
        Expect.That(exit == 0, name + ": CatalogCheck refuses the catalog:\n" + output);
        Expect.That(output.Contains("catalog-check: ok", StringComparison.Ordinal), output);
        SpecAssert.IsValid(catalog);
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog));
        Expect.That(
            read.Model is not null,
            name
                + ": the strict reader refuses the catalog: "
                + string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    public void TheMirrorOfTheObjectFixtureIsAcceptedByCatalogCheckAndTheStrictReader() =>
        AcceptedByEverything("objects mirror", ObjectsMirror());

    [Test]
    public void TheKitchenSinkCatalogIsAcceptedByCatalogCheckAndTheStrictReader() =>
        AcceptedByEverything("kitchen sink", KitchenSink());

    [Test]
    public void TheCatalogOfNoTypesIsAcceptedByCatalogCheckAndTheStrictReader() =>
        AcceptedByEverything(
            "minimal",
            Written([("none.cs", "namespace N { }")], "Minimal API", "1.0")
        );

    [Test]
    public void TheContractsOfTheAotSmokeAreAcceptedByCatalogCheckAndTheStrictReader()
    {
        // the contracts the published binary reads its catalog of: hand-written ones and the types opentransport-gen wrote
        var generated = Workspace
            .Generate(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "dto.catalog.json")),
                "OpenTransport.AotSmoke.Dtos",
                publicTypes: false
            )
            .Select(f => (f.Name, f.Text));
        var hand = (
            "AotContracts.cs",
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AotContracts.cs.txt"))
        );
        AcceptedByEverything("aot smoke", Written([.. generated, hand], "AotSmoke", "7.1"));
    }

    [Test]
    public void TheClientDefaultsWriterCatalogWithEmptyServicesIsNotRequest()
    {
        var catalog = Written(
            [("defaults.cs", CatalogSamples.CLIENT_DEFAULTS)],
            "Client defaults",
            "1.0"
        );
        var (exit, output) = CatalogCheckTool.Check(catalog);
        Expect.That(exit != 0, "CatalogCheck accepted a clientDefault with no request:\n" + output);
        Expect.That(
            output.Contains("client-default-not-request", StringComparison.Ordinal),
            output
        );
        var findings = CatalogReader
            .Read(Encoding.UTF8.GetBytes(catalog), ServicesMode.Ignored)
            .Findings;
        Expect.That(
            findings.Any(f => f.Code == "client-default-not-request"),
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    public void TheClientDefaultsWriterCatalogWithTheFixtureServicesIsAccepted()
    {
        var written = System
            .Text.Json.Nodes.JsonNode.Parse(
                Written([("defaults.cs", CatalogSamples.CLIENT_DEFAULTS)], "Client defaults", "1.0")
            )!
            .AsObject();
        var fixtureText = CatalogCompare.InNamespace(
            Workspace.Text(Workspace.SpecCatalog("client-defaults")),
            "Acme.Defaults"
        );
        var fixture = System.Text.Json.Nodes.JsonNode.Parse(fixtureText)!.AsObject();
        var services = fixture["services"]!.DeepClone().AsArray();
        // client-defaults.catalog.json is format 1.0 (where omitting security means deny-all []);
        // format 1.1 requires roles to be stated (OT-CAT-121).
        foreach (var svc in services)
        {
            if (svc is System.Text.Json.Nodes.JsonObject obj && obj["security"] is null)
            {
                obj["security"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["roles"] = new System.Text.Json.Nodes.JsonArray(),
                };
            }
        }

        written["services"] = services;
        var spliced = written.ToJsonString();
        var (exit, output) = CatalogCheckTool.Check(spliced);
        Expect.That(exit == 0, "CatalogCheck refuses the spliced catalog:\n" + output);
        Expect.That(output.Contains("catalog-check: ok", StringComparison.Ordinal), output);
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(spliced), ServicesMode.Ignored);
        Expect.That(
            read.Model is not null,
            "the strict reader refuses the spliced catalog: "
                + string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    [Test]
    public void TheContractTypesOfTheClientDefaultsCatalogWriteTheTypesBack()
    {
        var types = Workspace
            .Generate(Workspace.SpecCatalog("client-defaults"))
            .Select(f => (f.Name, f.Text))
            .ToArray();
        var written = Written(types, "Client defaults", "1.0");
        var expected = Workspace.Text(Workspace.SpecCatalog("client-defaults"));
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "Acme.Contracts"),
                withoutText: true,
                withoutServices: true
            ),
            CatalogCompare.Canonical(written, withoutText: true, withoutServices: true)
        );
        Expect.That(difference is null, difference ?? string.Empty);
    }

    [Test]
    public void TheMirrorOfTheObjectFixtureWritesTheSpecCatalog()
    {
        var expected = Workspace.Text(Workspace.SpecCatalog("objects"));
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "OpenTransport.Serialization.Tests.Contracts"),
                withoutText: true,
                withoutServices: false
            ),
            CatalogCompare.Canonical(ObjectsMirror(), withoutText: true, withoutServices: false)
        );
        Expect.That(difference is null, difference ?? string.Empty);
    }

    [Test]
    [Arguments("objects")]
    [Arguments("rich")]
    public void TheContractTypesOfASpecCatalogWriteThatCatalogBack(string name)
    {
        // spec catalog -> this tool -> contract types -> the serialization generator in catalog mode -> catalog
        var title = name == "rich" ? "Atlas example API" : "Fixture of the object vectors";
        var version = name == "rich" ? "3.2" : "1.0";
        var types = Workspace
            .Generate(Workspace.SpecCatalog(name))
            .Select(f => (f.Name, f.Text))
            .ToArray();
        var written = Written(types, title, version);
        var expected = Workspace.Text(Workspace.SpecCatalog(name));
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "Acme.Contracts"),
                withoutText: true,
                withoutServices: true
            ),
            CatalogCompare.Canonical(written, withoutText: true, withoutServices: true)
        );
        Expect.That(difference is null, difference ?? string.Empty);
        AcceptedByEverything(name + " round trip", written);
    }

    [Test]
    public void TheTextOfTheRichCatalogIsTheOneDifferenceAndItIsTheDescriptions()
    {
        // S7 writes a description as a summary and the writer reads [Description] (S2b-Q2): the types are equal, the text is not
        var types = Workspace
            .Generate(Workspace.SpecCatalog("rich"))
            .Select(f => (f.Name, f.Text))
            .ToArray();
        var written = Written(types, "Atlas example API", "3.2");
        Expect.That(
            !written.Contains("\"description\"", StringComparison.Ordinal),
            "a description was invented"
        );
        Expect.That(
            Workspace
                .Text(Workspace.SpecCatalog("rich"))
                .Contains("\"description\"", StringComparison.Ordinal),
            "the fixture holds descriptions"
        );
    }

    [Test]
    [Arguments("mirror")]
    [Arguments("sink")]
    public void ContractsToCatalogToContractTypesCompileNextToTheSerializationGenerator(string name)
    {
        var catalog = name == "mirror" ? ObjectsMirror() : KitchenSink();
        var types = Workspace.Generate(Encoding.UTF8.GetBytes(catalog));
        var problems = S2Compiler.Problems(types);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void TheCatalogDoesNotDependOnTheOrderOfTheDeclarationsOrTheNameOfTheAssembly()
    {
        var first = KitchenSink();
        var second = KitchenSink();
        Expect.That(first == second, "two runs differ");
        // the same types in the reverse order of their declarations, split at the blank lines
        var parts = CatalogSamples.KITCHEN_SINK.Split("\n\n", StringSplitOptions.None);
        var header = parts[0] + "\n\n" + parts[1];
        var reversed = header + "\n\n" + string.Join("\n\n", parts.Skip(2).Reverse());
        var third = Written([("other/folder/Contracts.cs", reversed)], "Sink", "2.1");
        Expect.That(first == third, "the order of the declarations changed the catalog");
    }

    [Test]
    public void AnAssemblyThatHoldsTheCatalogGivesTheFileTheToolWritesAndANewRunChangesNothing()
    {
        var (catalog, diagnostics, output) = S2Compiler.Catalog(
            [("sink.cs", CatalogSamples.KITCHEN_SINK)],
            "Sink",
            "2.1"
        );
        Expect.That(catalog is not null && diagnostics.Count == 0, string.Join("\n", diagnostics));
        var folder = Workspace.TempFolder("extract");
        try
        {
            var dll = Path.Combine(folder, "Sink.dll");
            using (var stream = File.Create(dll))
            {
                var emitted = output.Emit(stream);
                Expect.That(
                    emitted.Success,
                    string.Join(
                        "\n",
                        emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    )
                );
            }

            var target = Path.Combine(folder, "out", "Sink.catalog.json");
            var first = Run("extract-catalog", "--assembly", dll, "--output", target);
            Expect.That(first.Exit == 0, first.Text);
            Expect.That(first.Text.Contains("written", StringComparison.Ordinal), first.Text);
            Expect.That(File.ReadAllText(target) == catalog, "the file is not the constant");
            Expect.That(
                File.ReadAllBytes(target).Take(3).SequenceEqual(new byte[] { 0x7B, 0x0A, 0x20 }),
                "the file starts with a byte-order mark or another line end"
            );
            var stamp = File.GetLastWriteTimeUtc(target);
            var second = Run("extract-catalog", "--assembly", dll, "--output", target);
            Expect.That(
                second.Exit == 0 && second.Text.Contains("unchanged", StringComparison.Ordinal),
                second.Text
            );
            Expect.That(
                File.GetLastWriteTimeUtc(target) == stamp,
                "an unchanged catalog was written again"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnAssemblyWithoutACatalogIsRefusedWithItsOwnFinding()
    {
        var run = S2Compiler.Plain("namespace N { public sealed class C { } }");
        var folder = Workspace.TempFolder("nocatalog");
        try
        {
            var dll = Path.Combine(folder, "None.dll");
            using (var stream = File.Create(dll))
            {
                Expect.That(run.Emit(stream).Success, "the empty assembly does not compile");
            }

            var result = Run(
                "extract-catalog",
                "--assembly",
                dll,
                "--output",
                Path.Combine(folder, "x.json")
            );
            Expect.That(result.Exit == 1, result.Text);
            Expect.That(
                result.Text.Contains("error OTG0010: no-catalog:", StringComparison.Ordinal),
                result.Text
            );
            Expect.That(!File.Exists(Path.Combine(folder, "x.json")), "a file was written");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>An assembly of the kitchen sink on disk, with its catalog; the folder is the caller's to remove.</summary>
    private static (string Dll, string Catalog) EmittedSink(string folder)
    {
        var (catalog, diagnostics, output) = S2Compiler.Catalog(
            [("sink.cs", CatalogSamples.KITCHEN_SINK)],
            "Sink",
            "2.1"
        );
        Expect.That(catalog is not null && diagnostics.Count == 0, string.Join("\n", diagnostics));
        var dll = Path.Combine(folder, "Sink.dll");
        using var stream = File.Create(dll);
        Expect.That(output.Emit(stream).Success, "the sink does not emit");
        return (dll, catalog!);
    }

    [Test]
    public void AFileThatIsNotAnAssemblyIsAFindingAboutTheInputAndNeverAnInternalError()
    {
        var folder = Workspace.TempFolder("badassembly");
        try
        {
            var (dll, _) = EmittedSink(folder);
            var bytes = File.ReadAllBytes(dll);
            var target = Path.Combine(folder, "out.json");
            var inputs = new (string Name, byte[] Content, bool MustBeRefused)[]
            {
                ("empty", [], true),
                ("one byte", [0x4D], true),
                ("text", Encoding.UTF8.GetBytes("this is not an assembly\n"), true),
                ("64 bytes", bytes[..64], true),
                ("200 bytes", bytes[..200], true),
                ("a third", bytes[..(bytes.Length / 3)], true),
                ("half", bytes[..(bytes.Length / 2)], true),
                ("all but the last byte", bytes[..^1], false),
            };
            foreach (var (name, content, mustBeRefused) in inputs)
            {
                var input = Path.Combine(folder, "bad.dll");
                File.WriteAllBytes(input, content);
                var result = Run("extract-catalog", "--assembly", input, "--output", target);
                Expect.That(
                    !result.Text.Contains("OTG0005", StringComparison.Ordinal),
                    name + " is reported as a defect of the tool: " + result.Text
                );
                if (mustBeRefused)
                {
                    Expect.That(
                        result.Exit == 1
                            && result.Text.Contains(
                                "error OTG0011: not-an-assembly:",
                                StringComparison.Ordinal
                            ),
                        name + ": " + result.Text
                    );
                }

                Expect.That(!File.Exists(target) || !mustBeRefused, name + " wrote a file");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AReferenceAssemblyHasNoCatalogAndSaysSo()
    {
        var (_, _, output) = S2Compiler.Catalog(
            [("sink.cs", CatalogSamples.KITCHEN_SINK)],
            "Sink",
            "2.1"
        );
        var folder = Workspace.TempFolder("referenceassembly");
        try
        {
            var dll = Path.Combine(folder, "Ref.dll");
            using (var stream = File.Create(dll))
            {
                var emitted = output.Emit(
                    stream,
                    options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
                        metadataOnly: true,
                        includePrivateMembers: false
                    )
                );
                Expect.That(emitted.Success, "the reference assembly does not emit");
            }

            var result = Run(
                "extract-catalog",
                "--assembly",
                dll,
                "--output",
                Path.Combine(folder, "x.json")
            );
            Expect.That(
                result.Exit == 1
                    && result.Text.Contains("error OTG0010: no-catalog:", StringComparison.Ordinal),
                result.Text
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AResponseFileHandsOverEveryPathAsItIsAndTheFileIsReplacedInOneStep()
    {
        var folder = Workspace.TempFolder("response");
        try
        {
            var (dll, catalog) = EmittedSink(folder);
            var name =
                "we ird $USER `echo X` $(echo Y) & ; 'q'"
                + (OperatingSystem.IsWindows() ? string.Empty : " \"d\"");
            var target = Path.Combine(folder, name, "catalog.json");
            var response = Path.Combine(folder, "args.rsp");
            File.WriteAllLines(
                response,
                ["extract-catalog", "--assembly", dll, "--output", target]
            );
            var result = Run("@" + response);
            Expect.That(result.Exit == 0, result.Text);
            Expect.That(File.ReadAllText(target) == catalog, "not the catalog");
            // the temporary file of the replacement is gone
            Expect.That(
                Directory.GetFileSystemEntries(Path.Combine(folder, name)).Length == 1,
                "a temporary file stayed"
            );
            // an old file is replaced as a whole
            File.WriteAllText(target, "old");
            var again = Run("@" + response);
            Expect.That(
                again.Exit == 0 && again.Text.Contains("written", StringComparison.Ordinal),
                again.Text
            );
            Expect.That(File.ReadAllText(target) == catalog, "the old file was not replaced");
            Expect.That(
                Directory.GetFileSystemEntries(Path.Combine(folder, name)).Length == 1,
                "a temporary file stayed"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void ASymbolicLinkIsRefusedAndWhatItPointsToIsNeverWritten()
    {
        if (OperatingSystem.IsWindows())
        {
            // a link needs a privilege on Windows; the check itself is the same code (FileSystemInfo.LinkTarget)
            return;
        }

        var folder = Workspace.TempFolder("link");
        try
        {
            var (dll, _) = EmittedSink(folder);
            var real = Path.Combine(folder, "precious.txt");
            File.WriteAllText(real, "precious");
            var link = Path.Combine(folder, "link.json");
            File.CreateSymbolicLink(link, real);
            var result = Run("extract-catalog", "--assembly", dll, "--output", link);
            Expect.That(
                result.Exit == 1
                    && result.Text.Contains(
                        "error OTG0009: unsafe-output:",
                        StringComparison.Ordinal
                    ),
                result.Text
            );
            Expect.That(
                File.ReadAllText(real) == "precious",
                "the file behind the link was written"
            );

            var folderLink = Path.Combine(folder, "folderlink");
            Directory.CreateSymbolicLink(folderLink, Path.Combine(folder));
            var inLink = Run(
                "extract-catalog",
                "--assembly",
                dll,
                "--output",
                Path.Combine(folderLink, "c.json")
            );
            Expect.That(
                inLink.Exit == 1 && inLink.Text.Contains("OTG0009", StringComparison.Ordinal),
                inLink.Text
            );
            var asFolder = Run("extract-catalog", "--assembly", dll, "--output", folder);
            Expect.That(
                asFolder.Exit == 1 && asFolder.Text.Contains("OTG0009", StringComparison.Ordinal),
                asFolder.Text
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnonymousHubCatalogIsAcceptedAndEmitsClientAndOpenApi()
    {
        var path = Path.Combine(
            SpecLocator.Find(),
            "conformance",
            "catalog",
            "anonymous-hub.catalog.json"
        );
        var text = File.ReadAllText(path);
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(text));
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        var model = read.Model!;
        var front = model.Services.Single(s => s.Id == "front");
        var lobby = front.Hubs.Single(h => h.Id == "lobby");
        var desk = front.Hubs.Single(h => h.Id == "desk");
        Expect.That(lobby.Operations.Single(o => o.Name == "Greet").Roles is null, "lobby/Greet");
        Expect.That(lobby.Operations.Single(o => o.Name == "Chat").Roles is null, "lobby/Chat");
        Expect.That(lobby.Operations.Single(o => o.Name == "Watch").Roles is null, "lobby/Watch");
        Expect.That(
            lobby.Operations.Single(o => o.Name == "Report").Roles?.SequenceEqual(["Admin"])
                == true,
            "lobby/Report"
        );
        Expect.That(
            lobby.Operations.Single(o => o.Name == "Retired").Roles is { Count: 0 },
            "lobby/Retired"
        );
        Expect.That(
            desk.Operations.Single(o => o.Name == "Profile").Roles?.SequenceEqual(["User"]) == true,
            "desk/Profile"
        );
        var kiosk = model.Services.Single(s => s.Id == "kiosk");
        Expect.That(
            kiosk.Hubs.Single(h => h.Id == "counter").Operations.Single(o => o.Name == "Next").Roles
                is null,
            "kiosk/counter/Next"
        );
        var open = model.Services.Single(s => s.Id == "open");
        Expect.That(open.Operations.Single(o => o.Name == "About").Roles is null, "open/About");
        Expect.That(
            open.Hubs.Single(h => h.Id == "board").Operations.Single(o => o.Name == "Show").Roles
                is null,
            "open/board/Show"
        );

        var openApi = Encoding.UTF8.GetString(OpenTransport.OpenApi.OpenApiEmitter.Emit(text));
        Expect.That(
            openApi.Contains("\"/front/lobby/greet\"", StringComparison.Ordinal),
            "OpenAPI"
        );
    }

    [Test]
    [Arguments("-/-")]
    [Arguments(".pdf/text")]
    [Arguments("text/.plain")]
    public void CatalogShapeRefusesLeadingPunctuationAndOversizedMediaTypes_OtCat067(
        string badMediaType
    )
    {
        var tooLong = new string('a', 128) + "/" + new string('b', 128);
        foreach (var mediaType in new[] { badMediaType, tooLong })
        {
            var json = $$"""
                {
                  "format": "1.1",
                  "info": { "title": "Bad media", "version": "1.0" },
                  "types": [],
                  "services": [
                    {
                      "id": "s",
                      "pattern": "s",
                      "security": { "roles": ["User"] },
                      "hubs": [],
                      "operations": [
                        {
                          "name": "Get",
                          "pattern": "get",
                          "shape": "file-download",
                          "method": "GET",
                          "transports": ["rest"],
                          "parameters": [],
                          "problems": [],
                          "file": { "mediaTypes": ["{{mediaType}}"], "maxBytes": 100 }
                        }
                      ]
                    }
                  ]
                }
                """;
            var read = CatalogReader.Read(Encoding.UTF8.GetBytes(json));
            Expect.That(
                read.Model is null && read.Findings.Count > 0,
                $"expected refusal for media type '{mediaType}'"
            );
        }
    }

    private static (int Exit, string Text) Run(params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = GeneratorCli.Run(arguments, output, error, Environment.CurrentDirectory);
        return (exit, output.ToString() + error);
    }
}
