using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class RolesConstantResolutionTests
{
    private const string SharedContracts = """
        namespace Demo;

        public static class KnownRole
        {
            public const string Admin = "Admin";
            public const string Prefix = "ops";
            public const string Write = Prefix + ".write";
            public const string Empty = "";
            public const string Malformed = "bad role";
        }

        public static class RuntimeRole
        {
            public static readonly string Dynamic = "Dynamic";
        }

        public sealed class Auditor { }

        [DataContract]
        public sealed record PingRequest
        {
            [DataMember]
            public required string Tag { get; init; }
        }

        [DataContract]
        public sealed record Ack
        {
            [DataMember]
            public required string Message { get; init; }
        }
        """;

    [Test]
    public void ConstNameofAndConcatenatedRolesAreRetainedInCatalogSessionAndRest()
    {
        const string source =
            SharedContracts
            + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin, nameof(Auditor)])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Roles = new[] { KnownRole.Write, nameof(Auditor) })]
                public sealed class PingEndpoint
                {
                    public ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Ack { Message = request.Tag });
                }

                [OpenTransportHub(typeof(DemoService), "desk", "desk", Roles = [KnownRole.Write, nameof(Auditor)])]
                public sealed class DeskHub
                {
                    [OpenTransportOperation("Audit", "audit", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, nameof(Auditor)])]
                    public Task<Ack> AuditAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "audit" });

                    [OpenTransportOperation("Inherit", "inherit", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public Task<Ack> InheritAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "inherit" });
                }
                """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        // Catalog JSON: sorted ascending ordinal on service, endpoint, hub, and hub operation
        var json = run.ReadCatalogJson();
        ServerHarness.ValidateCatalogAndOpenApi(json);

        using var doc = JsonDocument.Parse(json);
        var service = doc.RootElement.GetProperty("services")[0];
        AssertRoles(service, ["Admin", "Auditor"], "service demo");

        var pingOp = service
            .GetProperty("operations")
            .EnumerateArray()
            .Single(o => o.GetProperty("name").GetString() == "Ping");
        AssertRoles(pingOp, ["Auditor", "ops.write"], "endpoint Ping");

        var deskHub = service
            .GetProperty("hubs")
            .EnumerateArray()
            .Single(h => h.GetProperty("id").GetString() == "desk");
        AssertRoles(deskHub, ["Auditor", "ops.write"], "hub desk");

        var auditOp = deskHub
            .GetProperty("operations")
            .EnumerateArray()
            .Single(o => o.GetProperty("name").GetString() == "Audit");
        AssertRoles(auditOp, ["Admin", "Auditor"], "hub operation Audit");

        // Session catalog OperationDescriptors and dispatcher
        Expect.That(run.Files.ContainsKey("DemoCatalog.g.cs"), "DemoCatalog.g.cs must be emitted");
        Expect.That(
            run.Files.ContainsKey("DemoDispatcher.g.cs"),
            "DemoDispatcher.g.cs must be emitted"
        );
        var sessionCatalog = run.Files["DemoCatalog.g.cs"];
        Expect.That(
            sessionCatalog.Contains(
                "[Op_Ping] = new(Op_Ping, global::OpenTransport.Session.CallShape.Unary, [], [\"ops.write\", \"Auditor\"], problems: [])",
                StringComparison.Ordinal
            ),
            "Session OperationDescriptor for Ping must carry resolved roles"
        );
        Expect.That(
            sessionCatalog.Contains(
                "[Op_Desk_Audit] = new(Op_Desk_Audit, global::OpenTransport.Session.CallShape.Unary, [], [\"Admin\", \"Auditor\"], HubPath_Desk, problems: [])",
                StringComparison.Ordinal
            ),
            "Session OperationDescriptor for Desk.Audit must carry resolved roles"
        );
        Expect.That(
            sessionCatalog.Contains(
                "[Op_Desk_Inherit] = new(Op_Desk_Inherit, global::OpenTransport.Session.CallShape.Unary, [], [\"ops.write\", \"Auditor\"], HubPath_Desk, problems: [])",
                StringComparison.Ordinal
            ),
            "Session OperationDescriptor for Desk.Inherit must inherit resolved hub roles"
        );

        // REST projection RestOperation descriptors
        Expect.That(run.Files.ContainsKey("DemoRest.g.cs"), "DemoRest.g.cs must be emitted");
        var rest = run.Files["DemoRest.g.cs"];
        Expect.That(
            rest.Contains("MapDemoRest", StringComparison.Ordinal),
            "MapDemoRest must be emitted"
        );
        Expect.That(
            rest.Contains(
                "new global::OpenTransport.Session.OperationDescriptor(\"api/ping\", global::OpenTransport.Session.CallShape.Unary, [], [\"ops.write\", \"Auditor\"], problems: [])",
                StringComparison.Ordinal
            ),
            "REST RestOperation for Ping must carry resolved roles"
        );
        Expect.That(
            rest.Contains(
                "new global::OpenTransport.Session.OperationDescriptor(\"api/desk/audit\", global::OpenTransport.Session.CallShape.Unary, [], [\"Admin\", \"Auditor\"], problems: [])",
                StringComparison.Ordinal
            ),
            "REST RestOperation for Desk.Audit must carry resolved roles"
        );
        Expect.That(
            rest.Contains(
                "new global::OpenTransport.Session.OperationDescriptor(\"api/desk/inherit\", global::OpenTransport.Session.CallShape.Unary, [], [\"ops.write\", \"Auditor\"], problems: [])",
                StringComparison.Ordinal
            ),
            "REST RestOperation for Desk.Inherit must inherit resolved hub roles"
        );
    }

    [Test]
    public void NonConstantRoleElementsFailClosedAcrossAllAttributeSurfaces()
    {
        string[] expressions =
        [
            "[KnownRole.Admin, RuntimeRole.Dynamic]",
            "new[] { RuntimeRole.Dynamic }",
        ];

        foreach (var rolesExpr in expressions)
        {
            var serviceRun = ServerHarness.GenerateCatalog(
                SharedContracts
                    + $$"""

                    [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = {{rolesExpr}})]
                    public sealed class DemoService { }

                    [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public sealed class GetEndpoint
                    {
                        public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                            Task.FromResult(new Ack { Message = "ok" });
                    }
                    """
            );
            AssertHasErrorDiagnostic(serviceRun, "OTSV0002", "[OpenTransportService] Roles");
            AssertHasErrorDiagnostic(serviceRun, "OTSV0002", "compile-time constant");
            AssertNoCatalogOrDispatchGenerated(serviceRun);

            var endpointRun = ServerHarness.GenerateCatalog(
                SharedContracts
                    + $$"""

                    [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                    public sealed class DemoService { }

                    [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = {{rolesExpr}})]
                    public sealed class GetEndpoint
                    {
                        public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                            Task.FromResult(new Ack { Message = "ok" });
                    }
                    """
            );
            AssertHasErrorDiagnostic(endpointRun, "OTSV0002", "[OpenTransportEndpoint] Roles");
            AssertHasErrorDiagnostic(endpointRun, "OTSV0002", "compile-time constant");
            AssertNoCatalogOrDispatchGenerated(endpointRun);

            var hubRun = ServerHarness.GenerateCatalog(
                SharedContracts
                    + $$"""

                    [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                    public sealed class DemoService { }

                    [OpenTransportHub(typeof(DemoService), "desk", "desk", Roles = {{rolesExpr}})]
                    public sealed class DeskHub
                    {
                        [OpenTransportOperation("Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                        public Task<Ack> GetAsync(CancellationToken cancellationToken) =>
                            Task.FromResult(new Ack { Message = "ok" });
                    }
                    """
            );
            AssertHasErrorDiagnostic(hubRun, "OTSV0002", "[OpenTransportHub] Roles");
            AssertHasErrorDiagnostic(hubRun, "OTSV0002", "compile-time constant");
            AssertNoCatalogOrDispatchGenerated(hubRun);

            var operationRun = ServerHarness.GenerateCatalog(
                SharedContracts
                    + $$"""

                    [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                    public sealed class DemoService { }

                    [OpenTransportHub(typeof(DemoService), "desk", "desk")]
                    public sealed class DeskHub
                    {
                        [OpenTransportOperation("Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = {{rolesExpr}})]
                        public Task<Ack> GetAsync(CancellationToken cancellationToken) =>
                            Task.FromResult(new Ack { Message = "ok" });
                    }
                    """
            );
            AssertHasErrorDiagnostic(operationRun, "OTSV0002", "[OpenTransportOperation] Roles");
            AssertHasErrorDiagnostic(operationRun, "OTSV0002", "compile-time constant");
            AssertNoCatalogOrDispatchGenerated(operationRun);
        }
    }

    [Test]
    public void NullRoleElementFailsClosedWithOtsv0002()
    {
        var endpointRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, null!])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        Expect.That(
            endpointRun.Output.GetDiagnostics().All(d => d.Id != "CS0182"),
            "null! in Roles array compiles cleanly without CS0182"
        );
        AssertHasErrorDiagnostic(
            endpointRun,
            "OTSV0002",
            "[OpenTransportEndpoint] Roles must contain only non-null compile-time constant strings"
        );
        AssertNoCatalogOrDispatchGenerated(endpointRun);

        var serviceRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin, null!])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        Expect.That(
            serviceRun.Output.GetDiagnostics().All(d => d.Id != "CS0182"),
            "null! in service Roles array compiles cleanly without CS0182"
        );
        AssertHasErrorDiagnostic(
            serviceRun,
            "OTSV0002",
            "[OpenTransportService] Roles must contain only non-null compile-time constant strings"
        );
        AssertNoCatalogOrDispatchGenerated(serviceRun);
    }

    [Test]
    public void EmptyAndDuplicateConstantRolesFailClosed()
    {
        var emptyRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, KnownRole.Empty])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        AssertHasErrorDiagnostic(emptyRun, "OTS0030", "invalid-name");
        AssertNoCatalogOrDispatchGenerated(emptyRun);

        var duplicateRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, KnownRole.Admin])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        AssertHasErrorDiagnostic(duplicateRun, "OTS0039", "schema");
        AssertNoCatalogOrDispatchGenerated(duplicateRun);
    }

    [Test]
    public void CatalogOffStillEnforcesRoleRulesAndValidServiceEmitsDispatchWithoutCatalog()
    {
        var catalogOff = new Dictionary<string, string>();

        var validRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, nameof(Auditor)])]
                public sealed class PingEndpoint
                {
                    public ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Ack { Message = request.Tag });
                }
                """,
            properties: catalogOff
        );
        Expect.That(
            validRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", validRun.GeneratorDiagnostics)
        );
        Expect.That(
            validRun.CompileProblems.Count == 0,
            string.Join("\n", validRun.CompileProblems)
        );
        Expect.That(
            !validRun.Files.ContainsKey("OpenTransportCatalog.g.cs"),
            "OpenTransportCatalog.g.cs must not be emitted when OpenTransportCatalog is off"
        );
        Expect.That(
            validRun.Files.ContainsKey("DemoCatalog.g.cs"),
            "DemoCatalog.g.cs must be emitted when OpenTransportCatalog is off"
        );
        Expect.That(
            validRun.Files.ContainsKey("DemoDispatcher.g.cs"),
            "DemoDispatcher.g.cs must be emitted when OpenTransportCatalog is off"
        );
        Expect.That(
            validRun.Files.ContainsKey("DemoRest.g.cs"),
            "DemoRest.g.cs must be emitted when OpenTransportCatalog is off"
        );
        Expect.That(
            validRun
                .Files["DemoCatalog.g.cs"]
                .Contains(
                    "[Op_Ping] = new(Op_Ping, global::OpenTransport.Session.CallShape.Unary, [], [\"Admin\", \"Auditor\"], problems: [])",
                    StringComparison.Ordinal
                ),
            "Session OperationDescriptor for Ping must carry resolved roles when OpenTransportCatalog is off"
        );
        Expect.That(
            validRun
                .Files["DemoRest.g.cs"]
                .Contains(
                    "new global::OpenTransport.Session.OperationDescriptor(\"api/ping\", global::OpenTransport.Session.CallShape.Unary, [], [\"Admin\", \"Auditor\"], problems: [])",
                    StringComparison.Ordinal
                ),
            "REST RestOperation for Ping must carry resolved roles when OpenTransportCatalog is off"
        );

        var hubNullRolesRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportHub(typeof(DemoService), "desk", "desk", Roles = null)]
                public sealed class DeskHub
                {
                    [OpenTransportOperation("Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public Task<Ack> GetAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });

                    [OpenTransportOperation("Inherit", "y", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public Task<Ack> InheritAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """,
            properties: catalogOff
        );
        Expect.That(
            hubNullRolesRun.GeneratorDiagnostics.All(d => d.Id != "OTS0039"),
            string.Join("\n", hubNullRolesRun.GeneratorDiagnostics)
        );
        Expect.That(
            hubNullRolesRun
                .Files["DemoCatalog.g.cs"]
                .Contains(
                    "[Op_Desk_Get] = new(Op_Desk_Get, global::OpenTransport.Session.CallShape.Unary, [], null",
                    StringComparison.Ordinal
                ),
            "Session OperationDescriptor for Desk.Get must inherit null hub roles"
        );
        Expect.That(
            hubNullRolesRun
                .Files["DemoCatalog.g.cs"]
                .Contains(
                    "[Op_Desk_Inherit] = new(Op_Desk_Inherit, global::OpenTransport.Session.CallShape.Unary, [], null",
                    StringComparison.Ordinal
                ),
            "Session OperationDescriptor for Desk.Inherit must inherit null hub roles"
        );

        var serviceNullRolesRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = null!)]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """,
            properties: catalogOff
        );
        Expect.That(
            serviceNullRolesRun.GeneratorDiagnostics.All(d => d.Id != "OTS0039"),
            string.Join("\n", serviceNullRolesRun.GeneratorDiagnostics)
        );
        Expect.That(
            serviceNullRolesRun
                .Files["DemoCatalog.g.cs"]
                .Contains(
                    "[Op_Get] = new(Op_Get, global::OpenTransport.Session.CallShape.Unary, [], null",
                    StringComparison.Ordinal
                ),
            "Session OperationDescriptor for Get must inherit null service roles"
        );

        var emptyRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, KnownRole.Empty])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """,
            properties: catalogOff
        );
        AssertHasErrorDiagnostic(emptyRun, "OTS0030", "invalid-name");
        AssertNoCatalogOrDispatchGenerated(emptyRun);

        var malformedRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, KnownRole.Malformed])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """,
            properties: catalogOff
        );
        AssertHasErrorDiagnostic(malformedRun, "OTS0030", "invalid-name");
        AssertNoCatalogOrDispatchGenerated(malformedRun);

        var duplicateRun = ServerHarness.GenerateCatalog(
            SharedContracts
                + """

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = [KnownRole.Admin])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [KnownRole.Admin, KnownRole.Admin])]
                public sealed class GetEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        Task.FromResult(new Ack { Message = "ok" });
                }
                """,
            properties: catalogOff
        );
        AssertHasErrorDiagnostic(duplicateRun, "OTS0039", "schema");
        AssertNoCatalogOrDispatchGenerated(duplicateRun);
    }

    private static void AssertRoles(JsonElement container, string[] expected, string label)
    {
        var actual = container
            .GetProperty("security")
            .GetProperty("roles")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        Expect.That(
            actual.Length == expected.Length,
            $"{label}: expected {expected.Length} roles, got [{string.Join(", ", actual)}]"
        );
        for (var i = 0; i < expected.Length; i++)
        {
            Expect.That(
                actual[i] == expected[i],
                $"{label}: role[{i}] expected '{expected[i]}', got '{actual[i]}'"
            );
        }
    }

    private static void AssertHasErrorDiagnostic(ServerRun run, string id, string messageFragment)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.Severity == DiagnosticSeverity.Error
            && d.GetMessage(CultureInfo.InvariantCulture)
                .Contains(messageFragment, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected error diagnostic {id} containing '{messageFragment}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id} ({d.Severity}): {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }

    private static void AssertNoCatalogOrDispatchGenerated(ServerRun run)
    {
        var unexpected = run
            .Files.Keys.Where(static k =>
                k != "EmbeddedAttribute.g.cs" && k != "WireRootsAttribute.g.cs"
            )
            .ToArray();
        Expect.That(
            unexpected.Length == 0,
            "Expected zero catalog/dispatch generated files on error, got: "
                + string.Join(", ", unexpected)
        );
    }
}
