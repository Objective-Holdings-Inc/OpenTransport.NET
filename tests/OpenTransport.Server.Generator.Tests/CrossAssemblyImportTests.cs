using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generator;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

/// <summary>The import rules of cross-assembly composition (#263).</summary>
internal sealed partial class CrossAssemblyCompositionTests
{
    private const string CONTRACTS = """
        namespace Shared.Contracts;

        [DataContract]
        public sealed record Ack
        {
            [DataMember]
            public required string Message { get; init; }
        }

        public static class Tracker
        {
            public static int Calls;
        }

        [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
        public sealed class DemoService { }

        [OpenTransportService("other", "other", "other/session", Roles = ["User"])]
        public sealed class OtherService { }
        """;

    private const string IMPORT_DEMO_FROM_FEATURE =
        "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.PingEndpoint))]\n";

    private static string Endpoint(
        string className,
        string name,
        string pattern,
        string service = "DemoService",
        string named = ""
    ) =>
        $$"""
            [OpenTransportEndpoint(typeof(Shared.Contracts.{{service}}), "{{name}}", "{{pattern}}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All{{named}})]
            public sealed class {{className}}
            {
                public ValueTask<Shared.Contracts.Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Shared.Contracts.Ack { Message = "{{name}}" });
            }

            """;

    private static CompiledLibrary ContractsLibrary() =>
        ServerHarness.CompileLibraryWithBytes(CONTRACTS, "ImportContracts");

    private static CompiledLibrary Library(
        string source,
        string assemblyName,
        params CompiledLibrary[] references
    ) =>
        ServerHarness.CompileLibraryWithBytes(
            source,
            assemblyName,
            references.Select(r => r.Reference)
        );

    private static CompiledLibrary FeatureA(CompiledLibrary contracts) =>
        Library(
            "namespace Feature.A;\n" + Endpoint("PingEndpoint", "Ping", "ping"),
            "ImportFeatureA",
            contracts
        );

    private static ServerRun Host(string source, params CompiledLibrary[] references) =>
        ServerHarness.GenerateCatalog(
            source,
            extraReferences: references.Select(r => r.Reference),
            assemblyName: "ImportHost"
        );

    private static void AssertClean(ServerRun run)
    {
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
    }

