// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class HubInheritanceTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task SingleLevelMultiLevelAndAbstractBaseHubInheritance_GeneratesCatalogAndDispatchesAtRuntime()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            public abstract class GrandBaseHub
            {
                [OpenTransportOperation("Health", "health", Transports = OpenTransportTransports.Session)]
                public virtual ValueTask<Ack> HealthAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "grand-health" });

                [OpenTransportOperation("Compute", "compute", Transports = OpenTransportTransports.Session)]
                public abstract ValueTask<Ack> ComputeAsync(CancellationToken cancellationToken);

                [OpenTransportPush("Alert", "alert")]
                public virtual ValueTask<ClientPushResult> AlertAsync(
                    Ack payload,
                    CancellationToken cancellationToken
                ) => ValueTask.FromResult(ClientPushResult.Closed);
            }

            public abstract class MidBaseHub : GrandBaseHub
            {
                public override ValueTask<Ack> HealthAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "mid-health" });

                [OpenTransportOperation("Status", "status", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> StatusAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "mid-status" });
            }

            [OpenTransportHub(typeof(DemoService), "alpha", "alpha")]
            public sealed class AlphaHub : MidBaseHub
            {
                public override ValueTask<Ack> ComputeAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "alpha-compute" });

                [OpenTransportOperation("Local", "local", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> LocalAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "alpha-local" });
            }

            [OpenTransportHub(typeof(DemoService), "beta", "beta")]
            public sealed class BetaHub : MidBaseHub
            {
                public override ValueTask<Ack> ComputeAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "beta-compute" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);

        var catalogJson = run.ReadCatalogJson();
        _ = ServerHarness.ValidateCatalogAndOpenApi(catalogJson);
        using (var doc = JsonDocument.Parse(catalogJson))
        {
            var hubs = doc.RootElement.GetProperty("services")[0].GetProperty("hubs");
            var alpha = hubs.EnumerateArray()
                .Single(h => h.GetProperty("id").GetString() == "alpha");
            var beta = hubs.EnumerateArray().Single(h => h.GetProperty("id").GetString() == "beta");
            var alphaOps = alpha
                .GetProperty("operations")
                .EnumerateArray()
                .Select(o => o.GetProperty("name").GetString())
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            var betaOps = beta.GetProperty("operations")
                .EnumerateArray()
                .Select(o => o.GetProperty("name").GetString())
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            Expect.That(
                alphaOps.SequenceEqual(["Alert", "Compute", "Health", "Local", "Status"]),
                "alpha ops: " + string.Join(", ", alphaOps)
            );
            Expect.That(
                betaOps.SequenceEqual(["Alert", "Compute", "Health", "Status"]),
                "beta ops: " + string.Join(", ", betaOps)
            );
        }

        var assembly = run.Load();
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var alphaInstance = Activator.CreateInstance(assembly.GetType("Demo.AlphaHub")!)!;
        var betaInstance = Activator.CreateInstance(assembly.GetType("Demo.BetaHub")!)!;
        var dispatcher = CreateDispatcher(
            assembly,
            "Demo.DemoDispatcher",
            alphaInstance,
            betaInstance
        );

        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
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
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        Expect.That(
            (await CallUnaryAsync(client, "api/alpha/health").ConfigureAwait(false)).Contains(
                "\"mid-health\"",
                StringComparison.Ordinal
            ),
            "alpha/health should dispatch to MidBaseHub override"
        );
        Expect.That(
            (await CallUnaryAsync(client, "api/alpha/compute").ConfigureAwait(false)).Contains(
                "\"alpha-compute\"",
                StringComparison.Ordinal
            ),
            "alpha/compute should dispatch to AlphaHub override"
        );
        Expect.That(
            (await CallUnaryAsync(client, "api/alpha/status").ConfigureAwait(false)).Contains(
                "\"mid-status\"",
                StringComparison.Ordinal
            ),
            "alpha/status should dispatch to MidBaseHub"
        );
        Expect.That(
            (await CallUnaryAsync(client, "api/alpha/local").ConfigureAwait(false)).Contains(
                "\"alpha-local\"",
                StringComparison.Ordinal
            ),
            "alpha/local should dispatch to AlphaHub"
        );
        Expect.That(
            (await CallUnaryAsync(client, "api/beta/compute").ConfigureAwait(false)).Contains(
                "\"beta-compute\"",
                StringComparison.Ordinal
            ),
            "beta/compute should dispatch to BetaHub override"
        );
    }

    [Test]
    public async Task NewHiding_RespectsCSharpHidingSemantics()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            public class BaseHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "base" });
            }

            [OpenTransportHub(typeof(DemoService), "replacing", "replacing")]
            public sealed class ReplacingHub : BaseHub
            {
                [OpenTransportOperation("Ping", "ping-v2", Transports = OpenTransportTransports.Session)]
                public new ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "derived" });
            }

            [OpenTransportHub(typeof(DemoService), "suppressing", "suppressing")]
            public sealed class SuppressingHub : BaseHub
            {
                public new ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "hidden" });

                [OpenTransportOperation("Other", "other", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> OtherAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "other" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);

        var assembly = run.Load();
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        Expect.That(
            catalog.TryGet("api/replacing/ping-v2", out _),
            "replacing hub must expose ping-v2"
        );
        Expect.That(
            !catalog.TryGet("api/replacing/ping", out _),
            "replacing hub must hide base ping"
        );
        Expect.That(
            !catalog.TryGet("api/suppressing/ping", out _),
            "suppressing hub must hide base ping"
        );
        Expect.That(
            catalog.TryGet("api/suppressing/other", out _),
            "suppressing hub must expose other"
        );

        var replacing = Activator.CreateInstance(assembly.GetType("Demo.ReplacingHub")!)!;
        var suppressing = Activator.CreateInstance(assembly.GetType("Demo.SuppressingHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", replacing, suppressing);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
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
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        Expect.That(
            (await CallUnaryAsync(client, "api/replacing/ping-v2").ConfigureAwait(false)).Contains(
                "\"derived\"",
                StringComparison.Ordinal
            ),
            "ping-v2 should invoke ReplacingHub.PingAsync"
        );
    }

    [Test]
    public async Task DerivedUnattributedOverloadAndInternalNew_DoNotHijackInheritedDispatch()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Req
            {
                [DataMember]
                public required string Value { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            public abstract class BaseHub
            {
                [OpenTransportOperation("RunOverload", "overload", Transports = OpenTransportTransports.Session)]
                public virtual ValueTask<Ack> RunOverloadAsync(Req request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "base-overload:" + request.Value });

                [OpenTransportOperation("RunInternal", "internal", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunInternalAsync(Req request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "base-internal:" + request.Value });
            }

            [OpenTransportHub(typeof(DemoService), "safe", "safe")]
            public sealed class SafeHub : BaseHub
            {
                // Unattributed overload on derived type with broader parameter type.
                public ValueTask<Ack> RunOverloadAsync(object request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "HIJACKED-OVERLOAD" });

                // Non-public `new` hiding method on derived type (same assembly).
                internal new ValueTask<Ack> RunInternalAsync(Req request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "HIJACKED-INTERNAL" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);

        var assembly = run.Load();
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.SafeHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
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
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var overloadReply = await CallUnaryAsync(client, "api/safe/overload", """{"value":"ok"}""")
            .ConfigureAwait(false);
        Expect.That(
            overloadReply.Contains("\"base-overload:ok\"", StringComparison.Ordinal),
            $"overload reply: {overloadReply}"
        );

        var internalReply = await CallUnaryAsync(client, "api/safe/internal", """{"value":"ok"}""")
            .ConfigureAwait(false);
        Expect.That(
            internalReply.Contains("\"base-internal:ok\"", StringComparison.Ordinal),
            $"internal reply: {internalReply}"
        );
    }

    [Test]
    public async Task InheritedAuthorizationRoles_ArePreservedDirectlyAndThroughOverride()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            public abstract class AuthBaseHub
            {
                [OpenTransportOperation("AdminDirect", "admin-direct", Transports = OpenTransportTransports.Session, Roles = ["Admin"])]
                public ValueTask<Ack> AdminDirectAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "admin-direct" });

                [OpenTransportOperation("AdminOverride", "admin-override", Transports = OpenTransportTransports.Session, Roles = ["Admin"])]
                public virtual ValueTask<Ack> AdminOverrideAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "base" });

                [OpenTransportOperation("DenyAll", "deny-all", Transports = OpenTransportTransports.Session, Roles = [])]
                public virtual ValueTask<Ack> DenyAllAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "deny" });

                [OpenTransportOperation("Anon", "anon", Transports = OpenTransportTransports.Session, Roles = null)]
                public virtual ValueTask<Ack> AnonAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "anon-base" });
            }

            [OpenTransportHub(typeof(DemoService), "sec", "sec")]
            public sealed class SecHub : AuthBaseHub
            {
                public override ValueTask<Ack> AdminOverrideAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "admin-override" });

                public override ValueTask<Ack> DenyAllAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "deny-override" });

                public override ValueTask<Ack> AnonAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "anon-override" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);

        var assembly = run.Load();
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;

        Expect.That(
            catalog.TryGet("api/sec/admin-direct", out var adminDirect)
                && adminDirect!.Roles is ["Admin"],
            "admin-direct must preserve Roles = [Admin]"
        );
        Expect.That(
            catalog.TryGet("api/sec/admin-override", out var adminOverride)
                && adminOverride!.Roles is ["Admin"],
            "admin-override must preserve Roles = [Admin] through unattributed override"
        );
        Expect.That(
            catalog.TryGet("api/sec/deny-all", out var denyAll) && denyAll!.Roles is { Count: 0 },
            "deny-all must preserve Roles = []"
        );
        Expect.That(
            catalog.TryGet("api/sec/anon", out var anon) && anon!.Roles is null,
            "anon must preserve Roles = null"
        );

        var hub = Activator.CreateInstance(assembly.GetType("Demo.SecHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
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
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        foreach (
            var path in new[]
            {
                "api/sec/admin-direct",
                "api/sec/admin-override",
                "api/sec/deny-all",
            }
        )
        {
            var problem = await CallProblemAsync(client, path).ConfigureAwait(false);
            Expect.That(problem.Status == 403, $"{path}: expected 403, got {problem.Status}");
        }

        var anonReply = await CallUnaryAsync(client, "api/sec/anon").ConfigureAwait(false);
        Expect.That(
            anonReply.Contains("\"anon-override\"", StringComparison.Ordinal),
            $"anon reply: {anonReply}"
        );
    }

    [Test]
    public async Task CrossAssemblyBaseHubInheritance_WorksAndDispatchesAtRuntime()
    {
        var contracts = ServerHarness
            .GenerateCatalog(
                """
                namespace Shared.Contracts;

                [DataContract]
                public sealed record Ack
                {
                    [DataMember]
                    public required string Message { get; init; }
                }

                [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
                public sealed class DemoService { }
                """,
                assemblyName: "InheritContracts"
            )
            .ToLibrary();

        const string baseLibSource = """
            namespace Shared.BaseHubs;

            public abstract class CommonHubBase
            {
                [OpenTransportOperation("Shared", "shared", Transports = OpenTransportTransports.Session)]
                public virtual ValueTask<Shared.Contracts.Ack> SharedAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Shared.Contracts.Ack { Message = "from-base-lib" });

                [OpenTransportPush("Notice", "notice")]
                public virtual ValueTask<ClientPushResult> NoticeAsync(
                    Shared.Contracts.Ack payload,
                    CancellationToken cancellationToken
                ) => ValueTask.FromResult(ClientPushResult.Closed);
            }
            """;

        // Generating on a standalone shared base library emits OTSV0010 warnings (no errors).
        var baseLibRun = ServerHarness.GenerateCatalog(
            baseLibSource,
            extraReferences: [contracts.Reference],
            assemblyName: "InheritBaseLib"
        );
        Expect.That(
            baseLibRun.GeneratorDiagnostics.All(d =>
                d.Severity == DiagnosticSeverity.Warning && d.Id == "OTSV0010"
            )
                && baseLibRun.GeneratorDiagnostics.Length == 2,
            "expected 2 OTSV0010 warnings on standalone base library, got: "
                + string.Join(" | ", baseLibRun.GeneratorDiagnostics)
        );
        var baseLib = ServerHarness.CompileLibraryWithBytes(
            baseLibSource,
            "InheritBaseLib",
            [contracts.Reference]
        );

        var hostRun = ServerHarness.GenerateCatalog(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Shared.Contracts.DemoService))]

            namespace Host.App;

            [OpenTransportHub(typeof(Shared.Contracts.DemoService), "orders", "orders")]
            public sealed class OrdersHub : Shared.BaseHubs.CommonHubBase
            {
                [OpenTransportOperation("Own", "own", Transports = OpenTransportTransports.Session)]
                public ValueTask<Shared.Contracts.Ack> OwnAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Shared.Contracts.Ack { Message = "from-orders" });
            }
            """,
            extraReferences: [contracts.Reference, baseLib.Reference],
            assemblyName: "InheritHost"
        );
        AssertClean(hostRun);

        var assembly = hostRun.Load([contracts, baseLib]);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Shared.Contracts.DemoCatalog")!)!;
        Expect.That(catalog.TryGet("api/orders/shared", out _), "inherited op must be in catalog");
        Expect.That(
            catalog.TryGet("api/orders/notice", out _),
            "inherited push must be in catalog"
        );
        Expect.That(catalog.TryGet("api/orders/own", out _), "own op must be in catalog");

        var ordersHub = Activator.CreateInstance(assembly.GetType("Host.App.OrdersHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Shared.Contracts.DemoDispatcher", ordersHub);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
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
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        Expect.That(
            (await CallUnaryAsync(client, "api/orders/shared").ConfigureAwait(false)).Contains(
                "\"from-base-lib\"",
                StringComparison.Ordinal
            ),
            "cross-assembly inherited operation should dispatch"
        );
    }

    [Test]
    public void BaseHubInheritanceConflictingAttributesDuplicateRoutesAndNonPublicBaseMethods_AreRefused()
    {
        const string header = """
            namespace Diag;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("svc", mount: "svc/s", Roles = ["User"])]
            public sealed class Svc { }
            """;

        // Blocker: inheriting an operation from a base class marked [OpenTransportHub] would drop its Roles.
        var derivedFromHub = ServerHarness.GenerateCatalog(
            header
                + """
                [OpenTransportHub(typeof(Svc), "admin", "admin", Roles = ["Admin"])]
                public class AdminHub
                {
                    [OpenTransportOperation("Purge", "purge", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PurgeAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "purged" });
                }

                [OpenTransportHub(typeof(Svc), "derived", "derived")]
                public sealed class DerivedHub : AdminHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        AssertHasDiagnostic(derivedFromHub, "OTSV0002", "cannot inherit [OpenTransportOperation]");

        var uninheritedNonHub = ServerHarness.GenerateCatalog(
            header
                + """
                public class ForgottenHubAttribute
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "ok" });
                }
                """
        );
        AssertHasDiagnostic(uninheritedNonHub, "OTSV0010", "no derived [OpenTransportHub]");

        var conflictingOverride = ServerHarness.GenerateCatalog(
            header
                + """
                public abstract class BaseHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public virtual ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "base" });
                }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class DerivedHub : BaseHub
                {
                    [OpenTransportOperation("Ping", "ping2", Transports = OpenTransportTransports.Session)]
                    public override ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "derived" });
                }
                """
        );
        AssertHasDiagnostic(conflictingOverride, "OTSV0002", "conflicting");

        var duplicateRoute = ServerHarness.GenerateCatalog(
            header
                + """
                public abstract class BaseHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "base" });
                }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class DerivedHub : BaseHub
                {
                    [OpenTransportOperation("PingTwo", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingTwoAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "derived" });
                }
                """
        );
        AssertHasDiagnostic(duplicateRoute, "OTS0037", "duplicate-path");

        var nonPublicBaseLocal = ServerHarness.GenerateCatalog(
            header
                + """
                public abstract class BaseHub
                {
                    [OpenTransportOperation("Secret", "secret", Transports = OpenTransportTransports.Session)]
                    protected ValueTask<Ack> SecretAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "base" });
                }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class DerivedHub : BaseHub
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "derived" });
                }
                """
        );
        AssertHasDiagnostic(nonPublicBaseLocal, "OTSV0002", "only valid on a public method");

        var externalBadBase = ServerHarness.CompileLibraryWithBytes(
            """
            namespace External;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public abstract class ExternalBaseHub
            {
                [OpenTransportOperation("Secret", "secret", Transports = OpenTransportTransports.Session)]
                protected ValueTask<Ack> SecretAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new Ack { Message = "base" });
            }
            """,
            "ExternalBadBase"
        );
        var nonPublicBaseCrossAssembly = ServerHarness.GenerateCatalog(
            """
            namespace Host;

            [OpenTransportService("svc", mount: "svc/s", Roles = ["User"])]
            public sealed class Svc { }

            [OpenTransportHub(typeof(Svc), "h", "h")]
            public sealed class DerivedHub : External.ExternalBaseHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<External.Ack> PingAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new External.Ack { Message = "derived" });
            }
            """,
            extraReferences: [externalBadBase.Reference]
        );
        AssertHasDiagnostic(
            nonPublicBaseCrossAssembly,
            "OTSV0002",
            "only valid on a public method"
        );

        var partialPushOnBase = ServerHarness.GenerateCatalog(
            header
                + """
                public abstract partial class PartialPushBase
                {
                    [OpenTransportPush("Alert", "alert")]
                    public partial ValueTask<ClientPushResult> AlertAsync(Ack payload, CancellationToken ct);
                }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed partial class DerivedHub : PartialPushBase
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public ValueTask<Ack> PingAsync(CancellationToken ct) =>
                        ValueTask.FromResult(new Ack { Message = "derived" });
                }
                """
        );
        AssertHasDiagnostic(partialPushOnBase, "OTSV0008", "derives from the push hub");
    }

    private static IOperationHandler CreateDispatcher(
        Assembly assembly,
        string typeName,
        params object[] requiredArgs
    )
    {
        var type = assembly.GetType(typeName)!;
        var ctor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < requiredArgs.Length; i++)
        {
            args[i] = requiredArgs[i];
        }

        for (var i = requiredArgs.Length; i < parameters.Length; i++)
        {
            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        return (IOperationHandler)ctor.Invoke(args);
    }

    private static void AssertClean(ServerRun run)
    {
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join(
                " | ",
                run.GeneratorDiagnostics.Select(d =>
                    d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture)
                )
            )
        );
        Expect.That(
            run.CompileProblems.Count == 0,
            string.Join(
                " | ",
                run.CompileProblems.Select(d =>
                    d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture)
                )
            )
        );
    }

    private static void AssertHasDiagnostic(ServerRun run, string id, string text)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture).Contains(text, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected diagnostic {id} containing '{text}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }

    private static async Task<string> CallUnaryAsync(
        SessionClient client,
        string path,
        string? jsonBody = null
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        if (jsonBody is not null)
        {
            var msg = new ArrayBufferWriter<byte>();
            FrameCodec.Write(
                msg,
                new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
            );
            await stream
                .WriteAsync(msg.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        var frameBytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frameBytes.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Message },
            $"expected MESSAGE, got {reason} / {frame?.Type}"
        );
        return Encoding.UTF8.GetString(frame!.Payload.Span);
    }

    private static async Task<Problem> CallProblemAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        var frameBytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frameBytes.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
    }

    [Test]
    public void InheritedFileDownloadAndUpload_OverrideNoOverrideAndClassLevelAttribute()
    {
        const string source = """
            namespace InheritedFiles;

            [DataContract]
            public sealed record Receipt
            {
                [DataMember]
                public required bool Ok { get; init; }
            }

            [OpenTransportService("files", "api", "files/s", Roles = ["User"])]
            public sealed class FilesService { }

            public abstract class BaseFilesHub
            {
                [OpenTransportOperation("FetchBase", "fetch-base", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                [OpenTransportFile("application/pdf", MaxBytes = 1024)]
                public ValueTask<TransferFile> FetchBaseAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));

                [OpenTransportOperation("FetchOverride", "fetch-override", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                [OpenTransportFile("application/pdf", MaxBytes = 1024)]
                public virtual ValueTask<TransferFile> FetchOverrideAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));

                [OpenTransportOperation("UploadBase", "upload-base", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
                [OpenTransportFile("text/plain", MaxFileBytes = 512, MaxTotalBytes = 512)]
                public ValueTask<Receipt> UploadBaseAsync(TransferFile file, CancellationToken ct) =>
                    ValueTask.FromResult(new Receipt { Ok = true });

                [OpenTransportOperation("UploadOverride", "upload-override", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
                [OpenTransportFile("text/plain", MaxFileBytes = 512, MaxTotalBytes = 512)]
                public virtual ValueTask<Receipt> UploadOverrideAsync(TransferFile file, CancellationToken ct) =>
                    ValueTask.FromResult(new Receipt { Ok = true });
            }

            [OpenTransportHub(typeof(FilesService), "docs", "docs")]
            public sealed class DocsHub : BaseFilesHub
            {
                public override ValueTask<TransferFile> FetchOverrideAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));

                public override ValueTask<Receipt> UploadOverrideAsync(TransferFile file, CancellationToken ct) =>
                    ValueTask.FromResult(new Receipt { Ok = true });
            }

            public abstract class BaseClassLevelHub
            {
                [OpenTransportOperation("GetClassLevel", "get", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public ValueTask<TransferFile> GetAsync(CancellationToken ct) =>
                    ValueTask.FromResult(new TransferFile(new System.IO.MemoryStream(), "application/pdf"));
            }

            [OpenTransportHub(typeof(FilesService), "classlevel", "classlevel")]
            [OpenTransportFile("application/pdf", MaxBytes = 2048)]
            public sealed class ClassLevelHub : BaseClassLevelHub { }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var rest = run.Files["FilesRest.g.cs"];
        Expect.That(
            rest.Contains(
                "((global::InheritedFiles.BaseFilesHub)stub).FetchBaseAsync(",
                StringComparison.Ordinal
            ),
            "REST file-download must invoke non-overridden base method through InvokeReceiver"
        );
        Expect.That(
            rest.Contains(
                "((global::InheritedFiles.BaseFilesHub)stub).UploadBaseAsync(",
                StringComparison.Ordinal
            ),
            "REST file-upload must invoke non-overridden base method through InvokeReceiver"
        );
        Expect.That(
            rest.Contains(
                "((global::InheritedFiles.BaseClassLevelHub)stub).GetAsync(",
                StringComparison.Ordinal
            ),
            "REST file-download with class-level [OpenTransportFile] on concrete hub must invoke through InvokeReceiver"
        );
        Expect.That(
            rest.Contains(
                "((global::InheritedFiles.BaseFilesHub)stub).FetchOverrideAsync(",
                StringComparison.Ordinal
            )
                && rest.Contains(
                    "((global::InheritedFiles.BaseFilesHub)stub).UploadOverrideAsync(",
                    StringComparison.Ordinal
                ),
            "overridden file-download and file-upload must inherit base [OpenTransportFile] and emit REST invokers through InvokeReceiver"
        );
    }

    private sealed class TestUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal("u1", "https://issuer.example", ["User"], now),
                    now.AddMinutes(5)
                )
            );
    }
}
