using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed partial class CrossAssemblyCompositionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task UnifiedCatalogRestAndSessionMountComposeAcrossAssemblies()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [DataContract]
            public sealed record OrderDto
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record CreateOrderRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record OrderNotice
            {
                [DataMember]
                public required string Text { get; init; }
            }

            [DataContract]
            public sealed record NoteRecord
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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureSource = """
            using Shared.Contracts;

            namespace Feature.Orders;

            [OpenTransportEndpoint(typeof(DemoService), "GetOrder", "orders/{id}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class GetOrderEndpoint
            {
                public ValueTask<OrderDto> HandleAsync(
                    Guid id,
                    CallContext callContext,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult(
                        new OrderDto
                        {
                            Id = id,
                            Tag = "order:" + (callContext.Principal?.Subject ?? "anon"),
                        }
                    );
            }

            [OpenTransportEndpoint(typeof(DemoService), "CreateOrder", "orders", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class CreateOrderEndpoint
            {
                public ValueTask<OrderDto> HandleAsync(
                    CreateOrderRequest request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult(
                        new OrderDto
                        {
                            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                            Tag = "created:" + request.Tag,
                        }
                    );
            }

            [OpenTransportHub(typeof(DemoService), "orders", "orders")]
            public sealed partial class OrdersHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
                {
                    var pushed = await NotifyChangedAsync(
                        new OrderNotice { Text = "pushed-from-feature" },
                        cancellationToken
                    );
                    return new Ack { Message = "orders-hub-pong:" + pushed };
                }

                [OpenTransportPush("Changed", "changed")]
                public partial ValueTask<ClientPushResult> NotifyChangedAsync(
                    OrderNotice payload,
                    CancellationToken cancellationToken
                );
            }

            [OpenTransportHub(typeof(DemoService), "notes", "notes")]
            [OpenTransportRecordHub(typeof(NoteRecord), typeof(NotePatch))]
            public sealed class NotesHub : IRecordHubHandler<NotePatch, NoteRecord>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                public IAsyncEnumerable<NoteRecord> OpenAsync(
                    Guid id,
                    IAsyncEnumerable<NotePatch> patches,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();

                public ValueTask<RecordOpenResult<NoteRecord>> OpenAsync(
                    Guid? id,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                )
                {
                    var noteId = id ?? Guid.Parse("22222222-2222-2222-2222-222222222222");
                    return ValueTask.FromResult(
                        RecordOpenResult<NoteRecord>.Opened(
                            noteId,
                            new NoteRecord { Id = noteId, Title = "initial" }
                        )
                    );
                }

                public ValueTask<RecordApplyResult<NoteRecord>> ApplyAsync(
                    Guid id,
                    NotePatch request,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult(
                        RecordApplyResult<NoteRecord>.Snapshot(
                            new NoteRecord { Id = id, Title = request.Title }
                        )
                    );

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        const string hostSource = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), typeof(Feature.Orders.OrdersHub))]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "Health", "health", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class HealthEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "host-ok" });
            }

            [OpenTransportHub(typeof(DemoService), "host", "host")]
            public sealed class HostHub
            {
                [OpenTransportOperation("Status", "status", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> StatusAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "host-hub-ok" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "CrossAsmSharedContracts"
        );
        var featureLib = ServerHarness
            .GenerateCatalog(
                featureSource,
                extraReferences: [contractsLib.Reference],
                assemblyName: "CrossAsmFeatureOrders"
            )
            .ToLibrary();

        var run = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [contractsLib.Reference, featureLib.Reference],
            assemblyName: "CrossAsmHost"
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        // Deterministic regardless of metadata reference order.
        var reversedRun = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [featureLib.Reference, contractsLib.Reference],
            assemblyName: "CrossAsmHost"
        );
        Expect.That(
            reversedRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", reversedRun.GeneratorDiagnostics)
        );
        Expect.That(
            run.Files.Count == reversedRun.Files.Count
                && run.Files.All(f =>
                    reversedRun.Files.TryGetValue(f.Key, out var text) && text == f.Value
                ),
            "the generated files must be independent of metadata reference order"
        );
        var catalogJson = run.ReadCatalogJson([contractsLib, featureLib]);
        var reversedCatalogJson = reversedRun.ReadCatalogJson([contractsLib, featureLib]);
        Expect.That(
            catalogJson == reversedCatalogJson,
            "catalog JSON must be independent of metadata reference order"
        );
        ServerHarness.ValidateCatalogAndOpenApi(catalogJson);

        // Referenced non-local hub must not emit a .Push.g.cs partial in the host compilation.
        Expect.That(
            !run.Files.Keys.Any(k => k.EndsWith(".Push.g.cs", StringComparison.Ordinal)),
            "referenced hub must not emit a partial push file in the host compilation"
        );
        Expect.That(run.Files.ContainsKey("DemoCatalog.g.cs"), "DemoCatalog.g.cs");
        Expect.That(run.Files.ContainsKey("DemoDispatcher.g.cs"), "DemoDispatcher.g.cs");
        Expect.That(run.Files.ContainsKey("DemoBindings.g.cs"), "DemoBindings.g.cs");
        Expect.That(run.Files.ContainsKey("DemoRest.g.cs"), "DemoRest.g.cs");
        Expect.That(run.Files.ContainsKey("NotesRecordHub.g.cs"), "NotesRecordHub.g.cs");

        using (var doc = JsonDocument.Parse(catalogJson))
        {
            var service = doc.RootElement.GetProperty("services")[0];
            var opNames = new HashSet<string?>(
                service
                    .GetProperty("operations")
                    .EnumerateArray()
                    .Select(o => o.GetProperty("name").GetString()),
                StringComparer.Ordinal
            );
            Expect.That(opNames.Contains("CreateOrder"), "CreateOrder in catalog");
            Expect.That(opNames.Contains("GetOrder"), "GetOrder in catalog");
            Expect.That(opNames.Contains("Health"), "Health in catalog");

            var hubIds = new HashSet<string?>(
                service
                    .GetProperty("hubs")
                    .EnumerateArray()
                    .Select(h => h.GetProperty("id").GetString()),
                StringComparer.Ordinal
            );
            Expect.That(hubIds.Contains("host"), "host hub in catalog");
            Expect.That(hubIds.Contains("notes"), "notes record hub in catalog");
            Expect.That(hubIds.Contains("orders"), "orders hub in catalog");
        }

        var hostAssembly = run.Load([contractsLib, featureLib]);

        // 1. REST loopback: both local and referenced endpoints served through MapDemoRest.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(hostAssembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = RestHost.Start(
            new RestHostOptions(["https://app.example"], new AllowUserValidator())
        );
        InvokeMapDemoRest(hostAssembly, app, restOptions);
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            using var httpClient = app.GetTestClient();

            using var healthReq = new HttpRequestMessage(HttpMethod.Get, "/api/health");
            healthReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var healthResp = await httpClient
                .SendAsync(healthReq)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                healthResp.StatusCode == HttpStatusCode.OK,
                $"health status {healthResp.StatusCode}"
            );
            var healthBody = await healthResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(
                healthBody.Contains("host-ok", StringComparison.Ordinal),
                $"health body {healthBody}"
            );

            var orderId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            using var getOrderReq = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/orders/{orderId:D}"
            );
            getOrderReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            getOrderReq.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "user-token"
            );
            using var getOrderResp = await httpClient
                .SendAsync(getOrderReq)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                getOrderResp.StatusCode == HttpStatusCode.OK,
                $"getOrder status {getOrderResp.StatusCode}"
            );
            var getOrderBody = await getOrderResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(
                getOrderBody.Contains("order:alice", StringComparison.Ordinal),
                $"getOrder body {getOrderBody}"
            );

            using var createContent = new ByteArrayContent(
                Encoding.UTF8.GetBytes("""{"tag":"alpha"}""")
            );
            createContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = createContent,
            };
            createReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
            using var createResp = await httpClient
                .SendAsync(createReq)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                createResp.StatusCode == HttpStatusCode.OK,
                $"createOrder status {createResp.StatusCode}"
            );
            var createBody = await createResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(
                createBody.Contains("created:alpha", StringComparison.Ordinal),
                $"createOrder body {createBody}"
            );
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }

        // 2. Unified Session loopback: local + referenced endpoints, hubs, and record hub on one session.
        var services = new ServiceCollection();
        InvokeAddDemo(hostAssembly, services);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(hostAssembly);
        var scopeFactory = CreateScopeFactoryDelegate(hostAssembly);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var handlerScope = scopeFactory(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);

        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handlerScope.Handler,
            handlerScope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        handlerScope.Attach?.Invoke(server);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var channel = await client
            .OpenClientChannelAsync(
                "api/orders/client",
                new HashSet<string>(StringComparer.Ordinal) { "api/orders/changed" },
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            await WaitClientReady(hostAssembly, "WhenClientReady_OrdersAsync", server)
                .WaitAsync(Wait)
                .ConfigureAwait(false),
            "client channel of the referenced hub must become ready"
        );

        // Local endpoint over session
        var healthSession = await CallJsonAsync(client, "api/health", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            healthSession.Contains("host-ok", StringComparison.Ordinal),
            $"session health {healthSession}"
        );

        // Referenced endpoint with path parameter over session
        var sessionOrderId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var orderSession = await CallJsonAsync(
                client,
                "api/orders/{id}",
                [new OpenParameter("id", new SlotValue.UuidValue(sessionOrderId))],
                null
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            orderSession.Contains("order:alice", StringComparison.Ordinal),
            $"session order {orderSession}"
        );

        // Referenced hub over session
        var ordersHubReply = await CallJsonAsync(client, "api/orders/ping", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            ordersHubReply.Contains("orders-hub-pong:Queued", StringComparison.Ordinal),
            $"orders hub {ordersHubReply}"
        );
        await AssertPushAsync(channel, "api/orders/changed", "pushed-from-feature")
            .ConfigureAwait(false);

        // Local hub over session
        var hostHubReply = await CallJsonAsync(client, "api/host/status", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            hostHubReply.Contains("host-hub-ok", StringComparison.Ordinal),
            $"host hub {hostHubReply}"
        );

        // Referenced record hub over session: open snapshot + apply patch
        var noteId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var noteStream = await client
            .OpenCallAsync(
                new Open(
                    "api/notes/open/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(noteId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var initialFrame = await ReadFrameAsync(noteStream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(initialFrame.Type == FrameType.Message, $"initial note {initialFrame.Type}");
        var initialJson = Encoding.UTF8.GetString(initialFrame.Payload.Span);
        Expect.That(
            initialJson.Contains("initial", StringComparison.Ordinal),
            $"initial note json {initialJson}"
        );

        await WriteMessageAsync(noteStream, """{"title":"edited"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var updatedFrame = await ReadFrameAsync(noteStream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(updatedFrame.Type == FrameType.Message, $"updated note {updatedFrame.Type}");
        var updatedJson = Encoding.UTF8.GetString(updatedFrame.Payload.Span);
        Expect.That(
            updatedJson.Contains("edited", StringComparison.Ordinal),
            $"updated note json {updatedJson}"
        );

        await WriteEndAsync(noteStream).WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task CrossAssemblyPerCallEndpointAndPerSessionHubScopingMatchLocalSemantics()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            public static class CrossScopeTracker
            {
                private static int _nextId;
                private static int _endpointCreated;
                private static int _endpointLive;
                private static int _endpointDisposed;
                private static int _hubCreated;
                private static int _hubDisposed;
                private static int _depDisposed;
                private static int _entered;
                private static TaskCompletionSource _bothEntered = NewTcs();
                private static TaskCompletionSource _gate = NewTcs();
                private static readonly object _waitLock = new();
                private static int _targetEndpointDisposed;
                private static int _targetHubDisposed;
                private static TaskCompletionSource? _waiter;

                public static int NextId() => Interlocked.Increment(ref _nextId);
                public static int EndpointCreated => Volatile.Read(ref _endpointCreated);
                public static int EndpointLive => Volatile.Read(ref _endpointLive);
                public static int EndpointDisposed => Volatile.Read(ref _endpointDisposed);
                public static int HubCreated => Volatile.Read(ref _hubCreated);
                public static int HubDisposed => Volatile.Read(ref _hubDisposed);
                public static int DepDisposed => Volatile.Read(ref _depDisposed);

                public static void Reset()
                {
                    _nextId = 0;
                    _endpointCreated = 0;
                    _endpointLive = 0;
                    _endpointDisposed = 0;
                    _hubCreated = 0;
                    _hubDisposed = 0;
                    _depDisposed = 0;
                    _entered = 0;
                    _bothEntered = NewTcs();
                    _gate = NewTcs();
                    lock (_waitLock)
                    {
                        _waiter = null;
                    }
                }

                public static void OnEndpointCreated()
                {
                    Interlocked.Increment(ref _endpointCreated);
                    Interlocked.Increment(ref _endpointLive);
                }

                public static void OnEndpointDisposed()
                {
                    Interlocked.Decrement(ref _endpointLive);
                    Interlocked.Increment(ref _endpointDisposed);
                    CheckWaiter();
                }

                public static void OnHubCreated() => Interlocked.Increment(ref _hubCreated);

                public static void OnHubDisposed()
                {
                    Interlocked.Increment(ref _hubDisposed);
                    CheckWaiter();
                }

                public static void OnDepDisposed() => Interlocked.Increment(ref _depDisposed);

                public static async Task EnterAndWaitAsync(CancellationToken ct)
                {
                    if (Interlocked.Increment(ref _entered) == 2)
                    {
                        _bothEntered.TrySetResult();
                    }

                    await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                public static Task WaitForBothEntered() => _bothEntered.Task;
                public static void ReleaseGate() => _gate.TrySetResult();

                public static Task WaitForDisposalAsync(int endpointDisposed, int hubDisposed)
                {
                    lock (_waitLock)
                    {
                        if (
                            Volatile.Read(ref _endpointDisposed) >= endpointDisposed
                            && Volatile.Read(ref _hubDisposed) >= hubDisposed
                        )
                        {
                            return Task.CompletedTask;
                        }

                        _targetEndpointDisposed = endpointDisposed;
                        _targetHubDisposed = hubDisposed;
                        _waiter = NewTcs();
                        return _waiter.Task;
                    }
                }

                private static void CheckWaiter()
                {
                    lock (_waitLock)
                    {
                        if (
                            _waiter is not null
                            && Volatile.Read(ref _endpointDisposed) >= _targetEndpointDisposed
                            && Volatile.Read(ref _hubDisposed) >= _targetHubDisposed
                        )
                        {
                            _waiter.TrySetResult();
                        }
                    }
                }

                private static TaskCompletionSource NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class ScopedDep : IAsyncDisposable
            {
                public int Id { get; } = CrossScopeTracker.NextId();

                public ValueTask DisposeAsync()
                {
                    CrossScopeTracker.OnDepDisposed();
                    return ValueTask.CompletedTask;
                }
            }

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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureSource = """
            using Shared.Contracts;

            namespace Feature.Scoping;

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class RemotePingEndpoint : IAsyncDisposable
            {
                private readonly int _id = CrossScopeTracker.NextId();
                private readonly ScopedDep _dep;

                public RemotePingEndpoint(ScopedDep dep)
                {
                    _dep = dep;
                    CrossScopeTracker.OnEndpointCreated();
                }

                public async ValueTask<Ack> HandleAsync(
                    PingRequest request,
                    CancellationToken cancellationToken
                )
                {
                    await CrossScopeTracker.EnterAndWaitAsync(cancellationToken).ConfigureAwait(false);
                    return new Ack { Message = $"{_id}:{_dep.Id}" };
                }

                public ValueTask DisposeAsync()
                {
                    CrossScopeTracker.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportHub(typeof(DemoService), "room", "room")]
            public sealed class RemoteRoomHub : IAsyncDisposable
            {
                private readonly int _id = CrossScopeTracker.NextId();
                private readonly ScopedDep _dep;

                public RemoteRoomHub(ScopedDep dep)
                {
                    _dep = dep;
                    CrossScopeTracker.OnHubCreated();
                }

                [OpenTransportOperation("Touch", "touch", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> TouchAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = $"{_id}:{_dep.Id}" });

                public ValueTask DisposeAsync()
                {
                    CrossScopeTracker.OnHubDisposed();
                    return ValueTask.CompletedTask;
                }
            }
            """;

        const string hostSource = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), typeof(Feature.Scoping.RemotePingEndpoint))]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "Local", "local", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class LocalEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "local" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "CrossScopeContracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "CrossScopeFeature",
            [contractsLib.Reference]
        );
        var run = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var hostAssembly = run.Load([contractsLib, featureLib]);
        var contractsAssembly = AssemblyLoadContext
            .GetLoadContext(hostAssembly)!
            .Assemblies.Single(a => a.GetName().Name == "CrossScopeContracts");
        var tracker = contractsAssembly.GetType("Shared.Contracts.CrossScopeTracker")!;
        var scopedDepType = contractsAssembly.GetType("Shared.Contracts.ScopedDep")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        InvokeAddDemo(hostAssembly, services);
        services.AddScoped(scopedDepType);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(hostAssembly);
        var scopeFactory = CreateScopeFactoryDelegate(hostAssembly);

        // Session 1
        int hub1A;
        int hubDep1A;
        {
            var pair1 = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var scope1 = scopeFactory(provider);
            await using var scope1Lifetime = scope1.ConfigureAwait(false);
            var server1 = new SessionServer(
                pair1.Server,
                new OpenTransport.Session.SessionOptions(),
                new AllowUserValidator(),
                catalog,
                scope1.Handler,
                scope1.RecordHubs
            );
            await using var server1Lifetime = server1.ConfigureAwait(false);
            server1.Start();

            var client1 = new SessionClient(
                pair1.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string>("user-token")
            );
            await using var client1Lifetime = client1.ConfigureAwait(false);
            await client1
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            Expect.That(
                GetInt(tracker, "EndpointCreated") == 0,
                "referenced endpoint must not construct at session start"
            );
            Expect.That(
                GetInt(tracker, "HubCreated") == 1,
                "referenced hub must construct once at session start"
            );

            // Two overlapping parallel calls to referenced endpoint -> distinct instances + distinct ScopedDep.
            var call1 = CallJsonAsync(client1, "api/ping", [], """{"tag":"a"}""");
            var call2 = CallJsonAsync(client1, "api/ping", [], """{"tag":"b"}""");
            var bothEntered = (Task)tracker.GetMethod("WaitForBothEntered")!.Invoke(null, null)!;
            await bothEntered.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                GetInt(tracker, "EndpointLive") == 2,
                "two parallel calls must hold two referenced endpoints"
            );
            tracker.GetMethod("ReleaseGate")!.Invoke(null, null);

            var reply1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
            var reply2 = await call2.WaitAsync(Wait).ConfigureAwait(false);
            await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [2, 0])!)
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            var (ep1, dep1) = ParsePair(reply1);
            var (ep2, dep2) = ParsePair(reply2);
            Expect.That(ep1 != ep2, $"parallel calls shared referenced endpoint: {ep1}");
            Expect.That(dep1 != dep2, $"parallel calls shared referenced endpoint dep: {dep1}");
            Expect.That(
                GetInt(tracker, "EndpointDisposed") == 2,
                "referenced endpoints must dispose per call"
            );

            // Two calls to referenced hub on the same session -> same hub instance + same ScopedDep.
            var hubReply1 = await CallJsonAsync(client1, "api/room/touch", [], null)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var hubReply2 = await CallJsonAsync(client1, "api/room/touch", [], null)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            (hub1A, hubDep1A) = ParsePair(hubReply1);
            var (hub1B, hubDep1B) = ParsePair(hubReply2);
            Expect.That(
                hub1A == hub1B,
                $"same session must share referenced hub: {hub1A} vs {hub1B}"
            );
            Expect.That(
                hubDep1A == hubDep1B,
                $"same session must share referenced hub dep: {hubDep1A} vs {hubDep1B}"
            );
            Expect.That(GetInt(tracker, "HubDisposed") == 0, "hub stays alive until session ends");
        }

        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [2, 1])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(GetInt(tracker, "HubDisposed") == 1, "referenced hub disposes with session");

        // Session 2 gets a distinct referenced hub instance.
        var pair2 = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var scope2 = scopeFactory(provider);
        await using var scope2Lifetime = scope2.ConfigureAwait(false);
        var server2 = new SessionServer(
            pair2.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            scope2.Handler,
            scope2.RecordHubs
        );
        await using var server2Lifetime = server2.ConfigureAwait(false);
        server2.Start();

        var client2 = new SessionClient(
            pair2.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var client2Lifetime = client2.ConfigureAwait(false);
        await client2
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var hubReplySession2 = await CallJsonAsync(client2, "api/room/touch", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var (hub2, hubDep2) = ParsePair(hubReplySession2);
        Expect.That(hub2 != hub1A, $"distinct sessions must get distinct referenced hubs: {hub2}");
        Expect.That(
            hubDep2 != hubDep1A,
            $"distinct sessions must get distinct referenced hub deps: {hubDep2}"
        );
    }

    [Test]
    public void ImportedInternalTypesAreRefusedWithOtsv0002()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureSource = """
            using Shared.Contracts;

            namespace Feature.Hidden;

            [OpenTransportEndpoint(typeof(DemoService), "PublicPing", "public-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PublicPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "public" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "HiddenPing", "hidden-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            internal sealed class HiddenEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "hidden" });
            }

            [OpenTransportHub(typeof(DemoService), "hidden", "hidden")]
            internal sealed class HiddenHub
            {
                [OpenTransportOperation("Secret", "secret", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> SecretAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "secret" });
            }

            public sealed class OuterContainer
            {
                [OpenTransportEndpoint(typeof(DemoService), "NestedHidden", "nested-hidden", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                internal sealed class NestedHiddenEndpoint
                {
                    public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Ack { Message = "nested" });
                }
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "HiddenTestContracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "HiddenTestFeature",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.Hidden.PublicPingEndpoint))]
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(run, "OTSV0002", "'HiddenEndpoint' is only valid on a public type");
        AssertHasDiagnostic(run, "OTSV0002", "'HiddenHub' is only valid on a public type");
        AssertHasDiagnostic(
            run,
            "OTSV0002",
            "'NestedHiddenEndpoint' is only valid on a public type"
        );
        AssertNothingGenerated(run);
    }

    [Test]
    public void ReferencedInternalTypeWithInternalsVisibleToIsRefusedWithOtsv0002()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureSource = """
            using System.Runtime.CompilerServices;
            using Shared.Contracts;

            [assembly: InternalsVisibleTo("HostWithIvt")]

            namespace Feature.Ivt;

            [OpenTransportEndpoint(typeof(DemoService), "InternalPing", "internal-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            internal sealed class InternalPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "internal" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "IvtTestContracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "IvtTestFeature",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.Ivt.InternalPingEndpoint))]
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference],
            assemblyName: "HostWithIvt"
        );
        AssertHasDiagnostic(run, "OTSV0002", "only valid on a public type");
    }

    [Test]
    public void CrossAssemblyDuplicateRoutesAndOperationNamesFireOts0037()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureASource = """
            using Shared.Contracts;

            namespace Feature.A;

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class FeatureAPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "a" });
            }
            """;

        const string featureBSource = """
            using Shared.Contracts;

            namespace Feature.B;

            [OpenTransportEndpoint(typeof(DemoService), "OtherPing", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class FeatureBPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "b" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "CollisionContracts"
        );
        var featureALib = ServerHarness.CompileLibraryWithBytes(
            featureASource,
            "CollisionFeatureA",
            [contractsLib.Reference]
        );
        var featureBLib = ServerHarness.CompileLibraryWithBytes(
            featureBSource,
            "CollisionFeatureB",
            [contractsLib.Reference]
        );

        // 1. Local endpoint collides with referenced endpoint route.
        const string hostRouteCollision = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), typeof(Feature.A.FeatureAPingEndpoint))]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "LocalPing", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class LocalPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "local" });
            }
            """;
        var routeRun = ServerHarness.GenerateCatalog(
            hostRouteCollision,
            extraReferences: [contractsLib.Reference, featureALib.Reference]
        );
        AssertHasDiagnostic(routeRun, "OTS0037", "duplicate-path");
        AssertNothingGenerated(routeRun);

        // 2. Local endpoint collides with referenced endpoint operation name.
        const string hostNameCollision = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), typeof(Feature.A.FeatureAPingEndpoint))]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "other-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class LocalDuplicateNameEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "local" });
            }
            """;
        var nameRun = ServerHarness.GenerateCatalog(
            hostNameCollision,
            extraReferences: [contractsLib.Reference, featureALib.Reference]
        );
        AssertHasDiagnostic(nameRun, "OTS0037", "duplicate-operation-name");
        AssertNothingGenerated(nameRun);

        // 3. Two referenced feature assemblies collide on the same route (metadata-only diagnostics).
        var twoFeaturesRun = ServerHarness.GenerateCatalog(
            """
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.A.FeatureAPingEndpoint))]
            [assembly: OpenTransportImport(typeof(Shared.Contracts.DemoService), typeof(Feature.B.FeatureBPingEndpoint))]
            """,
            extraReferences: [contractsLib.Reference, featureALib.Reference, featureBLib.Reference]
        );
        AssertHasDiagnostic(twoFeaturesRun, "OTS0037", "duplicate-path");
        AssertHasDiagnostic(twoFeaturesRun, "OTS0037", "in assembly 'CollisionFeature");
        AssertNothingGenerated(twoFeaturesRun);
    }

    // Only the two post-initialization files: no codec, catalog or dispatch file.
    private static void AssertNothingGenerated(ServerRun run) =>
        Expect.That(
            run.Files.Count == 2
                && run.Files.Keys.All(k => k.EndsWith("Attribute.g.cs", StringComparison.Ordinal)),
            "nothing may be generated, got " + string.Join(", ", run.Files.Keys)
        );

    private static Task<bool> WaitClientReady(
        Assembly assembly,
        string method,
        SessionServer server
    )
    {
        var bindings = assembly.GetType("Shared.Contracts.DemoBindings")!;
        return (
            (ValueTask<bool>)
                bindings.GetMethod(method)!.Invoke(null, [server, CancellationToken.None])!
        ).AsTask();
    }

    private static async Task AssertPushAsync(
        SessionClientChannel channel,
        string operation,
        string text
    )
    {
        var frame = await channel
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"expected a push, got {frame?.Type}");
        var reason = ProtocolCodec.ReadPush(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var push
        );
        Expect.That(
            reason == WireReason.None && push is not null && push.Operation == operation,
            $"push {reason} {push?.Operation}"
        );
        var value = Encoding.UTF8.GetString(push!.ValuePayload.Span);
        Expect.That(value.Contains(text, StringComparison.Ordinal), $"push value {value}");
    }

    private static void InvokeAddDemo(Assembly assembly, IServiceCollection services)
    {
        var bindings = assembly.GetType("Shared.Contracts.DemoBindings")!;
        var add = bindings.GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!;
        add.Invoke(null, [services]);
    }

    private static IOperationCatalog CreateCatalog(Assembly assembly) =>
        (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Shared.Contracts.DemoCatalog")!)!;

    private static Func<IServiceProvider, SessionHandlerScope> CreateScopeFactoryDelegate(
        Assembly assembly
    )
    {
        var bindings = assembly.GetType("Shared.Contracts.DemoBindings")!;
        var method = bindings.GetMethod(
            "CreateScope",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IServiceProvider)]
        )!;
        return method.CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>();
    }

    private static void InvokeMapDemoRest(
        Assembly assembly,
        IEndpointRouteBuilder endpoints,
        RestHost options
    )
    {
        var rest = assembly.GetType("Shared.Contracts.DemoRest")!;
        var map = rest.GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!;
        map.Invoke(null, [endpoints, options, true]);
    }

    private static async Task<string> CallJsonAsync(
        SessionClient client,
        string path,
        IReadOnlyList<OpenParameter> parameters,
        string? jsonBody
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, parameters), CancellationToken.None)
            .ConfigureAwait(false);
        if (jsonBody is not null)
        {
            await WriteMessageAsync(stream, jsonBody).ConfigureAwait(false);
        }

        await WriteEndAsync(stream).ConfigureAwait(false);
        var decoded = await ReadFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(decoded.Type == FrameType.Message, $"unexpected frame {decoded.Type}");
        var endDecoded = await ReadFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(endDecoded.Type == FrameType.End, $"unexpected end frame {endDecoded.Type}");
        return Encoding.UTF8.GetString(decoded.Payload.Span);
    }

    private static async Task WriteMessageAsync(IDuplexStream stream, string jsonBody)
    {
        var msg = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(
            msg,
            new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
        );
        await stream.WriteAsync(msg.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task WriteEndAsync(IDuplexStream stream)
    {
        var end = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<SessionFrame> ReadFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var frame = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frame.Span,
            transport,
            SessionLimits.MessagePayload,
            out var decoded,
            out _
        );
        Expect.That(
            reason == FrameReason.None && decoded is not null,
            $"unexpected frame {reason}"
        );
        return decoded!;
    }

    private static (int First, int Second) ParsePair(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement.GetProperty("message").GetString()!;
        var parts = text.Split(':');
        return (
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture)
        );
    }

    private static int GetInt(Type state, string property) =>
        (int)state.GetProperty(property)!.GetValue(null)!;

    private static void AssertHasDiagnostic(ServerRun run, string id, string contains)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture)
                .Contains(contains, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected {id} containing '{contains}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }

    private sealed class AllowUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                token == "user-token"
                    ? CredentialValidation.Accept(
                        new SessionPrincipal("alice", "https://issuer.example", ["User"], now),
                        now.AddMinutes(30)
                    )
                    : CredentialValidation.Refused
            );
    }
}