    [Test]
    public async Task UnimportedAssembliesAndOtherServicesAreNeverComposed()
    {
        var contracts = ContractsLibrary();
        var transitive = Library(
            "namespace Feature.Transitive;\n"
                + Endpoint("TransitiveEndpoint", "Transitive", "transitive"),
            "ImportTransitive",
            contracts
        );
        var imported = Library(
            "namespace Feature.A;\n"
                + Endpoint("PingEndpoint", "Ping", "ping")
                + Endpoint("ElsewhereEndpoint", "Elsewhere", "elsewhere", "OtherService")
                + "public static class Uses { public static Type Transitive => typeof(Feature.Transitive.TransitiveEndpoint); }",
            "ImportFeatureA",
            contracts,
            transitive
        );
        var direct = Library(
            "namespace Feature.B;\n" + Endpoint("SecretEndpoint", "Secret", "secret"),
            "ImportFeatureB",
            contracts
        );

        var run = Host(IMPORT_DEMO_FROM_FEATURE, contracts, transitive, imported, direct);
        AssertUnimported(
            run,
            ("ImportFeatureA", "Shared.Contracts.OtherService"),
            ("ImportFeatureB", "Shared.Contracts.DemoService"),
            ("ImportTransitive", "Shared.Contracts.DemoService")
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var catalog = run.ReadCatalogJson([contracts, transitive, imported, direct]);
        Expect.That(catalog.Contains("\"Ping\"", StringComparison.Ordinal), catalog);
        foreach (var absent in new[] { "Transitive", "Secret", "Elsewhere" })
        {
            Expect.That(!catalog.Contains(absent, StringComparison.Ordinal), catalog);
        }

        Expect.That(
            !run.Files.Keys.Any(k => k.StartsWith("Other", StringComparison.Ordinal)),
            "a service that is not imported has no file"
        );

        var assembly = run.Load([contracts, transitive, imported, direct]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        InvokeMapDemoRest(
            assembly,
            app,
            RestHost.Start(new RestHostOptions(new AllowUserValidator()))
        );
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            using var client = app.GetTestClient();
            Expect.That(
                await GetStatus(client, "/api/ping", "user-token").ConfigureAwait(false)
                    == HttpStatusCode.OK,
                "imported endpoint"
            );
            foreach (var path in new[] { "/api/secret", "/api/transitive", "/other/elsewhere" })
            {
                var status = await GetStatus(client, path, "user-token").ConfigureAwait(false);
                Expect.That(status == HttpStatusCode.NotFound, $"{path}: {status}");
            }
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    private static void AssertUnimported(
        ServerRun run,
        params (string Assembly, string Service)[] expected
    )
    {
        var all = string.Join("\n", run.GeneratorDiagnostics);
        Expect.That(run.GeneratorDiagnostics.Length == expected.Length, all);
        foreach (var (assembly, service) in expected)
        {
            Expect.That(
                run.GeneratorDiagnostics.Count(d =>
                    d.Id == "OTSV0009"
                    && d.Severity == DiagnosticSeverity.Warning
                    && d.GetMessage(CultureInfo.InvariantCulture)
                        .Contains("assembly '" + assembly + ", ", StringComparison.Ordinal)
                    && d.GetMessage(CultureInfo.InvariantCulture)
                        .Contains("service '" + service + "'", StringComparison.Ordinal)
                ) == 1,
                assembly + " " + service + ": " + all
            );
        }
    }

    [Test]
    public void UnimportedEndpointsAndHubsWarnInHostsOnly()
    {
        var contracts = ContractsLibrary();
        var feature = FeatureA(contracts);
        var hubs = Library(
            """
            namespace Feature.Hubs;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
            public sealed class OrdersHub { }
            """,
            "ImportHubs",
            contracts
        );
        var nothing = Library(
            "namespace Feature.Empty; public sealed class Marker { public Shared.Contracts.Ack? Ack; }",
            "Empty",
            contracts
        );
        MetadataReference[] references =
        [
            contracts.Reference,
            feature.Reference,
            hubs.Reference,
            nothing.Reference,
        ];

        // A library that neither imports nor declares a service is not a host.
        AssertUnimported(Host("namespace Host.App;", contracts, feature, hubs, nothing));

        // An executable that imports nothing is a host that forgot.
        AssertUnimported(
            ServerHarness.GenerateCatalog(
                "namespace Host.App; public static class Program { public static void Main() { } }",
                extraReferences: references,
                outputKind: OutputKind.ConsoleApplication
            ),
            ("ImportFeatureA", "Shared.Contracts.DemoService"),
            ("ImportHubs", "Shared.Contracts.DemoService")
        );

        var partly = Host(IMPORT_DEMO_FROM_FEATURE, contracts, feature, hubs, nothing);
        AssertUnimported(partly, ("ImportHubs", "Shared.Contracts.DemoService"));
        var message = partly.GeneratorDiagnostics[0].GetMessage(CultureInfo.InvariantCulture);
        Expect.That(
            message.Contains(
                "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.Hubs.OrdersHub))]",
                StringComparison.Ordinal
            ),
            message
        );

        // A library that declares a service of its own composes it, so it is a host too.
        AssertUnimported(
            Host(
                """
                namespace Host.App;

                [OpenTransportService("own", "own", "own/session", Roles = ["User"])]
                public sealed class OwnService { }
                """,
                contracts,
                feature
            ),
            ("ImportFeatureA", "Shared.Contracts.DemoService")
        );
    }

    private static ServerRun Executable(params MetadataReference[] references) =>
        ServerHarness.GenerateCatalog(
            "namespace Host.App; public static class Program { public static void Main() { } }",
            extraReferences: references,
            outputKind: OutputKind.ConsoleApplication
        );

    [Test]
    public void PairsThatAReferencedLibraryComposesAreNotReported()
    {
        var contracts = ContractsLibrary();
        var feature = FeatureA(contracts);
        var other = Library(
            "namespace Feature.B;\n" + Endpoint("PongEndpoint", "Pong", "pong"),
            "ImportFeatureB",
            contracts
        );
        // It composes the imported feature and its own local endpoint.
        var composing = ServerHarness
            .GenerateCatalog(
                IMPORT_DEMO_FROM_FEATURE
                    + "namespace Lib.App;\n"
                    + Endpoint("LibraryEndpoint", "FromLibrary", "library"),
                extraReferences: [contracts.Reference, feature.Reference],
                assemblyName: "ImportLibrary"
            )
            .ToLibrary();

        AssertUnimported(Executable(contracts.Reference, feature.Reference, composing.Reference));
        var partial = Executable(
            contracts.Reference,
            feature.Reference,
            other.Reference,
            composing.Reference
        );
        AssertUnimported(partial, ("ImportFeatureB", "Shared.Contracts.DemoService"));
        var partialMessage = partial
            .GeneratorDiagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture);
        Expect.That(
            partialMessage.Contains(
                "is already composed by 'ImportLibrary, ",
                StringComparison.Ordinal
            )
                && partialMessage.Contains("in that library", StringComparison.Ordinal)
                && partialMessage.Contains(
                    "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.B.PongEndpoint))]",
                    StringComparison.Ordinal
                )
                && !partialMessage.Contains("to compose them add", StringComparison.Ordinal),
            partialMessage
        );

        // A library that declares the service composes its own endpoints without an import.
        var owning = ServerHarness
            .GenerateCatalog(
                CONTRACTS + "\n" + Endpoint("OwnEndpoint", "Own", "own"),
                assemblyName: "ImportContracts"
            )
            .ToLibrary();
        AssertUnimported(Executable(owning.Reference));

        // When an unimported assembly references the library that already composes the service,
        // neither library nor host can take an import: the composer's own endpoints must move out.
        var childOfOwning = Library(
            "namespace Feature.Child;\n" + Endpoint("ChildEndpoint", "Child", "child"),
            "ImportChild",
            owning
        );
        var circular = Executable(owning.Reference, childOfOwning.Reference);
        AssertUnimported(circular, ("ImportChild", "Shared.Contracts.DemoService"));
        var circularMessage = circular
            .GeneratorDiagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture);
        Expect.That(
            circularMessage.Contains(
                "is already composed by 'ImportContracts, ",
                StringComparison.Ordinal
            )
                && circularMessage.Contains(
                    "move the endpoints and hubs of 'ImportContracts, ",
                    StringComparison.Ordinal
                )
                && circularMessage.Contains(
                    "to an assembly that does not declare the service so that only the host composes",
                    StringComparison.Ordinal
                )
                && !circularMessage.Contains("OpenTransportImport", StringComparison.Ordinal),
            circularMessage
        );

        // When the composing library does not declare the service (only imports Feature.A) and
        // Feature.C references it, advise removing its imports and importing from the host.
        var importOnlyLib = ServerHarness
            .GenerateCatalog(
                IMPORT_DEMO_FROM_FEATURE
                    + "namespace Lib.ImportOnly;\npublic sealed class Marker { }\n",
                extraReferences: [contracts.Reference, feature.Reference],
                assemblyName: "ImportOnlyLib"
            )
            .ToLibrary();
        var featureC = Library(
            "namespace Feature.C;\npublic sealed class UsesLib { public Lib.ImportOnly.Marker? Marker; }\n"
                + Endpoint("CEndpoint", "FromC", "from-c"),
            "ImportFeatureC",
            contracts,
            importOnlyLib
        );
        var circularImportOnly = Executable(
            contracts.Reference,
            feature.Reference,
            importOnlyLib.Reference,
            featureC.Reference
        );
        AssertUnimported(circularImportOnly, ("ImportFeatureC", "Shared.Contracts.DemoService"));
        var circularImportOnlyMessage = circularImportOnly
            .GeneratorDiagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture);
        Expect.That(
            circularImportOnlyMessage.Contains(
                "is already composed by 'ImportOnlyLib, ",
                StringComparison.Ordinal
            )
                && circularImportOnlyMessage.Contains(
                    "remove its imports of the service, move any endpoints and hubs of 'ImportOnlyLib, ",
                    StringComparison.Ordinal
                )
                && circularImportOnlyMessage.Contains(
                    "and import from the host",
                    StringComparison.Ordinal
                )
                && !circularImportOnlyMessage.Contains(
                    "OpenTransportImport",
                    StringComparison.Ordinal
                ),
            circularImportOnlyMessage
        );
    }

