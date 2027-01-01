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
using OpenTransport.ClientGenerator.Config;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Catalog format 1.1 (OT-CAT-097): a type is found by namespace and name, the contract types are written under the paths
/// of their namespaces, and every reference is <c>global::</c> qualified, so no namespace segment shadows anything.
/// </summary>
internal sealed class NamespaceTests
{
    private const string NAMESPACE = "Acme.Client";

    /// <summary>Namespace segments that would capture an unqualified <c>System</c>, <c>OpenTransport</c> or sibling name.</summary>
    private const string SHADOWING = """
        {
          "format": "1.1",
          "info": { "title": "Shadowing", "version": "1.0" },
          "types": [
            {
              "namespace": "A.B", "name": "Left", "entry": "object",
              "members": [{ "name": "right", "type": "B.C.Right", "position": 0 }]
            },
            { "namespace": "B.C", "name": "Right", "entry": "object", "members": [] },
            {
              "namespace": "Contracts.Items", "name": "Item", "entry": "object",
              "members": [
                { "name": "big", "type": "int128", "position": 0 },
                { "name": "id", "type": "uuid", "position": 1 },
                { "name": "left", "type": "A.B.Left", "position": 2 },
                { "name": "marks", "type": "list<Contracts.Items.Contracts.Mark>", "position": 3 },
                { "name": "stamp", "type": "Contracts.System.Stamp", "position": 4 },
                { "name": "tag", "type": "Contracts.OpenTransport.Tag", "position": 5 }
              ]
            },
            { "namespace": "Contracts.Items.Contracts", "name": "Mark", "entry": "enum", "underlying": "int32", "members": [{ "name": "none", "value": 0 }] },
            { "namespace": "Contracts.OpenTransport", "name": "Tag", "entry": "object", "members": [{ "name": "value", "type": "json", "position": 0 }] },
            { "namespace": "Contracts.System", "name": "Stamp", "entry": "object", "members": [{ "name": "at", "type": "datetime", "position": 0 }] }
          ],
          "services": [
            {
              "id": "items",
              "pattern": "v1",
              "mount": "items/session",
              "security": { "roles": [] },
              "hubs": [],
              "operations": [
                {
                  "name": "Get", "pattern": "items/{id}", "shape": "unary", "method": "GET",
                  "transports": ["rest", "websocket", "webtransport"],
                  "parameters": [{ "name": "id", "type": "uuid" }],
                  "response": "Contracts.Items.Item", "problems": []
                }
              ]
            }
          ]
        }
        """;

    private static byte[] Fixture(string name) => Workspace.SpecCatalog(name);

    [Test]
    public void TheContractTypesAreUnderThePathsOfTheirNamespaces()
    {
        var files = Workspace.GenerateServices(Fixture("namespaces"), NAMESPACE);
        var names = files.Select(f => f.Name).ToList();
        foreach (
            var expected in new[]
            {
                "A/Z.g.cs",
                "A/B/C.g.cs",
                "Contracts/Items/Item.g.cs",
                "Contracts/Orders/Item.g.cs",
                "Contracts/Queries/Page.g.cs",
                "MainClient.g.cs",
                "ItemsHubClient.g.cs",
            }
        )
        {
            Expect.That(names.Contains(expected), expected + ": " + string.Join(", ", names));
        }

        var item = files.Single(f => f.Name == "Contracts/Orders/Item.g.cs").Text;
        Expect.That(item.Contains("namespace Contracts.Orders;", StringComparison.Ordinal), item);
        var results = files.Single(f => f.Name == "Contracts/Queries/Results.g.cs").Text;
        Expect.That(
            results.Contains(
                "global::Contracts.Queries.Page<global::Contracts.Orders.Item>",
                StringComparison.Ordinal
            ),
            results
        );
    }

    [Test]
    public void ThePerNamespaceLayoutWritesOneFilePerNamespace()
    {
        var names = Workspace
            .GenerateServices(Fixture("namespaces"), NAMESPACE, Layout.PerNamespace)
            .Select(f => f.Name)
            .ToList();
        var expected = new[]
        {
            "A.g.cs",
            "A/B.g.cs",
            "Acme.Client.g.cs",
            "Contracts/Common.g.cs",
            "Contracts/Events.g.cs",
            "Contracts/Items.g.cs",
            "Contracts/Orders.g.cs",
            "Contracts/Queries.g.cs",
        };
        Expect.That(
            names.Where(n => n != "ClosedUseRoots.g.cs").SequenceEqual(expected),
            string.Join(", ", names)
        );
    }

    [Test]
    [Arguments("namespaces", Layout.FilePerType)]
    [Arguments("namespaces", Layout.PerNamespace)]
    [Arguments("dart-escapes", Layout.FilePerType)]
    public void TheFixtureCompiles(string fixture, Layout layout)
    {
        var problems = S2Compiler.Problems(
            Workspace.GenerateServices(Fixture(fixture), NAMESPACE, layout)
        );
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    [Arguments(NAMESPACE)]
    [Arguments("Contracts.Items")]
    public void NoNamespaceSegmentShadowsAFrameworkOrASiblingNamespace(string ns)
    {
        foreach (var layout in new[] { Layout.FilePerType, Layout.PerNamespace })
        {
            var problems = S2Compiler.Problems(
                Workspace.GenerateServices(Encoding.UTF8.GetBytes(SHADOWING), ns, layout)
            );
            Expect.That(problems.Count == 0, layout + "\n" + string.Join("\n", problems.Take(20)));
        }
    }

    [Test]
    public void ARunWritesTheFoldersChecksThemAndRemovesAFileThatIsGone()
    {
        var folder = Workspace.TempFolder("namespaces");
        try
        {
            var catalog = Path.Combine(folder, "catalog.json");
            File.WriteAllText(catalog, SHADOWING);
            var (exit, error) = Run(folder, "generate");
            Expect.That(exit == GeneratorCli.OK, error);
            var right = Path.Combine(folder, "out", "B", "C", "Right.g.cs");
            Expect.That(File.Exists(right), right);
            (exit, error) = Run(folder, "check");
            Expect.That(exit == GeneratorCli.OK, error);

            File.WriteAllText(
                catalog,
                SHADOWING
                    .Replace(
                        "\"members\": [{ \"name\": \"right\", \"type\": \"B.C.Right\", \"position\": 0 }]",
                        "\"members\": []",
                        StringComparison.Ordinal
                    )
                    .Replace(
                        "{ \"namespace\": \"B.C\", \"name\": \"Right\", \"entry\": \"object\", \"members\": [] },",
                        string.Empty,
                        StringComparison.Ordinal
                    )
            );
            (exit, error) = Run(folder, "generate");
            Expect.That(exit == GeneratorCli.OK, error);
            Expect.That(!File.Exists(right), "the file of a removed type stays: " + right);
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }

        static (int Exit, string Error) Run(string folder, string command)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(
                [command, "--catalog", "catalog.json", "--output", "out", "--namespace", NAMESPACE],
                output,
                error,
                folder
            );
            return (exit, error.ToString());
        }
    }

