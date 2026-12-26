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
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class CrossAssemblyCompositionTests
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
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "orders-hub-pong" });

                [OpenTransportOperation("TriggerPush", "trigger-push", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> TriggerPushAsync(CancellationToken cancellationToken)
                {
                    var pushed = await NotifyChangedAsync(
                            new OrderNotice { Text = "live-push" },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return new Ack { Message = pushed.ToString() };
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

            [assembly: OpenTransportImport(typeof(DemoService), "CrossAsmFeatureOrders")]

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
        var featureRun = ServerHarness.GenerateCatalog(
            featureSource,
            properties: new Dictionary<string, string>
            {
                ["build_property.OpenTransportCatalog"] = "false",
            },
            extraReferences: [contractsLib.Reference],
            assemblyName: "CrossAsmFeatureOrders"
        );
        Expect.That(
            featureRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", featureRun.GeneratorDiagnostics)
        );
        Expect.That(
            featureRun.CompileProblems.Count == 0,
            string.Join("\n", featureRun.CompileProblems)
        );
        Expect.That(
            featureRun.Files.ContainsKey("OrdersHub.Push.g.cs"),
            "feature library must emit standalone OrdersHub.Push.g.cs"
        );
        Expect.That(
            !featureRun.Files.ContainsKey("DemoCatalog.g.cs")
                && !featureRun.Files.ContainsKey("DemoDispatcher.g.cs")
                && !featureRun.Files.ContainsKey("DemoBindings.g.cs")
                && !featureRun.Files.ContainsKey("DemoRest.g.cs"),
            "feature library must not re-emit DemoService catalog or host bindings"
        );
        var featureLib = featureRun.EmitLibrary("CrossAsmFeatureOrders");

        var run = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        // Deterministic regardless of metadata reference order (all emitted .g.cs files AND catalog JSON).
        var reversedRun = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [featureLib.Reference, contractsLib.Reference]
        );
        Expect.That(
            reversedRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", reversedRun.GeneratorDiagnostics)
        );
        Expect.That(
            run.Files.Count == reversedRun.Files.Count
                && run.Files.All(kv =>
                    reversedRun.Files.TryGetValue(kv.Key, out var other)
                    && string.Equals(kv.Value, other, StringComparison.Ordinal)
                ),
            "every emitted .g.cs file must be byte-identical regardless of metadata reference order"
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
        var restOptions = new RestHostOptions(["https://app.example"], new AllowUserValidator());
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

        // Referenced hub over session + live cross-assembly push delivery via IOpenTransportSessionBoundHub.
        var ordersHubReply = await CallJsonAsync(client, "api/orders/ping", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            ordersHubReply.Contains("orders-hub-pong", StringComparison.Ordinal),
            $"orders hub {ordersHubReply}"
        );

        var pushChannel = await client
            .OpenClientChannelAsync(
                "api/orders/client",
                new HashSet<string>(StringComparer.Ordinal) { "api/orders/changed" },
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var channelReady = await server
            .WhenClientChannelReadyAsync("api/orders", CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(channelReady, "orders client channel must become ready");

        var triggerPushReply = await CallJsonAsync(client, "api/orders/trigger-push", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            triggerPushReply.Contains("Queued", StringComparison.Ordinal),
            $"trigger push reply {triggerPushReply}"
        );

        var pushFrame = await pushChannel
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            pushFrame is { Type: FrameType.Push },
            $"expected Push frame, got {pushFrame?.Type}"
        );
        var pushPayloadText = Encoding.UTF8.GetString(pushFrame!.Payload.Span);
        Expect.That(
            pushPayloadText.Contains("api/orders/changed", StringComparison.Ordinal)
                && pushPayloadText.Contains("live-push", StringComparison.Ordinal),
            $"unexpected cross-assembly push payload: {pushPayloadText}"
        );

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

            [assembly: OpenTransportImport(typeof(DemoService), "CrossScopeFeature")]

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
    public void InaccessibleInternalReferencedTypesAreSkippedCleanly()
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
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "HiddenTestFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var catalogJson = run.ReadCatalogJson([contractsLib, featureLib]);
        ServerHarness.ValidateCatalogAndOpenApi(catalogJson);
        Expect.That(
            catalogJson.Contains("PublicPing", StringComparison.Ordinal),
            "PublicPing must be emitted"
        );
        Expect.That(
            !catalogJson.Contains("HiddenPing", StringComparison.Ordinal),
            "inaccessible HiddenEndpoint must not be emitted"
        );
        Expect.That(
            !catalogJson.Contains("Secret", StringComparison.Ordinal),
            "inaccessible HiddenHub must not be emitted"
        );
        Expect.That(
            !catalogJson.Contains("NestedHidden", StringComparison.Ordinal),
            "inaccessible NestedHiddenEndpoint must not be emitted"
        );

        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            !bindings.Contains("HiddenEndpoint", StringComparison.Ordinal)
                && !bindings.Contains("HiddenHub", StringComparison.Ordinal)
                && !bindings.Contains("NestedHiddenEndpoint", StringComparison.Ordinal),
            "inaccessible referenced types must not appear in generated bindings"
        );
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
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "IvtTestFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference],
            assemblyName: "HostWithIvt"
        );
        AssertHasDiagnostic(run, "OTSV0002", "only valid on a public type");
        AssertHasDiagnostic(run, "OTSV0002", "Feature.Ivt.InternalPingEndpoint");
        AssertHasDiagnostic(run, "OTSV0002", "IvtTestFeature");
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

            [assembly: OpenTransportImport(typeof(DemoService), "CollisionFeatureA")]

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
        AssertNoDispatchFilesEmitted(routeRun);

        // 2. Local endpoint collides with referenced endpoint operation name.
        const string hostNameCollision = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "CollisionFeatureA")]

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
        AssertNoDispatchFilesEmitted(nameRun);

        // 3. Two referenced feature assemblies collide on the same route (metadata-only diagnostics).
        var twoFeaturesRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "CollisionFeatureA")]
            [assembly: OpenTransportImport(typeof(DemoService), "CollisionFeatureB")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureALib.Reference, featureBLib.Reference]
        );
        AssertHasDiagnostic(twoFeaturesRun, "OTS0037", "duplicate-path");
        AssertNoDispatchFilesEmitted(twoFeaturesRun);
    }

    [Test]
    public void UnimportedAndTransitiveAssembliesAreNeverExposed()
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

            [OpenTransportService("other", "other", "other/session", Roles = ["User"])]
            public sealed class OtherService { }
            """;

        const string transitiveSource = """
            using Shared.Contracts;

            namespace Feature.Transitive;

            [OpenTransportEndpoint(typeof(DemoService), "TransitiveDump", "transitive-dump", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class TransitiveDumpEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "leaked-transitive" });
            }
            """;

        const string unimportedSource = """
            using Shared.Contracts;

            namespace Feature.Unimported;

            [OpenTransportEndpoint(typeof(DemoService), "Dump", "dump", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class DumpEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "leaked-unimported" });
            }
            """;

        const string importedSource = """
            using Shared.Contracts;

            namespace Feature.Imported;

            [OpenTransportEndpoint(typeof(DemoService), "Allowed", "allowed", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class AllowedEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "allowed" });
            }

            [OpenTransportEndpoint(typeof(OtherService), "OtherOp", "other-op", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class OtherServiceEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "other" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "BoundaryContracts"
        );
        var transitiveLib = ServerHarness.CompileLibraryWithBytes(
            transitiveSource,
            "BoundaryTransitive",
            [contractsLib.Reference]
        );
        var unimportedLib = ServerHarness.CompileLibraryWithBytes(
            unimportedSource,
            "BoundaryUnimported",
            [contractsLib.Reference]
        );
        var importedLib = ServerHarness.CompileLibraryWithBytes(
            importedSource,
            "BoundaryImported",
            [contractsLib.Reference, transitiveLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "BoundaryImported")]

            namespace Host.App;
            """,
            extraReferences:
            [
                contractsLib.Reference,
                transitiveLib.Reference,
                unimportedLib.Reference,
                importedLib.Reference,
            ]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var catalogJson = run.ReadCatalogJson(
            [contractsLib, transitiveLib, unimportedLib, importedLib]
        );
        ServerHarness.ValidateCatalogAndOpenApi(catalogJson);
        Expect.That(
            catalogJson.Contains("Allowed", StringComparison.Ordinal),
            "imported endpoint must be present"
        );
        Expect.That(
            !catalogJson.Contains("Dump", StringComparison.Ordinal)
                && !catalogJson.Contains("TransitiveDump", StringComparison.Ordinal)
                && !catalogJson.Contains("OtherOp", StringComparison.Ordinal),
            "unimported, transitive, and unrelated service endpoints must not appear in catalog"
        );

        foreach (
            var fileName in new[]
            {
                "DemoCatalog.g.cs",
                "DemoDispatcher.g.cs",
                "DemoBindings.g.cs",
                "DemoRest.g.cs",
            }
        )
        {
            var text = run.Files[fileName];
            Expect.That(
                !text.Contains("DumpEndpoint", StringComparison.Ordinal)
                    && !text.Contains("TransitiveDumpEndpoint", StringComparison.Ordinal)
                    && !text.Contains("OtherServiceEndpoint", StringComparison.Ordinal),
                $"unimported/transitive/unrelated types must not appear in {fileName}"
            );
        }

        Expect.That(
            !run.Files.ContainsKey("OtherCatalog.g.cs")
                && !run.Files.ContainsKey("OtherBindings.g.cs")
                && !run.Files.ContainsKey("OtherDispatcher.g.cs")
                && !run.Files.ContainsKey("OtherRest.g.cs"),
            "unrelated service from imported assembly must not be emitted"
        );
    }

    [Test]
    public void InvalidServiceImportsFailWithOtsv0004AndEmitNoDispatchFiles()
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

        const string emptyFeatureSource = """
            namespace Feature.Empty;

            public sealed class NotAnEndpoint { }
            """;

        const string validFeatureSource = """
            using Shared.Contracts;

            namespace Feature.Valid;

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(contractsSource, "ImportContracts");
        var emptyLib = ServerHarness.CompileLibraryWithBytes(
            emptyFeatureSource,
            "ImportEmptyFeature",
            [contractsLib.Reference]
        );
        var validLib = ServerHarness.CompileLibraryWithBytes(
            validFeatureSource,
            "ImportValidFeature",
            [contractsLib.Reference]
        );

        // 1. Dead import contributing zero authoring types targeting DemoService.
        var deadRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "ImportEmptyFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, emptyLib.Reference]
        );
        AssertHasDiagnostic(deadRun, "OTSV0004", "contributed no accessible");
        AssertNoDispatchFilesEmitted(deadRun);

        // 2. Missing assembly name.
        var missingRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "NoSuchAssembly")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, validLib.Reference]
        );
        AssertHasDiagnostic(missingRun, "OTSV0004", "was not found");
        AssertNoDispatchFilesEmitted(missingRun);

        // 3. Blank/whitespace assembly name.
        var blankRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "   ")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, validLib.Reference]
        );
        AssertHasDiagnostic(blankRun, "OTSV0004", "non-empty");
        AssertNoDispatchFilesEmitted(blankRun);

        // 4. Current assembly name (self-import).
        var selfRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "HostSelfImport")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, validLib.Reference],
            assemblyName: "HostSelfImport"
        );
        AssertHasDiagnostic(selfRun, "OTSV0004", "current assembly");
        AssertNoDispatchFilesEmitted(selfRun);

        // 5. Duplicate (Service, AssemblyName) import.
        var dupRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "ImportValidFeature")]
            [assembly: OpenTransportImport(typeof(DemoService), "ImportValidFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, validLib.Reference]
        );
        AssertHasDiagnostic(dupRun, "OTSV0004", "duplicate import");
        AssertNoDispatchFilesEmitted(dupRun);

        // 6. Non-service type.
        var nonServiceRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(Ack), "ImportValidFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, validLib.Reference]
        );
        AssertHasDiagnostic(nonServiceRun, "OTSV0004", "[OpenTransportService]");
        AssertNoDispatchFilesEmitted(nonServiceRun);
    }

    [Test]
    public void UnboundReferencedPushHubFailsWithOtsv0006AndEmitsNoDispatchFiles()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Notice
            {
                [DataMember]
                public required string Text { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string unboundFeatureSource = """
            using Shared.Contracts;

            namespace Feature.Unbound;

            [OpenTransportHub(typeof(DemoService), "events", "events")]
            public sealed class UnboundEventsHub
            {
                [OpenTransportPush("Changed", "changed")]
                public ValueTask<ClientPushResult> NotifyChangedAsync(
                    Notice payload,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "UnboundPushContracts"
        );
        var unboundLib = ServerHarness.CompileLibraryWithBytes(
            unboundFeatureSource,
            "UnboundPushFeature",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "UnboundPushFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, unboundLib.Reference]
        );
        AssertHasDiagnostic(run, "OTSV0006", "IOpenTransportSessionBoundHub");
        AssertHasDiagnostic(run, "OTSV0006", "Feature.Unbound.UnboundEventsHub");
        AssertHasDiagnostic(run, "OTSV0006", "UnboundPushFeature");
        AssertNoDispatchFilesEmitted(run);
    }

    [Test]
    public void AmbiguousSymbolNameAcrossAssembliesFailsWithOtsv0005()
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

            namespace App;

            [OpenTransportEndpoint(typeof(DemoService), "RefPing", "ref-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ref" });
            }
            """;

        const string hostSource = """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "FeatureAmbiguous")]

            namespace App;

            [OpenTransportEndpoint(typeof(DemoService), "HostPing", "host-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = ["Admin"])]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "host" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "AmbiguousContracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "FeatureAmbiguous",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            hostSource,
            extraReferences: [contractsLib.Reference, featureLib.Reference],
            assemblyName: "HostAmbiguous"
        );
        AssertHasDiagnostic(run, "OTSV0005", "App.PingEndpoint");
        AssertHasDiagnostic(run, "OTSV0005", "FeatureAmbiguous");
        AssertHasDiagnostic(run, "OTSV0005", "HostAmbiguous");
        AssertNoDispatchFilesEmitted(run);
    }

    [Test]
    public async Task SameSimpleNameHubsAcrossNamespacesCompileAndExecuteCleanly()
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

            namespace FeatureA;

            [OpenTransportHub(typeof(DemoService), "room-a", "room-a")]
            public sealed class RoomHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "from-a" });
            }
            """;

        const string featureBSource = """
            using Shared.Contracts;

            namespace FeatureB;

            [OpenTransportHub(typeof(DemoService), "room-b", "room-b")]
            public sealed class RoomHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "from-b" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "SameHubContracts"
        );
        var featureALib = ServerHarness.CompileLibraryWithBytes(
            featureASource,
            "SameHubFeatureA",
            [contractsLib.Reference]
        );
        var featureBLib = ServerHarness.CompileLibraryWithBytes(
            featureBSource,
            "SameHubFeatureB",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "SameHubFeatureA")]
            [assembly: OpenTransportImport(typeof(DemoService), "SameHubFeatureB")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureALib.Reference, featureBLib.Reference]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var hostAssembly = run.Load([contractsLib, featureALib, featureBLib]);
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

        var replyA = await CallJsonAsync(client, "api/room-a/ping", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var replyB = await CallJsonAsync(client, "api/room-b/ping", [], null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(replyA.Contains("from-a", StringComparison.Ordinal), $"replyA {replyA}");
        Expect.That(replyB.Contains("from-b", StringComparison.Ordinal), $"replyB {replyB}");
    }

    [Test]
    public async Task ReferencedRolesMatrixAndLive401403EnforcementOverRestAndSession()
    {
        const string contractsSource = """
            namespace Shared.Contracts;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class RoleNames
            {
                public const string Admin = "Admin";
            }

            public sealed class Operator { }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        const string featureSource = """
            using Shared.Contracts;

            namespace Feature.Auth;

            [OpenTransportEndpoint(typeof(DemoService), "PublicInfo", "public", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class PublicInfoEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "anon-ok" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "DenyAll", "deny", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [])]
            public sealed class DenyAllEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "never" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "AdminOnly", "admin", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [RoleNames.Admin, nameof(Operator)])]
            public sealed class AdminOnlyEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "admin-ok" });
            }

            [OpenTransportHub(typeof(DemoService), "secure", "secure", Roles = ["Editor"])]
            public sealed class SecureHub
            {
                [OpenTransportOperation("Inherited", "inherited", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public ValueTask<Ack> InheritedAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "editor-ok" });

                [OpenTransportOperation("OverrideAdmin", "override", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = ["Admin"])]
                public ValueTask<Ack> OverrideAdminAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "override-ok" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(contractsSource, "RolesContracts");
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "RolesFeature",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "RolesFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var hostAssembly = run.Load([contractsLib, featureLib]);

        // 1. Live REST 401/403/200 checks.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(hostAssembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = new RestHostOptions(["https://app.example"], new MultiRoleValidator());
        InvokeMapDemoRest(hostAssembly, app, restOptions);
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            using var httpClient = app.GetTestClient();

            // Anonymous endpoint succeeds without token.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/public", null).ConfigureAwait(false)
                    == HttpStatusCode.OK,
                "REST anonymous endpoint must return 200"
            );

            // Role-protected endpoint without token -> 401.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/admin", null).ConfigureAwait(false)
                    == HttpStatusCode.Unauthorized,
                "REST admin endpoint without token must return 401"
            );

            // Role-protected endpoint with User token -> 403.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/admin", "user-token")
                    .ConfigureAwait(false) == HttpStatusCode.Forbidden,
                "REST admin endpoint with User role must return 403"
            );

            // Deny-all endpoint with Admin token -> 403.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/deny", "admin-token")
                    .ConfigureAwait(false) == HttpStatusCode.Forbidden,
                "REST deny-all endpoint with Admin role must return 403"
            );

            // Const/nameof role endpoint with Admin token -> 200.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/admin", "admin-token")
                    .ConfigureAwait(false) == HttpStatusCode.OK,
                "REST admin endpoint with Admin role must return 200"
            );

            // Hub inherited role (Editor): User -> 403, Editor -> 200.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/secure/inherited", "user-token")
                    .ConfigureAwait(false) == HttpStatusCode.Forbidden,
                "REST hub inherited role with User must return 403"
            );
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/secure/inherited", "editor-token")
                    .ConfigureAwait(false) == HttpStatusCode.OK,
                "REST hub inherited role with Editor must return 200"
            );

            // Hub method override (Admin): Editor -> 403, Admin -> 200.
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/secure/override", "editor-token")
                    .ConfigureAwait(false) == HttpStatusCode.Forbidden,
                "REST hub override role with Editor must return 403"
            );
            Expect.That(
                await GetRestStatusAsync(httpClient, "/api/secure/override", "admin-token")
                    .ConfigureAwait(false) == HttpStatusCode.OK,
                "REST hub override role with Admin must return 200"
            );
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }

        // 2. Live Session 401/403/200 checks.
        var services = new ServiceCollection();
        InvokeAddDemo(hostAssembly, services);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = CreateCatalog(hostAssembly);
        var scopeFactory = CreateScopeFactoryDelegate(hostAssembly);

        // 2a. Anonymous session: public -> 200, admin -> 401, secure/inherited -> 401.
        {
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var scope = scopeFactory(provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);
            var server = new SessionServer(
                pair.Server,
                new OpenTransport.Session.SessionOptions { AllowAnonymous = true },
                new MultiRoleValidator(),
                catalog,
                scope.Handler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();

            var anonClient = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                tokens: null
            );
            await using var clientLifetime = anonClient.ConfigureAwait(false);
            await anonClient
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            var pubReply = await CallJsonAsync(anonClient, "api/public", [], null)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(pubReply.Contains("anon-ok", StringComparison.Ordinal), pubReply);
            Expect.That(
                await CallProblemStatusAsync(anonClient, "api/admin")
                    .WaitAsync(Wait)
                    .ConfigureAwait(false) == 401,
                "session anonymous call to admin endpoint must return 401"
            );
            Expect.That(
                await CallProblemStatusAsync(anonClient, "api/secure/inherited")
                    .WaitAsync(Wait)
                    .ConfigureAwait(false) == 401,
                "session anonymous call to protected hub must return 401"
            );
        }

        // 2b. Authenticated User session: admin -> 403, deny -> 403, secure/inherited -> 403.
        {
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var scope = scopeFactory(provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);
            var server = new SessionServer(
                pair.Server,
                new OpenTransport.Session.SessionOptions(),
                new MultiRoleValidator(),
                catalog,
                scope.Handler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();

            var userClient = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string>("user-token")
            );
            await using var clientLifetime = userClient.ConfigureAwait(false);
            await userClient
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            Expect.That(
                await CallProblemStatusAsync(userClient, "api/admin")
                    .WaitAsync(Wait)
                    .ConfigureAwait(false) == 403,
                "session User call to admin endpoint must return 403"
            );
            Expect.That(
                await CallProblemStatusAsync(userClient, "api/deny")
                    .WaitAsync(Wait)
                    .ConfigureAwait(false) == 403,
                "session User call to deny-all endpoint must return 403"
            );
            Expect.That(
                await CallProblemStatusAsync(userClient, "api/secure/inherited")
                    .WaitAsync(Wait)
                    .ConfigureAwait(false) == 403,
                "session User call to Editor hub must return 403"
            );
        }

        // 3. Invalid metadata roles fail the build.
        var dupRoleLib = ServerHarness.CompileLibraryWithBytes(
            """
            using Shared.Contracts;

            namespace Feature.BadRoles;

            [OpenTransportEndpoint(typeof(DemoService), "DupRole", "dup-role", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = ["Admin", "Admin"])]
            public sealed class DupRoleEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "bad" });
            }
            """,
            "BadRolesDup",
            [contractsLib.Reference]
        );
        var dupRoleRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "BadRolesDup")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, dupRoleLib.Reference]
        );
        AssertHasDiagnostic(dupRoleRun, "OTS0039", "schema");
        AssertNoDispatchFilesEmitted(dupRoleRun);

        var nullRoleElemLib = ServerHarness.CompileLibraryWithBytes(
            """
            using Shared.Contracts;

            namespace Feature.BadRoles;

            [OpenTransportEndpoint(typeof(DemoService), "NullElem", "null-elem", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = [null!])]
            public sealed class NullElemEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "bad" });
            }
            """,
            "BadRolesNullElem",
            [contractsLib.Reference]
        );
        var nullRoleElemRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "BadRolesNullElem")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, nullRoleElemLib.Reference]
        );
        AssertHasDiagnostic(nullRoleElemRun, "OTSV0002", "non-null compile-time constant strings");
        AssertHasDiagnostic(nullRoleElemRun, "OTSV0002", "BadRolesNullElem");
        AssertNoDispatchFilesEmitted(nullRoleElemRun);
    }

    [Test]
    public void CatalogOffEnforcesCrossAssemblyRolesAndSecurity()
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

        const string validFeatureSource = """
            using Shared.Contracts;

            namespace Feature.CatalogOff;

            [OpenTransportEndpoint(typeof(DemoService), "AdminPing", "admin-ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = ["Admin"])]
            public sealed class AdminPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """;

        const string invalidHubRolesSource = """
            using Shared.Contracts;

            namespace Feature.CatalogOffBad;

            [OpenTransportHub(typeof(DemoService), "bad", "bad", Roles = null)]
            public sealed class BadHub
            {
                [OpenTransportOperation("Op", "op", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> OpAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "bad" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "CatalogOffContracts"
        );
        var validLib = ServerHarness.CompileLibraryWithBytes(
            validFeatureSource,
            "CatalogOffValid",
            [contractsLib.Reference]
        );
        var invalidLib = ServerHarness.CompileLibraryWithBytes(
            invalidHubRolesSource,
            "CatalogOffInvalid",
            [contractsLib.Reference]
        );

        var catalogOff = new Dictionary<string, string>
        {
            ["build_property.OpenTransportCatalog"] = "false",
        };

        var validRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "CatalogOffValid")]

            namespace Host.App;
            """,
            properties: catalogOff,
            extraReferences: [contractsLib.Reference, validLib.Reference]
        );
        Expect.That(
            validRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", validRun.GeneratorDiagnostics)
        );
        Expect.That(validRun.CompileProblems.Count == 0, string.Join("\n", validRun.CompileProblems));
        Expect.That(
            !validRun.Files.ContainsKey("OpenTransportCatalog.g.cs"),
            "catalog JSON file must not be emitted when OpenTransportCatalog=false"
        );
        Expect.That(
            validRun.Files["DemoCatalog.g.cs"].Contains("[\"Admin\"]", StringComparison.Ordinal),
            "DemoCatalog.g.cs must enforce referenced Admin role even when catalog is off"
        );

        var invalidRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "CatalogOffInvalid")]

            namespace Host.App;
            """,
            properties: catalogOff,
            extraReferences: [contractsLib.Reference, invalidLib.Reference]
        );
        AssertHasDiagnostic(invalidRun, "OTS0039", "schema");
        AssertNoDispatchFilesEmitted(invalidRun);
    }

    [Test]
    public void NonPublicOperationAndPushOnPublicImportedHubFailWithOtsv0002()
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

            namespace Feature.NonPublic;

            [OpenTransportHub(typeof(DemoService), "ops", "ops")]
            public sealed class PublicHub
            {
                [OpenTransportOperation("SecretOp", "secret", Transports = OpenTransportTransports.Session)]
                internal ValueTask<Ack> SecretOpAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "hidden" });

                [OpenTransportPush("SecretPush", "secret-push")]
                internal ValueTask<ClientPushResult> SecretPushAsync(
                    Ack payload,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "NonPublicMethodContracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "NonPublicMethodFeature",
            [contractsLib.Reference]
        );

        var run = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "NonPublicMethodFeature")]

            namespace Host.App;
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(run, "OTSV0002", "only valid on a public method");
        AssertHasDiagnostic(run, "OTSV0002", "Feature.NonPublic.PublicHub.SecretOpAsync");
        AssertHasDiagnostic(run, "OTSV0002", "Feature.NonPublic.PublicHub.SecretPushAsync");
        AssertHasDiagnostic(run, "OTSV0002", "NonPublicMethodFeature");
        AssertNoDispatchFilesEmitted(run);
    }

    [Test]
    public void AllOts0037CollisionKindsAcrossAssembliesEmitNoDispatchFiles()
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

            [OpenTransportService("demo", "api2", "demo2/session", Roles = ["User"])]
            public sealed class DuplicateIdService { }

            [OpenTransportService("other", "other", "demo/session", Roles = ["User"])]
            public sealed class DuplicateMountService { }
            """;

        const string featureSource = """
            using Shared.Contracts;

            namespace Feature.Collide;

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "items", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }

            [OpenTransportHub(typeof(DemoService), "room", "room")]
            public sealed class RoomHub
            {
                [OpenTransportOperation("Join", "join", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> JoinAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "joined" });
            }
            """;

        var contractsLib = ServerHarness.CompileLibraryWithBytes(
            contractsSource,
            "AllOts37Contracts"
        );
        var featureLib = ServerHarness.CompileLibraryWithBytes(
            featureSource,
            "AllOts37Feature",
            [contractsLib.Reference]
        );

        // 1. Hub ID collision.
        var hubIdRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]

            namespace Host.App;

            [OpenTransportHub(typeof(DemoService), "room", "other-room")]
            public sealed class LocalRoomHub
            {
                [OpenTransportOperation("Leave", "leave", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> LeaveAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "left" });
            }
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(hubIdRun, "OTS0037", "duplicate-hub-id");
        AssertNoDispatchFilesEmitted(hubIdRun);

        // 2. Hub pattern collision.
        var hubPatternRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]

            namespace Host.App;

            [OpenTransportHub(typeof(DemoService), "room2", "room")]
            public sealed class LocalRoom2Hub
            {
                [OpenTransportOperation("Leave", "leave", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> LeaveAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "left" });
            }
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(hubPatternRun, "OTS0037", "duplicate-path");
        AssertNoDispatchFilesEmitted(hubPatternRun);

        // 3. Service ID collision.
        var dupSvcFeature = ServerHarness.CompileLibraryWithBytes(
            """
            using Shared.Contracts;

            namespace Feature.DupSvc;

            [OpenTransportEndpoint(typeof(DuplicateIdService), "Ping2", "ping2", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class Ping2Endpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """,
            "AllOts37DupSvc",
            [contractsLib.Reference]
        );
        var svcIdRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]
            [assembly: OpenTransportImport(typeof(DuplicateIdService), "AllOts37DupSvc")]

            namespace Host.App;
            """,
            extraReferences:
            [
                contractsLib.Reference,
                featureLib.Reference,
                dupSvcFeature.Reference,
            ]
        );
        AssertHasDiagnostic(svcIdRun, "OTS0037", "duplicate-service-id");
        AssertNoDispatchFilesEmitted(svcIdRun);

        // 4. Mount collision.
        var dupMountFeature = ServerHarness.CompileLibraryWithBytes(
            """
            using Shared.Contracts;

            namespace Feature.DupMount;

            [OpenTransportEndpoint(typeof(DuplicateMountService), "Ping3", "ping3", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class Ping3Endpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """,
            "AllOts37DupMount",
            [contractsLib.Reference]
        );
        var mountRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]
            [assembly: OpenTransportImport(typeof(DuplicateMountService), "AllOts37DupMount")]

            namespace Host.App;
            """,
            extraReferences:
            [
                contractsLib.Reference,
                featureLib.Reference,
                dupMountFeature.Reference,
            ]
        );
        AssertHasDiagnostic(mountRun, "OTS0037", "duplicate-mount");
        AssertNoDispatchFilesEmitted(mountRun);

        // 5. Case-folded path collision.
        var caseFoldRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "ItemsUpper", "Items", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class ItemsUpperEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "upper" });
            }
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(caseFoldRun, "OTS0037", "path-case-collision");
        AssertNoDispatchFilesEmitted(caseFoldRun);

        // 6. Reserved /client collision against imported hub.
        var reservedClientRun = ServerHarness.GenerateCatalog(
            """
            using Shared.Contracts;

            [assembly: OpenTransportImport(typeof(DemoService), "AllOts37Feature")]

            namespace Host.App;

            [OpenTransportEndpoint(typeof(DemoService), "RoomClient", "room/client", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class RoomClientEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "client" });
            }
            """,
            extraReferences: [contractsLib.Reference, featureLib.Reference]
        );
        AssertHasDiagnostic(reservedClientRun, "OTS0037", "reserved-pattern");
        AssertNoDispatchFilesEmitted(reservedClientRun);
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
        RestHostOptions options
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

    private static void AssertNoDispatchFilesEmitted(ServerRun run)
    {
        var dispatchFiles = run
            .Files.Keys.Where(k =>
                k.EndsWith("Catalog.g.cs", StringComparison.Ordinal)
                || k.EndsWith("Dispatcher.g.cs", StringComparison.Ordinal)
                || k.EndsWith("Bindings.g.cs", StringComparison.Ordinal)
                || k.EndsWith("Rest.g.cs", StringComparison.Ordinal)
                || k.EndsWith("RecordHub.g.cs", StringComparison.Ordinal)
            )
            .ToList();
        Expect.That(
            dispatchFiles.Count == 0,
            "Expected zero dispatch files on error, got: " + string.Join(", ", dispatchFiles)
        );
    }

    private static async Task<HttpStatusCode> GetRestStatusAsync(
        HttpClient httpClient,
        string path,
        string? bearerToken
    )
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (bearerToken is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using var resp = await httpClient.SendAsync(req).WaitAsync(Wait).ConfigureAwait(false);
        return resp.StatusCode;
    }

    private static async Task<int> CallProblemStatusAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        await WriteEndAsync(stream).ConfigureAwait(false);
        var decoded = await ReadFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(
            decoded.Type == FrameType.Problem,
            $"expected Problem frame for '{path}', got {decoded.Type}"
        );
        using var doc = JsonDocument.Parse(decoded.Payload);
        return doc.RootElement.GetProperty("status").GetInt32();
    }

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

    private sealed class MultiRoleValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                token switch
                {
                    "user-token" => CredentialValidation.Accept(
                        new SessionPrincipal("alice", "https://issuer.example", ["User"], now),
                        now.AddMinutes(30)
                    ),
                    "editor-token" => CredentialValidation.Accept(
                        new SessionPrincipal("bob", "https://issuer.example", ["Editor"], now),
                        now.AddMinutes(30)
                    ),
                    "admin-token" => CredentialValidation.Accept(
                        new SessionPrincipal("carol", "https://issuer.example", ["Admin"], now),
                        now.AddMinutes(30)
                    ),
                    _ => CredentialValidation.Refused,
                }
            );
    }
}