    [Test]
    public void TheSuggestedImportNamesOnlyATypeTheReaderCanName()
    {
        var contracts = ContractsLibrary();
        var hidden = Endpoint("AEndpoint", "Hidden", "hidden")
            .Replace("public sealed class", "internal sealed class", StringComparison.Ordinal);
        var mixed = Library(
            "namespace Feature.A;\n" + hidden + Endpoint("ZEndpoint", "Seen", "seen"),
            "ImportFeatureA",
            contracts
        );
        var allHidden = Library("namespace Feature.A;\n" + hidden, "ImportFeatureA", contracts);
        static string Message(ServerRun run)
        {
            AssertUnimported(run, ("ImportFeatureA", "Shared.Contracts.DemoService"));
            return run.GeneratorDiagnostics[0].GetMessage(CultureInfo.InvariantCulture);
        }

        var suggested = Message(Executable(contracts.Reference, mixed.Reference));
        Expect.That(
            suggested.Contains("typeof(Feature.A.ZEndpoint)", StringComparison.Ordinal),
            suggested
        );
        foreach (
            var unnameable in new[]
            {
                Message(Executable(contracts.Reference, allHidden.Reference)),
                Message(Executable(contracts.Reference, mixed.Aliased("aliased"))),
            }
        )
        {
            Expect.That(
                !unnameable.Contains("typeof(", StringComparison.Ordinal)
                    && unnameable.Contains("no import is suggested", StringComparison.Ordinal),
                unnameable
            );
        }

        // Same when a referenced library already composes the service: name the composer, still suggest no import.
        var composerFeature = Library(
            "namespace Feature.Other;\n" + Endpoint("OtherEndpoint", "Other", "other"),
            "ImportOther",
            contracts
        );
        var composer = ServerHarness
            .GenerateCatalog(
                "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.Other.OtherEndpoint))]\nnamespace Lib.App;\n",
                extraReferences: [contracts.Reference, composerFeature.Reference],
                assemblyName: "ImportComposer"
            )
            .ToLibrary();
        foreach (
            var unnameable in new[]
            {
                Message(
                    Executable(
                        contracts.Reference,
                        composerFeature.Reference,
                        composer.Reference,
                        allHidden.Reference
                    )
                ),
                Message(
                    Executable(
                        contracts.Reference,
                        composerFeature.Reference,
                        composer.Reference,
                        mixed.Aliased("aliased")
                    )
                ),
            }
        )
        {
            Expect.That(
                unnameable.Contains(
                    "is already composed by 'ImportComposer, ",
                    StringComparison.Ordinal
                )
                    && unnameable.Contains("no import is suggested", StringComparison.Ordinal)
                    && !unnameable.Contains("typeof(", StringComparison.Ordinal)
                    && !unnameable.Contains("add the import", StringComparison.Ordinal),
                unnameable
            );
        }
    }