    [Test]
    [Arguments("../escape.g.cs")]
    [Arguments("A/../../escape.g.cs")]
    [Arguments("/tmp/escape.g.cs")]
    [Arguments("A\\\\B.g.cs")]
    [Arguments("A//B.g.cs")]
    public void AnEditedManifestPathThatLeavesTheNamespaceFoldersIsRefused(string listed)
    {
        var folder = Workspace.TempFolder("namespaces-manifest");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, OutputFolder.MANIFEST),
                "{ \"namespace\": \"" + NAMESPACE + "\", \"files\": [\"" + listed + "\"] }"
            );
            var (plan, findings) = OutputFolder.Plan(folder, NAMESPACE, []);
            Expect.That(plan is null && findings.Count == 1, listed);
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void ALinkedNamespaceFolderIsNotWrittenThroughNorRemovedFrom()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Workspace.TempFolder("namespaces-link");
        try
        {
            var outside = Path.Combine(folder, "outside");
            var output = Path.Combine(folder, "out");
            _ = Directory.CreateDirectory(outside);
            _ = Directory.CreateDirectory(output);
            _ = Directory.CreateSymbolicLink(Path.Combine(output, "A"), outside);
            var (plan, findings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile("A/Z.g.cs", DtoEmitter.MARKER)]
            );
            Expect.That(
                plan is null
                    && findings
                        .Single()
                        .Message.Contains("symbolic link", StringComparison.Ordinal),
                string.Join("; ", findings.Select(f => f.Message))
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void TheExistingTypesModeRefersToTheNamespacesOfTheCatalog()
    {
        var model = CatalogReader.Read(Encoding.UTF8.GetBytes(SHADOWING)).Model!;
        var files = DtoEmitter.Emit(
            model,
            new GeneratorConfig(
                "catalog.json",
                "out",
                NAMESPACE,
                Layout.FilePerType,
                true,
                ServicesMode.Generate,
                "Contracts"
            ),
            new SizeBudget(long.MaxValue)
        );
        var contracts = Workspace
            .GenerateServices(Encoding.UTF8.GetBytes(SHADOWING), NAMESPACE)
            .Where(f => f.Name.Contains('/', StringComparison.Ordinal))
            .ToList();
        var problems = S2Compiler.Problems([.. contracts, .. files]);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void SharedSimpleNameClosedOnlyByServiceExpressionCompiles()
    {
        const string catalog = """
            {
              "format": "1.1",
              "info": { "title": "ServiceClosed", "version": "1.0" },
              "types": [
                {
                  "namespace": "A", "name": "Page", "entry": "object",
                  "parameters": ["T"],
                  "members": [{ "name": "item", "type": "T", "position": 0 }]
                },
                {
                  "namespace": "B", "name": "Page", "entry": "object",
                  "members": [{ "name": "title", "type": "string", "position": 0 }]
                }
              ],
              "services": [
                {
                  "id": "svc",
                  "pattern": "v1",
                  "mount": "svc/session",
                  "hubs": [],
                  "operations": [
                    {
                      "name": "GetRest", "pattern": "get-rest", "shape": "unary", "method": "GET",
                      "transports": ["rest"],
                      "parameters": [],
                      "response": "A.Page<int32>",
                      "security": { "roles": null },
                      "problems": []
                    },
                    {
                      "name": "GetSession", "pattern": "get-session", "shape": "unary", "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "B.Page",
                      "response": "B.Page",
                      "security": { "roles": null },
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;

        var files = Workspace.GenerateServices(Encoding.UTF8.GetBytes(catalog), NAMESPACE);
        Expect.That(
            files.Any(f => f.Name == "SvcClient.g.cs"),
            "expected SvcClient.g.cs to be emitted"
        );
        var roots = files.FirstOrDefault(f => f.Name == ReservedNames.CLOSED_USE_ROOTS + ".g.cs");
        Expect.That(
            roots is not null
                && roots.Text.Contains("global::A.Page<int>", StringComparison.Ordinal),
            "expected ClosedUseRoots.g.cs to root global::A.Page<int> for the serialization generator"
        );
        var problems = S2Compiler.Problems(files);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void SharedSimpleNameClosedOnlyByAbstractBaseCompiles()
    {
        const string catalog = """
            {
              "format": "1.1",
              "info": { "title": "BaseClosed", "version": "1.0" },
              "types": [
                {
                  "namespace": "A", "name": "Page", "entry": "object",
                  "parameters": ["T"],
                  "members": [{ "name": "item", "type": "T", "position": 0 }]
                },
                {
                  "namespace": "B", "name": "Page", "entry": "object",
                  "members": [{ "name": "title", "type": "string", "position": 0 }]
                },
                {
                  "namespace": "C", "name": "Base", "entry": "object", "abstract": true,
                  "members": [{ "name": "page", "type": "A.Page<int32>", "position": 0 }]
                },
                {
                  "namespace": "C", "name": "Sub", "entry": "object", "parent": "C.Base",
                  "members": [{ "name": "name", "type": "string", "position": 1 }]
                }
              ],
              "services": [
                {
                  "id": "svc",
                  "pattern": "v1",
                  "mount": "svc/session",
                  "security": { "roles": [] },
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Get", "pattern": "get", "shape": "unary", "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "B.Page",
                      "response": "C.Sub",
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;

        var files = Workspace.GenerateServices(Encoding.UTF8.GetBytes(catalog), NAMESPACE);
        var problems = S2Compiler.Problems(files);
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    [Test]
    public void OutputFolderRefusesForeignFilesNestedManifestsDeviceNamesAndCaseDuplicates()
    {
        var folder = Workspace.TempFolder("namespaces-guards");
        try
        {
            var output = Path.Combine(folder, "out");
            var foreignDir = Path.Combine(output, "Contracts", "Items");
            _ = Directory.CreateDirectory(foreignDir);
            File.WriteAllText(
                Path.Combine(foreignDir, "Item.g.cs"),
                "// written by someone else\n"
            );

            var (foreignPlan, foreignFindings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile("Contracts/Items/Item.g.cs", DtoEmitter.MARKER + "\n")]
            );
            Expect.That(
                foreignPlan is null
                    && foreignFindings.Any(f =>
                        f.Message.Contains(
                            "not written by this generator",
                            StringComparison.Ordinal
                        )
                    ),
                string.Join("; ", foreignFindings.Select(f => f.Message))
            );

            var nestedDir = Path.Combine(output, "Nested");
            _ = Directory.CreateDirectory(nestedDir);
            File.WriteAllText(Path.Combine(nestedDir, OutputFolder.MANIFEST), "{}");
            var (nestedPlan, nestedFindings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile("Nested/Other.g.cs", DtoEmitter.MARKER + "\n")]
            );
            Expect.That(
                nestedPlan is null
                    && nestedFindings.Any(f =>
                        f.Message.Contains("another run's", StringComparison.Ordinal)
                    ),
                string.Join("; ", nestedFindings.Select(f => f.Message))
            );

            var (devicePlan, deviceFindings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile("Contracts/Aux.g.cs", DtoEmitter.MARKER + "\n")]
            );
            Expect.That(
                devicePlan is null
                    && deviceFindings.Any(f =>
                        f.Message.Contains("device name", StringComparison.Ordinal)
                    ),
                string.Join("; ", deviceFindings.Select(f => f.Message))
            );

            var longSegment = new string('A', 256);
            var (longPlan, longFindings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile($"{longSegment}/Item.g.cs", DtoEmitter.MARKER + "\n")]
            );
            Expect.That(
                longPlan is null
                    && longFindings.Any(f => f.Message.Contains("255", StringComparison.Ordinal)),
                string.Join("; ", longFindings.Select(f => f.Message))
            );

            var (casePlan, caseFindings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [
                    new GeneratedFile("Contracts/Item.g.cs", DtoEmitter.MARKER + "\n"),
                    new GeneratedFile("contracts/item.g.cs", DtoEmitter.MARKER + "\n"),
                ]
            );
            Expect.That(
                casePlan is null
                    && caseFindings.Any(f =>
                        f.Message.Contains("ignoring case", StringComparison.Ordinal)
                    ),
                string.Join("; ", caseFindings.Select(f => f.Message))
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void NameFindingsRefusesLibraryAndGeneratedClassCollisions()
    {
        const string libCatalog = """
            {
              "format": "1.1",
              "info": { "title": "Lib", "version": "1.0" },
              "types": [
                {
                  "namespace": "System", "name": "HashCode", "entry": "object",
                  "members": [{ "name": "value", "type": "int32", "position": 0 }]
                }
              ],
              "services": []
            }
            """;
        var libModel = CatalogReader.Read(Encoding.UTF8.GetBytes(libCatalog)).Model!;
        var libFindings = DtoEmitter.NameFindings(libModel, NAMESPACE);
        Expect.That(
            libFindings.Any(f => f.Message.Contains("System.HashCode", StringComparison.Ordinal)),
            string.Join("; ", libFindings.Select(f => f.Message))
        );

        const string genCatalog = """
            {
              "format": "1.1",
              "info": { "title": "Gen", "version": "1.0" },
              "types": [
                {
                  "namespace": "Acme.MainClient", "name": "Item", "entry": "object",
                  "members": []
                }
              ],
              "services": [
                {
                  "id": "main",
                  "pattern": "v1",
                  "mount": "main/session",
                  "security": { "roles": [] },
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Get", "pattern": "get", "shape": "unary", "method": "GET",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "response": "Acme.MainClient.Item",
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var genModel = CatalogReader.Read(Encoding.UTF8.GetBytes(genCatalog)).Model!;
        var genFindings = DtoEmitter.NameFindings(genModel, "Acme");
        Expect.That(
            genFindings.Any(f => f.Message.Contains("Acme.MainClient", StringComparison.Ordinal)),
            string.Join("; ", genFindings.Select(f => f.Message))
        );
    }

    /// <summary>
    /// The namespace check (OT-CAT-097) keeps one dictionary entry per namespace segment, keyed by the parent entry
    /// (<c>TypeRules.NamespaceTrie</c>), so the memory the reader allocates grows linearly with the text of the namespaces.
    /// A trie keyed by whole prefixes also allocates every prefix of every namespace, which grows with the square of the
    /// depth. The test first reads a catalog of 1,000 types at depth 8, to load the types and compile the reader. It then
    /// reads three catalogs of 1,000 types, each built anew for its depth (30, 60 and 120), on this thread. Each step is the
    /// difference of two reads, so the reader's fixed allocation cancels in it; the value compared is
    /// (second step - first step) / second step, the share of the second step's per-segment allocation that the first
    /// step's per-segment allocation does not account for. Measured, that share is 2.24% to 2.39% for linear code in twelve
    /// runs (Windows and Linux, Debug and Release, each run alone) and 25.7% for a trie keyed by prefixes (Debug, both
    /// systems). Allocated bytes are counted by the runtime for this thread. A second bound caps the bytes of the deepest
    /// read at 60 MiB. Linear code allocates at most about 41 million bytes there, so the bound has a margin of about 1.5
    /// times; it catches a rise in the cost of every segment, which the ratio cannot see when every segment is made dearer
    /// by the same factor.
    /// </summary>
    [Test]
    public void DeepNamespacesCheckLinearlyInTrie()
    {
        const int TYPES = 1_000;
        // The depth-8 read loads the types and compiles the reader: that cost is not the growth being measured.
        _ = AllocatedByRead(TrieCatalog(TYPES, 8));
        var at30 = AllocatedByRead(TrieCatalog(TYPES, 30));
        var at60 = AllocatedByRead(TrieCatalog(TYPES, 60));
        var at120 = AllocatedByRead(TrieCatalog(TYPES, 120));
        var firstStep = (double)(at60 - at30) / 30;
        var secondStep = (double)(at120 - at60) / 60;
        var excess = (secondStep - firstStep) / secondStep;
        var shown = excess.ToString("P1", CultureInfo.InvariantCulture);
        Expect.That(
            excess < 0.10,
            $"the share of the second step's per-segment allocation (depth 60-120) that the first step (depth 30-60) does not explain is {shown}, limit 10% (bytes at depths 30, 60, 120: {at30}, {at60}, {at120}); linear code gives about 2%, a trie keyed by prefixes about 26%"
        );
        // The ratio cannot see a regression that raises the cost of every segment by the same factor, so the bytes of the
        // deepest read are bounded as well.
        const long maxBytes = 60L * 1024 * 1024;
        Expect.That(
            at120 < maxBytes,
            $"reading {TYPES} types at depth 120 allocated {at120} bytes (limit {maxBytes} bytes)"
        );
    }

    private static long AllocatedByRead(byte[] catalog)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = CatalogReader.Read(catalog);
        var after = GC.GetAllocatedBytesForCurrentThread();
        Expect.That(
            result.Model is not null,
            "the catalog was refused: " + string.Join("; ", result.Findings.Select(f => f.Message))
        );
        return after - before;
    }

    private static byte[] TrieCatalog(int types, int depth)
    {
        var deep = string.Join('.', Enumerable.Repeat("A", depth));
        var sb = new StringBuilder();
        sb.Append(
            """{ "format": "1.1", "info": { "title": "Trie", "version": "1.0" }, "types": ["""
        );
        for (var i = 0; i < types; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "namespace": "N{{i}}.{{deep}}", "name": "Item", "entry": "object", "members": [] }"""
            );
        }

        sb.Append("""], "services": [] }""");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    [Test]
    public void NameFindingsDoesNotRetainNamespacePrefixes()
    {
        var sb = new StringBuilder();
        sb.Append(
            """{ "format": "1.1", "info": { "title": "PrefixAlloc", "version": "1.0" }, "types": ["""
        );
        var deepNs = string.Join('.', Enumerable.Repeat("A", 120));
        for (var i = 0; i < 10_000; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(
                CultureInfo.InvariantCulture,
                $$$"""{ "namespace": "N{{{i}}}.{{{deepNs}}}", "name": "Item", "entry": "object", "members": [] }"""
            );
        }

        sb.Append("""], "services": [] }""");
        var model = CatalogReader.Read(Encoding.UTF8.GetBytes(sb.ToString())).Model!;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var findings = DtoEmitter.NameFindings(model, "A");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Expect.That(
            findings.Count == 0,
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        // Span alternate lookups allocate only the small metadata sets (~a few MB).
        // Storing every namespace prefix string for 10,000 x 120-segment names allocates > 250 MB.
        const long maxBytes = 64L * 1024 * 1024;
        Expect.That(
            allocated < maxBytes,
            $"NameFindings allocated {allocated} bytes (limit {maxBytes} bytes)"
        );
    }

    [Test]
    public void OutputFolderCountIsChargedToBudget()
    {
        // Two types share Shared.Deep.Ns (identical name lengths: Alpha / Bravo) so the second
        // must add zero folder cost: usedBoth - usedOne must equal usedOne - sharedFolderCost.
        const string oneType = """
            {
              "format": "1.1",
              "info": { "title": "FolderBudget", "version": "1.0" },
              "types": [
                { "namespace": "Shared.Deep.Ns", "name": "Alpha", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        const string twoTypes = """
            {
              "format": "1.1",
              "info": { "title": "FolderBudget", "version": "1.0" },
              "types": [
                { "namespace": "Shared.Deep.Ns", "name": "Alpha", "entry": "object", "members": [] },
                { "namespace": "Shared.Deep.Ns", "name": "Bravo", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var config = new GeneratorConfig(
            "c.json",
            "out",
            "Acme",
            Layout.FilePerType,
            true,
            ServicesMode.Generate
        );
        var modelOne = CatalogReader.Read(Encoding.UTF8.GetBytes(oneType)).Model!;
        var modelTwo = CatalogReader.Read(Encoding.UTF8.GetBytes(twoTypes)).Model!;
        var budgetOne = new SizeBudget(64L * 1024 * 1024);
        var budgetTwo = new SizeBudget(64L * 1024 * 1024);
        Expect.That(
            DtoEmitter.Emit(modelOne, config, budgetOne).Count == 1 && !budgetOne.IsSpent,
            "expected single-type emit to succeed"
        );
        Expect.That(
            DtoEmitter.Emit(modelTwo, config, budgetTwo).Count == 2 && !budgetTwo.IsSpent,
            "expected two-type emit to succeed"
        );

        // Shared, Shared/Deep, Shared/Deep/Ns.
        string[] sharedFolders = ["Shared", "Shared/Deep", "Shared/Deep/Ns"];
        var sharedFolderCost = sharedFolders.Sum(f =>
            (long)(OutputFolder.FOLDER_BUDGET_COST + f.Length)
        );
        var entryCost = budgetOne.Used - sharedFolderCost;
        Expect.That(
            entryCost > 0,
            $"expected used ({budgetOne.Used}) > sharedFolderCost ({sharedFolderCost})"
        );
        Expect.That(
            budgetTwo.Used - budgetOne.Used == entryCost,
            $"expected second type in same namespace to add only entryCost ({entryCost}), got {budgetTwo.Used - budgetOne.Used}"
        );

        var exact = new SizeBudget(budgetTwo.Used);
        Expect.That(
            DtoEmitter.Emit(modelTwo, config, exact).Count == 2 && !exact.IsSpent,
            "expected emit at exact budget to succeed"
        );

        var oneLess = new SizeBudget(budgetTwo.Used - 1);
        Expect.That(
            DtoEmitter.Emit(modelTwo, config, oneLess).Count == 0 && oneLess.IsSpent,
            "expected emit one character below budget to spend budget"
        );
    }

    [Test]
    public void IgnoredServicesDoNotRootServiceExpressions()
    {
        const string catalog = """
            {
              "format": "1.1",
              "info": { "title": "IgnoredService", "version": "1.0" },
              "types": [
                { "namespace": "Acme", "name": "Ping", "entry": "object", "members": [] }
              ],
              "services": [
                {
                  "id": "svc",
                  "pattern": "v1",
                  "mount": "svc/session",
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Get", "pattern": "get", "shape": "unary", "method": "GET",
                      "transports": ["rest"],
                      "parameters": [],
                      "response": "Missing.Page<int32>",
                      "security": { "roles": null },
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var read = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog), ServicesMode.Ignored);
        Expect.That(
            read.Model is not null,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        var config = new GeneratorConfig(
            "c.json",
            "out",
            "Acme",
            Layout.FilePerType,
            true,
            ServicesMode.Ignored
        );
        var files = DtoEmitter.Emit(read.Model!, config, new SizeBudget(64L * 1024 * 1024));
        Expect.That(
            files.All(f => f.Name != ReservedNames.CLOSED_USE_ROOTS + ".g.cs"),
            "ignored services must not emit ClosedUseRoots.g.cs"
        );
    }

    [Test]
    public void ClosedUseRootsIsChargedToBudget()
    {
        const string withoutRoots = """
            {
              "format": "1.1",
              "info": { "title": "RootsBudget", "version": "1.0" },
              "types": [
                {
                  "namespace": "A", "name": "Page", "entry": "object",
                  "parameters": ["T"],
                  "members": [{ "name": "item", "type": "T", "position": 0 }]
                }
              ],
              "services": []
            }
            """;
        const string withRoots = """
            {
              "format": "1.1",
              "info": { "title": "RootsBudget", "version": "1.0" },
              "types": [
                {
                  "namespace": "A", "name": "Page", "entry": "object",
                  "parameters": ["T"],
                  "members": [{ "name": "item", "type": "T", "position": 0 }]
                }
              ],
              "closedUses": ["A.Page<int32>"],
              "services": []
            }
            """;
        var config = new GeneratorConfig(
            "c.json",
            "out",
            "Acme",
            Layout.FilePerType,
            true,
            ServicesMode.Generate
        );
        var modelWithout = CatalogReader.Read(Encoding.UTF8.GetBytes(withoutRoots)).Model!;
        var modelWith = CatalogReader.Read(Encoding.UTF8.GetBytes(withRoots)).Model!;
        var budgetWithout = new SizeBudget(64L * 1024 * 1024);
        var budgetWith = new SizeBudget(64L * 1024 * 1024);
        DtoEmitter.Emit(modelWithout, config, budgetWithout);
        var emitted = DtoEmitter.Emit(modelWith, config, budgetWith);
        Expect.That(
            emitted.Any(f => f.Name == ReservedNames.CLOSED_USE_ROOTS + ".g.cs")
                && !budgetWith.IsSpent,
            "expected ClosedUseRoots.g.cs to be emitted"
        );
        Expect.That(
            budgetWith.Used > budgetWithout.Used,
            $"expected ClosedUseRoots.g.cs to increase charged budget ({budgetWith.Used} vs {budgetWithout.Used})"
        );

        var exact = new SizeBudget(budgetWith.Used);
        Expect.That(
            DtoEmitter
                .Emit(modelWith, config, exact)
                .Any(f => f.Name == ReservedNames.CLOSED_USE_ROOTS + ".g.cs") && !exact.IsSpent,
            "expected emit at exact budget to succeed"
        );

        var oneLess = new SizeBudget(budgetWith.Used - 1);
        Expect.That(
            DtoEmitter.Emit(modelWith, config, oneLess).Count == 0 && oneLess.IsSpent,
            "expected emit one character below budget to spend budget"
        );

        // Early stop inside ClosedUseRoots before folder charging runs (budget covers Page only, not folder A).
        var limit = budgetWithout.Used - (OutputFolder.FOLDER_BUDGET_COST + 1);
        var earlyStop = new SizeBudget(limit);
        Expect.That(
            DtoEmitter.Emit(modelWith, config, earlyStop).Count == 0 && earlyStop.IsSpent,
            "expected early stop inside ClosedUseRoots.g.cs to return empty and spend budget"
        );
        var expectedUsed = limit + "global::A.Page<int> use0".Length;
        Expect.That(
            earlyStop.Used == expectedUsed,
            $"expected early-stop Used ({earlyStop.Used}) == {expectedUsed}"
        );
    }

    [Test]
    public void EveryEmittedGlobalLibraryTypeIsInEmittedLibraryTypes()
    {
        const string stringPayloadCatalog = """
            {
              "format": "1.1",
              "info": { "title": "Strings", "version": "1.0" },
              "types": [
                {
                  "namespace": "Contracts.Msg", "name": "Note", "entry": "object",
                  "members": [{ "name": "text", "type": "string", "position": 0 }]
                }
              ],
              "services": [
                {
                  "id": "msg",
                  "pattern": "v1",
                  "mount": "msg/session",
                  "security": { "roles": [] },
                  "hubs": [
                    {
                      "id": "updates",
                      "pattern": "updates",
                      "operations": [
                        {
                          "name": "Changed", "pattern": "changed", "shape": "push",
                          "transports": ["websocket", "webtransport"],
                          "parameters": [],
                          "response": "Contracts.Msg.Note",
                          "problems": []
                        }
                      ]
                    }
                  ],
                  "operations": [
                    {
                      "name": "Echo", "pattern": "echo", "shape": "unary", "method": "POST",
                      "transports": ["rest", "websocket", "webtransport"],
                      "parameters": [],
                      "request": "string",
                      "response": "string",
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var existingModel = CatalogReader.Read(Encoding.UTF8.GetBytes(SHADOWING)).Model!;
        var existingFiles = DtoEmitter.Emit(
            existingModel,
            new GeneratorConfig(
                "catalog.json",
                "out",
                NAMESPACE,
                Layout.FilePerType,
                true,
                ServicesMode.Generate,
                "Contracts"
            ),
            new SizeBudget(long.MaxValue)
        );
        var files = Workspace
            .GenerateServices(Fixture("namespaces"), NAMESPACE)
            .Concat(Workspace.GenerateServices(Fixture("duplex-hub"), NAMESPACE))
            .Concat(Workspace.Generate(Fixture("rich"), NAMESPACE, publicTypes: true))
            .Concat(Workspace.Generate(Fixture("client-defaults"), NAMESPACE, publicTypes: true))
            .Concat(
                Workspace.GenerateServices(Encoding.UTF8.GetBytes(stringPayloadCatalog), NAMESPACE)
            )
            .Concat(existingFiles)
            .ToList();
        var allowed = DtoEmitter.EmittedLibraryTypes;
        var allowedPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lib in allowed)
        {
            for (
                var dot = lib.IndexOf('.', StringComparison.Ordinal);
                dot >= 0;
                dot = lib.IndexOf('.', dot + 1, StringComparison.Ordinal)
            )
            {
                allowedPrefixes.Add(lib[..dot]);
            }
        }

        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var regex = new System.Text.RegularExpressions.Regex(
            @"global::((?:System|OpenTransport)\.[A-Za-z0-9_.]+)",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant
        );
        foreach (var file in files)
        {
            foreach (System.Text.RegularExpressions.Match match in regex.Matches(file.Text))
            {
                var candidate = match.Groups[1].Value.TrimEnd('.');
                if (
                    candidate.StartsWith(
                        "OpenTransport.Serialization.Generated.",
                        StringComparison.Ordinal
                    )
                )
                {
                    continue;
                }

                var covered = allowed.Contains(candidate) || allowedPrefixes.Contains(candidate);
                if (!covered)
                {
                    // Member accesses on a covered type (e.g. System.StringComparer.Ordinal) are allowed.
                    var lastDot = candidate.LastIndexOf('.', StringComparison.Ordinal);
                    while (lastDot > 0 && !covered)
                    {
                        var parent = candidate[..lastDot];
                        if (allowed.Contains(parent))
                        {
                            covered = true;
                        }

                        lastDot = parent.LastIndexOf('.', StringComparison.Ordinal);
                    }
                }

                if (!covered)
                {
                    missing.Add(candidate);
                }
            }
        }

        Expect.That(
            missing.Count == 0,
            "missing from DtoEmitter.EmittedLibraryTypes: " + string.Join(", ", missing)
        );
    }

    [Test]
    public void EnumOnlyCatalogIsChargedToBudget()
    {
        const string catalog = """
            {
              "format": "1.1",
              "info": { "title": "Enums", "version": "1.0" },
              "types": [
                {
                  "namespace": "Contracts", "name": "Color", "entry": "enum", "underlying": "int32",
                  "members": [{ "name": "red", "value": 0 }, { "name": "blue", "value": 1 }]
                }
              ],
              "services": []
            }
            """;
        var model = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog)).Model!;
        var budget = new SizeBudget(10);
        _ = DtoEmitter.Emit(
            model,
            new GeneratorConfig(
                "catalog.json",
                "out",
                NAMESPACE,
                Layout.FilePerType,
                true,
                ServicesMode.Generate
            ),
            budget
        );
        Expect.That(budget.IsSpent, "enum emission must charge the output budget");
    }

    [Test]
    public void ApplyRemovesBeforeWritingForSameName()
    {
        var folder = Workspace.TempFolder("namespaces-apply-order");
        try
        {
            var output = Path.Combine(folder, "out");
            _ = Directory.CreateDirectory(output);
            var name = "Item.g.cs";
            var content = DtoEmitter.MARKER + "\n// new\n";
            File.WriteAllText(Path.Combine(output, name), DtoEmitter.MARKER + "\n// old\n");
            OutputFolder.Apply(
                output,
                new OutputPlan([new GeneratedFile(name, content)], 0, [name])
            );
            Expect.That(
                File.Exists(Path.Combine(output, name))
                    && File.ReadAllText(Path.Combine(output, name)) == content,
                "Apply must remove before writing so case-only renames keep the new file"
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }

    [Test]
    public void CaseClashReportsFirstActualSpellingAndEveryDistinctClash()
    {
        const string catalog1 = """
            {
              "format": "1.1",
              "info": { "title": "Clash1", "version": "1.0" },
              "types": [
                { "namespace": "Acme.X", "name": "One", "entry": "object", "members": [] },
                { "namespace": "ACME.CD", "name": "Two", "entry": "object", "members": [] },
                { "namespace": "Acme.Cd", "name": "Three", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var r1 = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog1));
        Expect.That(
            r1.Findings.Any(f =>
                f.Code == "name-case-collision"
                && f.Path == "/types/2/namespace"
                && f.Message.Contains("ACME.CD", StringComparison.Ordinal)
            ),
            string.Join("; ", r1.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );

        const string catalog2 = """
            {
              "format": "1.1",
              "info": { "title": "Clash2", "version": "1.0" },
              "types": [
                { "namespace": "Contracts.API.Models", "name": "One", "entry": "object", "members": [] },
                { "namespace": "Contracts.Api.Other", "name": "Two", "entry": "object", "members": [] },
                { "namespace": "Contracts.Api.MODELS", "name": "Three", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var r2 = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog2));
        Expect.That(
            r2.Findings.Count(f => f.Code == "name-case-collision") == 2,
            string.Join("; ", r2.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
    }

    [Test]
    public void NameFindingsRefusesLibraryNamespacesHubClientsAndConfigNamespace()
    {
        const string libNsCatalog = """
            {
              "format": "1.1",
              "info": { "title": "LibNs", "version": "1.0" },
              "types": [
                { "namespace": "System.HashCode", "name": "Item", "entry": "object", "members": [] },
                { "namespace": "OpenTransport.Session", "name": "SessionClient", "entry": "object", "members": [] },
                { "namespace": "System", "name": "StringComparer", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var libNsModel = CatalogReader.Read(Encoding.UTF8.GetBytes(libNsCatalog)).Model!;
        var libNsFindings = DtoEmitter.NameFindings(libNsModel, NAMESPACE);
        Expect.That(
            libNsFindings.Count == 3 && libNsFindings.All(f => f.Code == "OTG0013"),
            string.Join("; ", libNsFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );

        const string configNsCatalog = """
            {
              "format": "1.1",
              "info": { "title": "CfgNs", "version": "1.0" },
              "types": [
                { "namespace": "Contracts", "name": "Item", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var cfgModel = CatalogReader.Read(Encoding.UTF8.GetBytes(configNsCatalog)).Model!;
        var cfgFindings = DtoEmitter.NameFindings(cfgModel, "Contracts.Item");
        Expect.That(
            cfgFindings.Any(f => f.Code == "OTG0013"),
            string.Join("; ", cfgFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );

        const string hubCatalog = """
            {
              "format": "1.1",
              "info": { "title": "HubColl", "version": "1.0" },
              "types": [
                { "namespace": "Acme.BoardHubClient", "name": "Item", "entry": "object", "members": [] }
              ],
              "services": [
                {
                  "id": "main",
                  "pattern": "v1",
                  "mount": "main/session",
                  "security": { "roles": [] },
                  "hubs": [
                    {
                      "id": "board",
                      "pattern": "board",
                      "operations": [
                        {
                          "name": "Get", "pattern": "get", "shape": "unary", "method": "GET",
                          "transports": ["rest", "websocket", "webtransport"],
                          "parameters": [],
                          "response": "Acme.BoardHubClient.Item",
                          "security": { "roles": null },
                          "problems": []
                        }
                      ]
                    }
                  ],
                  "operations": []
                }
              ]
            }
            """;
        var hubRead = CatalogReader.Read(Encoding.UTF8.GetBytes(hubCatalog));
        Expect.That(
            hubRead.Model is not null,
            string.Join("; ", hubRead.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        var hubFindings = DtoEmitter.NameFindings(hubRead.Model!, "Acme");
        Expect.That(
            hubFindings.Any(f =>
                f.Message.Contains("Acme.BoardHubClient", StringComparison.Ordinal)
            ),
            string.Join("; ", hubFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        var ignoredFindings = DtoEmitter.NameFindings(hubRead.Model!, "Acme", ServicesMode.Ignored);
        Expect.That(
            !ignoredFindings.Any(f =>
                f.Message.Contains("Acme.BoardHubClient", StringComparison.Ordinal)
            ),
            string.Join("; ", ignoredFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );

        const string jsonNodeCatalog = """
            {
              "format": "1.1",
              "info": { "title": "JsonNodeColl", "version": "1.0" },
              "types": [
                { "namespace": "OpenTransport.Serialization", "name": "JsonNode", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var jsonNodeRead = CatalogReader.Read(Encoding.UTF8.GetBytes(jsonNodeCatalog));
        Expect.That(
            jsonNodeRead.Model is null
                && jsonNodeRead.Findings.Any(f =>
                    f.Message.Contains(
                        "OpenTransport.Serialization.JsonNode",
                        StringComparison.Ordinal
                    )
                ),
            string.Join(
                "; ",
                jsonNodeRead.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message)
            )
        );
    }

    [Test]
    public void ConfigNamespaceAcceptsTypesInOrBelowItAndRefusesTypePrefixCollisions()
    {
        const string okCatalog = """
            {
              "format": "1.1",
              "info": { "title": "Ok", "version": "1.0" },
              "types": [
                { "namespace": "Acme.Links", "name": "RootLink", "entry": "object", "members": [] },
                { "namespace": "Acme.Links.Contracts", "name": "Link", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var okModel = CatalogReader.Read(Encoding.UTF8.GetBytes(okCatalog)).Model!;
        var okFindings = DtoEmitter.NameFindings(okModel, "Acme.Links");
        Expect.That(
            okFindings.Count == 0,
            string.Join("; ", okFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
        var folder = Workspace.TempFolder("config-ns-ok");
        try
        {
            var catalogPath = Path.Combine(folder, "c.json");
            var outputPath = Path.Combine(folder, "out");
            File.WriteAllText(catalogPath, okCatalog);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = GeneratorCli.Run(
                [
                    "generate",
                    "--catalog",
                    catalogPath,
                    "--output",
                    outputPath,
                    "--namespace",
                    "Acme.Links",
                ],
                stdout,
                stderr,
                folder
            );
            Expect.That(
                exit == GeneratorCli.OK,
                $"exit {exit}\nstdout: {stdout}\nstderr: {stderr}"
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }

        const string prefixCatalog = """
            {
              "format": "1.1",
              "info": { "title": "Prefix", "version": "1.0" },
              "types": [
                { "namespace": "Acme", "name": "Api", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var prefixModel = CatalogReader.Read(Encoding.UTF8.GetBytes(prefixCatalog)).Model!;
        var prefixFindings = DtoEmitter.NameFindings(prefixModel, "Acme.Api.Client");
        Expect.That(
            prefixFindings.Any(f => f.Code == "OTG0013"),
            string.Join("; ", prefixFindings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
    }

    [Test]
    public void GeneratedTypeNamesMatchesServiceEntriesAndSkipsRestOnlyServices()
    {
        var config = new GeneratorConfig(
            "catalog.json",
            "out",
            NAMESPACE,
            Layout.FilePerType,
            true,
            ServicesMode.Generate
        );
        foreach (var fixture in new[] { "namespaces", "duplex-hub" })
        {
            var model = CatalogReader.Read(Fixture(fixture)).Model!;
            var expected = ServiceEmitter
                .Entries(model, config)
                .Select(e => NAMESPACE + "." + e.Name)
                .Concat(
                    model
                        .Services.SelectMany(s => s.Hubs)
                        .Where(h => h.Record is not null)
                        .Select(h => NAMESPACE + "." + ServiceModel.Pascal(h.Id) + "RecordHandle")
                )
                .ToHashSet(StringComparer.Ordinal);
            var actual = ServiceEmitter
                .GeneratedTypeNames(model, NAMESPACE)
                .ToHashSet(StringComparer.Ordinal);
            Expect.That(
                expected.SetEquals(actual),
                fixture
                    + ": expected ["
                    + string.Join(", ", expected.Order(StringComparer.Ordinal))
                    + "], got ["
                    + string.Join(", ", actual.Order(StringComparer.Ordinal))
                    + "]"
            );
        }

        const string restOnly = """
            {
              "format": "1.1",
              "info": { "title": "RestOnly", "version": "1.0" },
              "types": [
                { "namespace": "Acme", "name": "Ping", "entry": "object", "members": [] }
              ],
              "services": [
                {
                  "id": "rest",
                  "pattern": "v1",
                  "mount": "rest/session",
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Get", "pattern": "get", "shape": "unary", "method": "GET",
                      "transports": ["rest"],
                      "parameters": [],
                      "response": "Acme.Ping",
                      "security": { "roles": null },
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var restRead = CatalogReader.Read(Encoding.UTF8.GetBytes(restOnly));
        Expect.That(
            restRead.Model is not null,
            string.Join(
                "; ",
                restRead.Findings.Select(f => f.Code + " " + f.Path + " " + f.Message)
            )
        );
        var restGenerated = ServiceEmitter.GeneratedTypeNames(restRead.Model!, "Acme").ToList();
        Expect.That(
            restGenerated.Count == 0,
            "REST-only service should emit no client/stub types, got: "
                + string.Join(", ", restGenerated)
        );
    }

    [Test]
    public void NameFindingsRefusesLibraryNamespacePrefixesAndAllowsDifferentCase()
    {
        const string catalog = """
            {
              "format": "1.1",
              "info": { "title": "LibPrefix", "version": "1.0" },
              "types": [
                { "namespace": "System", "name": "Threading", "entry": "object", "members": [] },
                { "namespace": "OpenTransport", "name": "Session", "entry": "object", "members": [] },
                { "namespace": "System", "name": "GUID", "entry": "object", "members": [] }
              ],
              "services": []
            }
            """;
        var model = CatalogReader.Read(Encoding.UTF8.GetBytes(catalog)).Model!;
        var findings = DtoEmitter.NameFindings(model, NAMESPACE);
        Expect.That(
            findings.Count == 2
                && findings.All(f => f.Code == "OTG0013")
                && findings.Any(f =>
                    f.Message.Contains("System.Threading", StringComparison.Ordinal)
                )
                && findings.Any(f =>
                    f.Message.Contains("OpenTransport.Session", StringComparison.Ordinal)
                )
                && !findings.Any(f => f.Message.Contains("System.GUID", StringComparison.Ordinal)),
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
    }

    [Test]
    public void PlanRewritesFileWhoseManifestEntryDiffersOnlyInCase()
    {
        var folder = Workspace.TempFolder("namespaces-case-rewrite");
        try
        {
            var output = Path.Combine(folder, "out");
            var dir = Path.Combine(output, "Contracts", "API");
            _ = Directory.CreateDirectory(dir);
            var content = DtoEmitter.MARKER + "\n// item\n";
            File.WriteAllText(Path.Combine(dir, "Item.g.cs"), content);
            File.WriteAllText(
                Path.Combine(output, OutputFolder.MANIFEST),
                $$$"""{ "namespace": "{{{NAMESPACE}}}", "files": ["Contracts/Api/Item.g.cs"] }"""
            );
            var (plan, findings) = OutputFolder.Plan(
                output,
                NAMESPACE,
                [new GeneratedFile("Contracts/API/Item.g.cs", content)]
            );
            Expect.That(
                plan is not null
                    && findings.Count == 0
                    && plan.ToWrite.Any(f => f.Name == "Contracts/API/Item.g.cs"),
                string.Join("; ", findings.Select(f => f.Message))
            );
        }
        finally
        {
            Workspace.DeleteTempFolder(folder);
        }
    }
}