    [Test]
    public void TheUnimportedWarningStaysCachedAcrossAnUnrelatedEdit()
    {
        var contracts = ContractsLibrary();
        var feature = FeatureA(contracts);
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ImportHost",
            [
                CSharpSyntaxTree.ParseText(
                    "public static class Program { static void Main() { } }",
                    parse
                ),
            ],
            Host("namespace Host.App;", contracts, feature).Output.References,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ServerCatalogGenerator().AsSourceGenerator()],
            parseOptions: parse,
            driverOptions: new GeneratorDriverOptions(
                IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true
            )
        );
        driver = driver.RunGenerators(compilation);
        driver = driver.RunGenerators(
            compilation.AddSyntaxTrees(
                CSharpSyntaxTree.ParseText("internal static class Unrelated { }", parse)
            )
        );

        var steps = driver.GetRunResult().Results[0].TrackedSteps;
        Expect.That(steps.ContainsKey("UnimportedAssemblies"), string.Join(", ", steps.Keys));
        var reasons = steps["UnimportedAssemblies"]
            .SelectMany(s => s.Outputs)
            .Select(o => o.Reason)
            .ToList();
        Expect.That(
            reasons.Count == 1
                && reasons[0]
                    is IncrementalStepRunReason.Unchanged
                        or IncrementalStepRunReason.Cached,
            string.Join(", ", reasons)
        );
    }

    [Test]
    public void InvalidImportsAreOtsv0004()
    {
        var contracts = ContractsLibrary();
        var feature = FeatureA(contracts);
        foreach (
            var arguments in new[]
            {
                "typeof(Shared.Contracts.DemoService), null!",
                "null!, typeof(Feature.A.PingEndpoint)",
                "typeof(Nope), typeof(Feature.A.PingEndpoint)",
                "typeof(Shared.Contracts.DemoService), typeof(System.Collections.Generic.List<>)",
                "typeof(Shared.Contracts.Ack), typeof(Feature.A.PingEndpoint)",
                "typeof(Shared.Contracts.DemoService), typeof(Host.App.Marker)",
            }
        )
        {
            var run = Host(
                $"[assembly: OpenTransportImport({arguments})]\n"
                    + "namespace Host.App; public sealed class Marker { }",
                contracts,
                feature
            );
            AssertHasDiagnostic(run, "OTSV0004", "invalid-import");
            AssertNothingGenerated(run);
        }
    }

    [Test]
    public void DeadAndDuplicateImportsAreRefused()
    {
        var contracts = ContractsLibrary();
        var feature = Library(
            "namespace Feature.A;\n"
                + Endpoint("PingEndpoint", "Ping", "ping")
                + "public sealed class OtherMarker { }",
            "ImportFeatureA",
            contracts
        );
        var empty = Library("namespace Feature.Empty; public sealed class Marker { }", "Empty");

        var dead = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.Empty.Marker))]",
            contracts,
            empty
        );
        AssertHasDiagnostic(dead, "OTSV0005", "'Empty, ");
        AssertNothingGenerated(dead);

        const string own =
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]\n";
        var deadOwn = Host(own, contracts);
        AssertHasDiagnostic(deadOwn, "OTSV0005", "ImportContracts");

        var localOnly = Host(
            own + "namespace Host.App;\n" + Endpoint("LocalEndpoint", "LocalOnly", "local"),
            contracts
        );
        AssertClean(localOnly);
        Expect.That(
            localOnly.ReadCatalogJson([contracts]).Contains("LocalOnly", StringComparison.Ordinal),
            "local endpoints compose with an import of the service's own assembly"
        );

        var duplicate = Host(
            IMPORT_DEMO_FROM_FEATURE
                + "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.OtherMarker))]",
            contracts,
            feature
        );
        AssertHasDiagnostic(duplicate, "OTSV0006", "duplicate-import");
        AssertNothingGenerated(duplicate);
    }

    [Test]
    public void ContractsFeatureHostChainGeneratesDispatchInTheHostOnly()
    {
        var contracts = ServerHarness
            .GenerateCatalog(CONTRACTS, assemblyName: "ImportContracts")
            .ToLibrary();
        var featureRun = ServerHarness.GenerateCatalog(
            "namespace Feature.A;\n" + Endpoint("PingEndpoint", "Ping", "ping"),
            extraReferences: [contracts.Reference],
            assemblyName: "ImportFeatureA"
        );
        Expect.That(
            !featureRun.Files.Keys.Any(k => k.StartsWith("Demo", StringComparison.Ordinal)),
            "a contributor generates no service file: " + string.Join(", ", featureRun.Files.Keys)
        );
        var feature = featureRun.ToLibrary();
        AssertClean(Host(IMPORT_DEMO_FROM_FEATURE, contracts, feature));

        var composingContracts = ServerHarness
            .GenerateCatalog(
                CONTRACTS + "\n" + Endpoint("OwnEndpoint", "Own", "own"),
                assemblyName: "ImportContracts"
            )
            .ToLibrary();
        var clash = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]",
            composingContracts
        );
        AssertHasDiagnostic(clash, "OTSV0007", "Shared.Contracts.DemoCatalog");
        AssertNothingGenerated(clash);
    }

    [Test]
    public void TypeNamesThatGeneratedCodeCannotUseAreOtsv0007()
    {
        const string payload = """
            namespace Shared.Dto;

            [DataContract]
            public sealed record Payload
            {
                [DataMember]
                public required string Text { get; init; }
            }
            """;
        var contracts = ContractsLibrary();
        var first = Library(payload, "DupFirst");
        var second = Library(payload, "DupSecond");
        var feature = Library(
            """
            namespace Feature.A;

            [OpenTransportEndpoint(typeof(Shared.Contracts.DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Shared.Dto.Payload> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Shared.Dto.Payload { Text = "x" });
            }
            """,
            "ImportFeatureA",
            contracts,
            first
        );

        var ambiguous = Host(IMPORT_DEMO_FROM_FEATURE, contracts, feature, first, second);
        AssertHasDiagnostic(ambiguous, "OTSV0007", "DupFirst");
        AssertHasDiagnostic(ambiguous, "OTSV0007", "DupSecond");
        AssertNothingGenerated(ambiguous);

        var shadowed = Host(
            IMPORT_DEMO_FROM_FEATURE + "namespace Shared.Dto { public sealed class Payload { } }",
            contracts,
            feature,
            first
        );
        AssertHasDiagnostic(shadowed, "OTSV0007", "resolves to the type in assembly 'ImportHost");
        AssertNothingGenerated(shadowed);

        var aliased = ServerHarness.GenerateCatalog(
            IMPORT_DEMO_FROM_FEATURE,
            extraReferences: [contracts.Reference, feature.Reference, first.Aliased("hidden")],
            assemblyName: "ImportHost"
        );
        AssertHasDiagnostic(aliased, "OTSV0007", "extern alias");
        AssertNothingGenerated(aliased);
    }

    [Test]
    public void UnbindablePushHubsAreOtsv0008InHostAndContributor()
    {
        const string hub = """
            namespace Feature.A;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
            public sealed class OrdersHub
            {
                [OpenTransportPush("Changed", "changed")]
                public ValueTask<ClientPushResult> ChangedAsync(
                    Shared.Contracts.Ack payload,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();
            }
            """;
        var contracts = ContractsLibrary();
        var feature = Library(hub, "ImportFeatureA", contracts);
        var host = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.OrdersHub))]",
            contracts,
            feature
        );
        AssertHasDiagnostic(host, "OTSV0008", "does not implement IOpenTransportPushHub");
        AssertHasDiagnostic(host, "OTSV0008", "in assembly 'ImportFeatureA");
        AssertNothingGenerated(host);

        var contributor = Host(hub, contracts);
        AssertHasDiagnostic(contributor, "OTSV0008", "partial");
        AssertNothingGenerated(contributor);
    }

    [Test]
    public async Task SameNameHubsOfTwoAssembliesDispatchAndPush()
    {
        static string Hub(string ns, string id, string pattern) =>
            $$"""
                namespace {{ns}};

                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "{{pattern}}")]
                public sealed partial class OrdersHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public async ValueTask<Shared.Contracts.Ack> PingAsync(CancellationToken cancellationToken)
                    {
                        var pushed = await ChangedAsync(new Shared.Contracts.Ack { Message = "{{id}}-pushed" });
                        return new Shared.Contracts.Ack { Message = "{{id}}:" + pushed };
                    }

                    [OpenTransportPush("Changed", "changed")]
                    public partial ValueTask<ClientPushResult> ChangedAsync(Shared.Contracts.Ack payload);
                }
                """;

        var contracts = ContractsLibrary();
        var first = ServerHarness
            .GenerateCatalog(
                Hub("Feature.A", "orders-a", "a"),
                extraReferences: [contracts.Reference],
                assemblyName: "ImportFeatureA"
            )
            .ToLibrary();
        var second = ServerHarness
            .GenerateCatalog(
                Hub("Feature.B", "orders-b", "b"),
                extraReferences: [contracts.Reference],
                assemblyName: "ImportFeatureB"
            )
            .ToLibrary();
        var run = Host(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.OrdersHub))]
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.B.OrdersHub))]
            """,
            contracts,
            first,
            second
        );
        AssertClean(run);
        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindings.Contains("ordersAHub", StringComparison.Ordinal)
                && bindings.Contains("ordersBHub", StringComparison.Ordinal),
            bindings
        );

        var assembly = run.Load([contracts, first, second]);
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = CreateCatalog(assembly);
        // The path the hosted WebSocket and WebTransport helpers take.
        var createScope = assembly
            .GetType("Shared.Contracts.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;
        var scope = await (
            (ValueTask<SessionHandlerScope>)
                createScope.Invoke(
                    null,
                    [
                        provider,
                        new SessionScopeContext(
                            null,
                            SessionTransportKind.WebSocket,
                            SessionCodecKind.Json
                        ),
                        CancellationToken.None,
                    ]
                )!
        ).ConfigureAwait(false);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        scope.Attach?.Invoke(server);
        server.Start();
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        foreach (
            var (pattern, id, pascal) in new[]
            {
                ("a", "orders-a", "OrdersA"),
                ("b", "orders-b", "OrdersB"),
            }
        )
        {
            var channel = await client
                .OpenClientChannelAsync(
                    $"api/{pattern}/client",
                    new HashSet<string>(StringComparer.Ordinal) { $"api/{pattern}/changed" },
                    CancellationToken.None
                )
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                await WaitClientReady(assembly, $"WhenClientReady_{pascal}Async", server)
                    .WaitAsync(Wait)
                    .ConfigureAwait(false),
                "client channel ready"
            );
            var reply = await CallJsonAsync(client, $"api/{pattern}/ping", [], null)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(reply.Contains(id + ":Queued", StringComparison.Ordinal), reply);
            await AssertPushAsync(channel, $"api/{pattern}/changed", id + "-pushed")
                .ConfigureAwait(false);
        }
    }

    [Test]
    public void SameNameLocalPushHubsGetDistinctHintNames()
    {
        static string Hub(string ns, string id) =>
            $$"""
                namespace {{ns}}
                {
                    [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "{{id}}")]
                    public sealed partial class OrdersHub
                    {
                        [OpenTransportPush("Changed", "changed")]
                        public partial ValueTask<ClientPushResult> ChangedAsync(Shared.Contracts.Ack payload);
                    }
                }
                """;

        var contracts = ContractsLibrary();
        var run = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]\n"
                + Hub("Local.A", "first")
                + "\n"
                + Hub("Local.B", "second"),
            contracts
        );
        AssertClean(run);
        Expect.That(
            run.Files.ContainsKey("Local.A.OrdersHub.Push.g.cs")
                && run.Files.ContainsKey("Local.B.OrdersHub.Push.g.cs"),
            string.Join(", ", run.Files.Keys)
        );
    }

    [Test]
    public void ImportedRolesKeepTheirThreeStatesAndInvalidRolesFailClosed()
    {
        const string roles = """
            namespace Feature.A;

            public static class Known
            {
                public const string Admin = "Admin";
            }

            public sealed class Auditor { }

            """;
        var contracts = ContractsLibrary();
        var valid = Library(
            roles
                + Endpoint("PingEndpoint", "Ping", "ping", named: ", Roles = null")
                + Endpoint("LockedEndpoint", "Locked", "locked", named: ", Roles = []")
                + Endpoint("LiteralEndpoint", "Literal", "literal", named: ", Roles = [\"Admin\"]")
                + Endpoint(
                    "ConstEndpoint",
                    "Constant",
                    "constant",
                    named: ", Roles = [Known.Admin]"
                )
                + Endpoint(
                    "NameofEndpoint",
                    "Nameof",
                    "nameof",
                    named: ", Roles = [nameof(Auditor)]"
                ),
            "ImportFeatureA",
            contracts
        );
        foreach (var catalogEnabled in new[] { true, false })
        {
            var run = ServerHarness.GenerateCatalog(
                IMPORT_DEMO_FROM_FEATURE,
                properties: catalogEnabled
                    ? null
                    : new Dictionary<string, string>
                    {
                        ["build_property.OpenTransportCatalog"] = "false",
                    },
                extraReferences: [contracts.Reference, valid.Reference]
            );
            AssertClean(run);
            var catalog = run.Files["DemoCatalog.g.cs"];
            foreach (
                var (operation, expected) in new[]
                {
                    ("Ping", "null"),
                    ("Locked", "[]"),
                    ("Literal", "[\"Admin\"]"),
                    ("Constant", "[\"Admin\"]"),
                    ("Nameof", "[\"Auditor\"]"),
                }
            )
            {
                var descriptor =
                    $"[Op_{operation}] = new(Op_{operation}, global::OpenTransport.Session.CallShape.Unary, [], {expected}, problems: [])";
                Expect.That(catalog.Contains(descriptor, StringComparison.Ordinal), catalog);
            }
        }

        foreach (
            var (named, id, text) in new[]
            {
                (", Roles = [\"bad role\"]", "OTS0030", "invalid-name"),
                (", Roles = [\"Admin\", \"Admin\"]", "OTS0039", "schema"),
                (", Roles = [\"Admin\", null!]", "OTSV0002", "non-null"),
            }
        )
        {
            var invalid = Library(
                "namespace Feature.A;\n" + Endpoint("PingEndpoint", "Ping", "ping", named: named),
                "ImportFeatureA",
                contracts
            );
            foreach (var catalogEnabled in new[] { true, false })
            {
                var run = ServerHarness.GenerateCatalog(
                    IMPORT_DEMO_FROM_FEATURE,
                    properties: catalogEnabled
                        ? null
                        : new Dictionary<string, string>
                        {
                            ["build_property.OpenTransportCatalog"] = "false",
                        },
                    extraReferences: [contracts.Reference, invalid.Reference],
                    assemblyName: "ImportHost"
                );
                AssertHasDiagnostic(run, id, text);
                AssertHasDiagnostic(run, id, "in assembly 'ImportFeatureA");
                AssertNothingGenerated(run);
            }
        }
    }

    [Test]
    public async Task ImportedEndpointDeniesWith401And403AndTheHandlerNeverRuns()
    {
        var contracts = ContractsLibrary();
        var feature = Library(
            """
            namespace Feature.A;

            [OpenTransportEndpoint(typeof(Shared.Contracts.DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = ["Admin"])]
            public sealed class PingEndpoint
            {
                public ValueTask<Shared.Contracts.Ack> HandleAsync(CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref Shared.Contracts.Tracker.Calls);
                    return ValueTask.FromResult(new Shared.Contracts.Ack { Message = "ran" });
                }
            }
            """,
            "ImportFeatureA",
            contracts
        );
        var run = Host(IMPORT_DEMO_FROM_FEATURE, contracts, feature);
        AssertClean(run);
        var assembly = run.Load([contracts, feature]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        InvokeMapDemoRest(
            assembly,
            app,
            RestHost.Start(new RestHostOptions(new AllowUserValidator()))
        );
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            using var http = app.GetTestClient();
            var anonymous = await GetStatus(http, "/api/ping", token: null).ConfigureAwait(false);
            Expect.That(anonymous == HttpStatusCode.Unauthorized, $"anonymous {anonymous}");
            var user = await GetStatus(http, "/api/ping", "user-token").ConfigureAwait(false);
            Expect.That(user == HttpStatusCode.Forbidden, $"user {user}");
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);
        foreach (var (token, status) in new[] { ((string?)null, 401), ("user-token", 403) })
        {
            var scope = scopeFactory(provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var server = new SessionServer(
                pair.Server,
                new OpenTransport.Session.SessionOptions { AllowAnonymous = true },
                new AllowUserValidator(),
                catalog,
                scope.Handler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                token is null ? null : (_, _) => new ValueTask<string?>(token)
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var stream = await client
                .OpenCallAsync(new Open("api/ping", []), CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var frame = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(frame.Type == FrameType.Problem, $"expected a problem, got {frame.Type}");
            var reason = ProtocolCodec.ReadProblem(
                SessionCodecKind.Json,
                frame.Payload.Span,
                out var problem
            );
            Expect.That(
                reason == WireReason.None && problem?.Status == status,
                $"expected {status}, got {problem?.Status}"
            );
        }

        var tracker = System
            .Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly)!
            .Assemblies.Single(a => a.GetName().Name == "ImportContracts")
            .GetType("Shared.Contracts.Tracker")!;
        Expect.That(
            (int)tracker.GetField("Calls")!.GetValue(null)! == 0,
            "a refused call must not reach the handler"
        );
    }

    [Test]
    public void OutputDoesNotDependOnReferenceOrImportOrder()
    {
        var contracts = ContractsLibrary();
        var first = FeatureA(contracts);
        var second = Library(
            "namespace Feature.B;\n" + Endpoint("PongEndpoint", "Pong", "pong"),
            "ImportFeatureB",
            contracts
        );
        const string importSecond =
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.B.PongEndpoint))]\n";

        var forward = Host(IMPORT_DEMO_FROM_FEATURE + importSecond, contracts, first, second);
        var backward = Host(importSecond + IMPORT_DEMO_FROM_FEATURE, second, first, contracts);
        AssertClean(forward);
        AssertClean(backward);
        Expect.That(
            forward.Files.Count == backward.Files.Count
                && forward.Files.All(f =>
                    backward.Files.TryGetValue(f.Key, out var text) && text == f.Value
                ),
            "the generated files must be identical"
        );
    }

    [Test]
    public void NonPublicAttributedMethodsAreReportedOnceInHostAndContributor()
    {
        const string hub = """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ImportHost")]

            namespace Feature.A;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
            public partial class OrdersHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                internal ValueTask<Shared.Contracts.Ack> PingAsync(CancellationToken cancellationToken) =>
                    throw new NotImplementedException();

                [OpenTransportOperation("Secret", "secret", Transports = OpenTransportTransports.Session)]
                protected ValueTask<Shared.Contracts.Ack> SecretAsync(CancellationToken cancellationToken) =>
                    throw new NotImplementedException();

                [OpenTransportPush("Changed", "changed")]
                private ValueTask<ClientPushResult> ChangedAsync(
                    Shared.Contracts.Ack payload,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();
            }
            """;
        var contracts = ContractsLibrary();
        var feature = Library(hub, "ImportFeatureA", contracts);
        var host = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.OrdersHub))]",
            contracts,
            feature
        );
        AssertHasDiagnostic(
            host,
            "OTSV0002",
            "'OrdersHub.PingAsync' is only valid on a public method"
        );
        AssertHasDiagnostic(
            host,
            "OTSV0002",
            "'OrdersHub.SecretAsync' is only valid on a public method"
        );
        AssertHasDiagnostic(
            host,
            "OTSV0002",
            "'OrdersHub.ChangedAsync' is only valid on a public method"
        );
        AssertHasDiagnostic(host, "OTSV0002", "(symbol '");
        AssertHasDiagnostic(host, "OTSV0002", "in assembly 'ImportFeatureA");
        Expect.That(
            host.DiagnosticIds.Count(id => id == "OTSV0002") == 3,
            string.Join("\n", host.GeneratorDiagnostics)
        );
        AssertNothingGenerated(host);

        var contributor = Host(hub, contracts);
        AssertHasDiagnostic(contributor, "OTSV0002", "is only valid on a public method");
        AssertNothingGenerated(contributor);
    }

    [Test]
    public void ContributorHubsAreHeldToTheCatalogRules()
    {
        static string Hub(string id, string pushes) =>
            $$"""
                namespace Feature.A;

                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "orders")]
                public sealed partial class OrdersHub
                {
                    {{pushes}}
                }
                """;

        const string changed = """
            [OpenTransportPush("Changed", "changed")]
            public partial ValueTask<ClientPushResult> ChangedAsync(Shared.Contracts.Ack payload);
            """;
        const string changedAgain = """

            [OpenTransportPush("Changed", "changed-again")]
            public partial ValueTask<ClientPushResult> ChangedAgainAsync(Shared.Contracts.Ack payload);
            """;
        var contracts = ContractsLibrary();

        var invalidId = Host(Hub("Orders Hub", changed), contracts);
        AssertHasDiagnostic(invalidId, "OTS0030", "Orders Hub");
        AssertNothingGenerated(invalidId);

        var duplicatePush = Host(Hub("orders", changed + changedAgain), contracts);
        AssertHasDiagnostic(duplicatePush, "OTS0037", "duplicate-operation-name");
        AssertNothingGenerated(duplicatePush);
    }

    [Test]
    public void ContributorPushHelperNamesNeverCollide()
    {
        static string Hub(string className, string id) =>
            $$"""
                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "{{id}}")]
                public sealed partial class {{className}}
                {
                    [OpenTransportPush("Changed", "changed")]
                    public partial ValueTask<ClientPushResult> ChangedAsync(Shared.Contracts.Ack payload);
                }

                """;

        var run = Host(
            "namespace Feature.A;\n"
                + "public partial class A\n{\n"
                + Hub("BHub", "nested")
                + "}\n"
                + Hub("ABHub", "flat")
                + Hub("A_BHub", "under"),
            ContractsLibrary()
        );
        AssertClean(run);
        var source = string.Concat(run.Files.Values);
        foreach (
            var name in new[]
            {
                "A_BHubOpenTransportPush",
                "ABHubOpenTransportPush",
                "A_BHubOpenTransportPush_1",
            }
        )
        {
            Expect.That(
                source.Contains("static class " + name + "\r", StringComparison.Ordinal)
                    || source.Contains("static class " + name + "\n", StringComparison.Ordinal),
                source
            );
        }
    }

    [Test]
    public void HubsDerivedFromAPushHubAreOtsv0008()
    {
        const string baseHub = """
            namespace Feature.Base;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "base", "base")]
            public partial class BaseHub
            {
                [OpenTransportPush("Changed", "changed")]
                public partial ValueTask<ClientPushResult> ChangedAsync(Shared.Contracts.Ack payload);
            }

            """;
        const string derivedPush = """
            namespace Host.App
            {
                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "derived", "derived")]
                public sealed partial class DerivedHub : Feature.Base.BaseHub
                {
                    [OpenTransportPush("Removed", "removed")]
                    public partial ValueTask<ClientPushResult> RemovedAsync(Shared.Contracts.Ack payload);
                }
            }
            """;
        const string derivedOperation = """
            namespace Host.App
            {
                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "derived", "derived")]
                public sealed class DerivedHub : Feature.Base.BaseHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Shared.Contracts.Ack> PingAsync(CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Shared.Contracts.Ack { Message = "x" });
                }
            }
            """;
        const string own =
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]\n";
        var contracts = ContractsLibrary();
        var built = ServerHarness
            .GenerateCatalog(
                baseHub,
                extraReferences: [contracts.Reference],
                assemblyName: "ImportFeatureBase"
            )
            .ToLibrary();
        var sameAssemblyBase = baseHub.Replace(
            "namespace Feature.Base;",
            "namespace Feature.Base\n{",
            StringComparison.Ordinal
        );

        foreach (var derived in new[] { derivedPush, derivedOperation })
        {
            foreach (
                var run in new[]
                {
                    Host(own + derived, contracts, built),
                    Host(own + sameAssemblyBase + "}\n" + derived, contracts),
                    Host(derived, contracts, built),
                }
            )
            {
                AssertHasDiagnostic(run, "OTSV0008", "derives from the push hub");
                AssertNothingGenerated(run);
            }
        }
    }

    [Test]
    public void PushWithAPathParameterInAHubNestedInPartialTypesCompiles()
    {
        var run = Host(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]

            namespace Local;

            public static partial class Outer
            {
                public partial record Middle
                {
                    [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
                    public sealed partial class OrdersHub
                    {
                        [OpenTransportPush("Changed", "changed/{id}")]
                        public partial ValueTask<ClientPushResult> ChangedAsync(
                            Guid id,
                            Shared.Contracts.Ack payload,
                            CancellationToken cancellationToken
                        );
                    }
                }
            }
            """,
            ContractsLibrary()
        );
        AssertClean(run);
        var push = run.Files["OrdersHub.Push.g.cs"];
        foreach (
            var expected in new[]
            {
                "partial class Outer",
                "partial record Middle",
                "global::System.Guid id, global::Shared.Contracts.Ack payload",
                "(session, payload, cancellationToken)",
            }
        )
        {
            Expect.That(push.Contains(expected, StringComparison.Ordinal), push);
        }
    }

    [Test]
    public void HubsNamedAsReservedVariablesAreRenamed()
    {
        static string Hub(string className, string id) =>
            $$"""
                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "{{id}}")]
                public sealed class {{className}}
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Shared.Contracts.Ack> PingAsync(CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Shared.Contracts.Ack { Message = "{{id}}" });
                }

                """;

        var run = Host(
            "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]\n"
                + "namespace Local;\n"
                + Hub("Services", "first")
                + Hub("Scope", "second"),
            ContractsLibrary()
        );
        AssertClean(run);
        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindings.Contains("global::Local.Services firstHub", StringComparison.Ordinal)
                && bindings.Contains("global::Local.Scope secondHub", StringComparison.Ordinal),
            bindings
        );
    }

    [Test]
    public void SameHubIdInTwoServicesIsOts0037()
    {
        static string Hub(string className, string service, string pattern) =>
            $$"""
                [OpenTransportHub(typeof(Shared.Contracts.{{service}}), "notes", "{{pattern}}")]
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class {{className}} : IRecordHubHandler<NotePatch, Note>
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                    public IAsyncEnumerable<Note> OpenAsync(
                        Guid id,
                        IAsyncEnumerable<NotePatch> patches,
                        CancellationToken cancellationToken
                    ) => throw new NotImplementedException();

                    public ValueTask<RecordOpenResult<Note>> OpenAsync(
                        Guid? id,
                        SessionPrincipal principal,
                        CancellationToken cancellationToken
                    ) => throw new NotImplementedException();

                    public ValueTask<RecordApplyResult<Note>> ApplyAsync(
                        Guid id,
                        NotePatch request,
                        SessionPrincipal principal,
                        CancellationToken cancellationToken
                    ) => throw new NotImplementedException();

                    public bool MayRead(Guid id, SessionPrincipal principal) => true;
                }

                """;

        var contracts = ContractsLibrary();
        var feature = Library(
            """
            namespace Feature.A;

            [DataContract]
            public sealed record Note
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Title { get; init; }
            }

            [DataContract]
            public sealed record NotePatch
            {
                [DataMember]
                public required string Title { get; init; }
            }

            """
                + Hub("DemoNotesHub", "DemoService", "notes")
                + Hub("OtherNotesHub", "OtherService", "other-notes"),
            "ImportFeatureA",
            contracts
        );

        foreach (var catalogEnabled in new[] { true, false })
        {
            var run = ServerHarness.GenerateCatalog(
                "[assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.DemoNotesHub))]\n"
                    + "[assembly: OpenTransportImport(typeof(Shared.Contracts.OtherService), typeof(Feature.A.OtherNotesHub))]",
                properties: catalogEnabled
                    ? null
                    : new Dictionary<string, string>
                    {
                        ["build_property.OpenTransportCatalog"] = "false",
                    },
                extraReferences: [contracts.Reference, feature.Reference]
            );
            AssertHasDiagnostic(run, "OTS0037", "generated-name-collision");
            AssertNothingGenerated(run);
        }
    }

    [Test]
    public void CollisionsBetweenImportedAssembliesAreOts0037AndGenerateNothing()
    {
        static string Hub(string className, string id, string pattern, string operation = "Ping") =>
            $$"""
                [OpenTransportHub(typeof(Shared.Contracts.DemoService), "{{id}}", "{{pattern}}")]
                public sealed class {{className}}
                {
                    [OpenTransportOperation("{{operation}}", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Shared.Contracts.Ack> PingAsync(CancellationToken cancellationToken) =>
                        throw new NotImplementedException();
                }

                """;

        var contracts = Library(
            CONTRACTS
                + """

                [OpenTransportService("demo", "second", "second/session", Roles = ["User"])]
                public sealed class SameIdService { }

                [OpenTransportService("mounted", "mounted", "demo/session", Roles = ["User"])]
                public sealed class SameMountService { }
                """,
            "ImportContracts"
        );
        foreach (
            var (code, first, firstService, second, secondService) in new[]
            {
                (
                    "duplicate-service-id",
                    Endpoint("A", "Ping", "ping"),
                    "DemoService",
                    Endpoint("B", "Pong", "pong", "SameIdService"),
                    "SameIdService"
                ),
                (
                    "duplicate-mount",
                    Endpoint("A", "Ping", "ping"),
                    "DemoService",
                    Endpoint("B", "Pong", "pong", "SameMountService"),
                    "SameMountService"
                ),
                (
                    "duplicate-hub-id",
                    Hub("A", "orders", "orders"),
                    "DemoService",
                    Hub("B", "orders", "others"),
                    "DemoService"
                ),
                (
                    "duplicate-path",
                    Hub("A", "orders", "orders"),
                    "DemoService",
                    Hub("B", "others", "orders"),
                    "DemoService"
                ),
                (
                    "path-case-collision",
                    Endpoint("A", "Ping", "ping"),
                    "DemoService",
                    Endpoint("B", "Pong", "Ping"),
                    "DemoService"
                ),
                (
                    "generated-name-collision",
                    Endpoint("A", "Ping", "ping"),
                    "DemoService",
                    Hub("B", "orders", "orders", "Session"),
                    "DemoService"
                ),
            }
        )
        {
            var featureA = Library("namespace Feature.A;\n" + first, "ImportFeatureA", contracts);
            var featureB = Library("namespace Feature.B;\n" + second, "ImportFeatureB", contracts);
            foreach (var catalogEnabled in new[] { true, false })
            {
                var run = ServerHarness.GenerateCatalog(
                    $"[assembly: OpenTransportImport(typeof(Shared.Contracts.{firstService}), typeof(Feature.A.A))]\n"
                        + $"[assembly: OpenTransportImport(typeof(Shared.Contracts.{secondService}), typeof(Feature.B.B))]",
                    properties: catalogEnabled
                        ? null
                        : new Dictionary<string, string>
                        {
                            ["build_property.OpenTransportCatalog"] = "false",
                        },
                    extraReferences: [contracts.Reference, featureA.Reference, featureB.Reference]
                );
                AssertHasDiagnostic(run, "OTS0037", code);
                AssertNothingGenerated(run);
            }
        }
    }

    [Test]
    public void CancellationIsObserved()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var compilation = ServerHarness.GenerateCatalog("namespace Host.App;").Output;
        var walked = WireGenerator.Generate(
            compilation,
            [compilation.GetSpecialType(SpecialType.System_String)],
            null
        );
        Expect.Throws<OperationCanceledException>(() =>
            EmittedTypeNames.Check(compilation, [], [], walked, source.Token)
        );

        // One call for each check of the referenced-assembly walk; each call reaches no other check.
        var token = source.Token;

        // Not an import: reading an import's location would observe the token by itself.
        var attributed = CSharpCompilation.Create(
            "Attributed",
            [CSharpSyntaxTree.ParseText("[assembly: System.CLSCompliant(true)]")],
            compilation.References
        );
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.ReadImports(attributed, [], token)
        );

        var empty = CSharpCompilation.Create("Empty");
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.CollectTypes(empty.GlobalNamespace, [], token)
        );
        var type = compilation.GetSpecialType(SpecialType.System_String);
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.CollectType(type, [], token)
        );
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.ReadContributions([type], type, new(), token)
        );

        var contracts = ContractsLibrary();
        var feature = Library(
            """
            namespace Feature.A;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
            public sealed class OrdersHub { }
            """,
            "ImportFeatureA",
            contracts
        );
        var host = ServerHarness
            .GenerateCatalog(
                "namespace Host.App;",
                extraReferences: [contracts.Reference, feature.Reference]
            )
            .Output;
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.FindUnimported(host, declaresService: true, token)
        );
        var hub = host.GetTypeByMetadataName("Feature.A.OrdersHub")!;
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.ReportHiddenMethods(host, [hub], [], token)
        );

        // The second import of an assembly that was already read, and that has no type: only the check of the import
        // itself is left to observe the token.
        using var during = new CancellationTokenSource();
        var service = host.GetTypeByMetadataName("Shared.Contracts.DemoService")!;
        var import = new ServerCatalogGenerator.Import(service, empty.Assembly, Location.None);
        Expect.Throws<OperationCanceledException>(() =>
            ServerCatalogGenerator.ReadReferenced(
                new CancelledAtSecond<ServerCatalogGenerator.Import>(import, during),
                new(),
                [],
                during.Token
            )
        );
    }

    // Two equal entries; reaching the second cancels the source.
    private sealed class CancelledAtSecond<T>(T item, CancellationTokenSource source)
        : IReadOnlyList<T>
    {
        public int Count => 2;

        public T this[int index] => item;

        public IEnumerator<T> GetEnumerator()
        {
            yield return item;
            source.Cancel();
            yield return item;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
            GetEnumerator();
    }

    private static async Task<HttpStatusCode> GetStatus(
        HttpClient client,
        string path,
        string? token
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.SendAsync(request).WaitAsync(Wait).ConfigureAwait(false);
        return response.StatusCode;
    }
}
