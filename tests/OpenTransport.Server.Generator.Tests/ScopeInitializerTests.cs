using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using OpenTransport.Session.WebSocket;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ScopeInitializerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly string[] AllowedOrigins = ["https://app.example"];

    [Test]
    public async Task GeneratedSingleEndpoints_RunCallScopeInitializerAcrossAllFourShapesAndRest()
    {
        const string source = """
            namespace Demo;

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

            public sealed class AmbientIdentity
            {
                public string? Subject { get; set; }
            }

            public static class ScopeInitTracker
            {
                private static readonly object Gate = new();
                private static int _disposals;
                private static int _waitTarget;
                private static TaskCompletionSource<bool>? _waiter;

                public static int InitThrows { get; set; }
                public static int Disposals
                {
                    get
                    {
                        lock (Gate)
                        {
                            return _disposals;
                        }
                    }
                }
                public static int EndpointConstructed { get; set; }
                public static int CtorThrows { get; set; }

                public static void RecordDisposal()
                {
                    TaskCompletionSource<bool>? toComplete = null;
                    lock (Gate)
                    {
                        _disposals++;
                        if (_waiter is not null && _disposals >= _waitTarget)
                        {
                            toComplete = _waiter;
                            _waiter = null;
                        }
                    }

                    toComplete?.TrySetResult(true);
                }

                public static Task WaitForDisposalsAsync(int target)
                {
                    lock (Gate)
                    {
                        if (_disposals >= target)
                        {
                            return Task.CompletedTask;
                        }

                        _waitTarget = target;
                        _waiter = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        return _waiter.Task;
                    }
                }

                public static void Reset()
                {
                    CtorThrows = 0;
                    InitThrows = 0;
                    EndpointConstructed = 0;
                    lock (Gate)
                    {
                        _disposals = 0;
                        _waitTarget = 0;
                        _waiter = null;
                    }
                }
            }

            public sealed class ScopedGuard : IDisposable
            {
                public void Dispose() => ScopeInitTracker.RecordDisposal();
            }

            public sealed class IdentityCallInitializer(AmbientIdentity identity, ScopedGuard guard) : IOpenTransportCallScopeInitializer
            {
                public ValueTask InitializeAsync(IServiceProvider services, CallContext context, CancellationToken cancellationToken)
                {
                    _ = guard;
                    if (ScopeInitTracker.InitThrows > 0)
                    {
                        throw new InvalidOperationException("init-failed");
                    }

                    identity.Subject = context.Principal?.Subject ?? "anon";
                    return ValueTask.CompletedTask;
                }
            }

            public sealed class FragileCallInitializer : IOpenTransportCallScopeInitializer
            {
                public FragileCallInitializer()
                {
                    if (ScopeInitTracker.CtorThrows > 0)
                    {
                        throw new InvalidOperationException("ctor-failed");
                    }
                }

                public ValueTask InitializeAsync(
                    IServiceProvider services,
                    CallContext context,
                    CancellationToken cancellationToken
                ) => ValueTask.CompletedTask;
            }

            public sealed class PingValidator(AmbientIdentity identity) : IRequestValidator<PingRequest>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(PingRequest request, CancellationToken cancellationToken)
                {
                    if (identity.Subject is null)
                    {
                        return new ValueTask<IReadOnlyList<ProblemError>?>(
                            [new ProblemError("missing ambient identity", "/tag")]
                        );
                    }

                    return new ValueTask<IReadOnlyList<ProblemError>?>((IReadOnlyList<ProblemError>?)null);
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Unary", "unary", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class UnaryEndpoint
            {
                private readonly string _subject;
                public UnaryEndpoint(AmbientIdentity identity)
                {
                    ScopeInitTracker.EndpointConstructed++;
                    _subject = identity.Subject ?? "missing";
                }

                public ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = _subject + ":" + request.Tag });
            }

            [OpenTransportEndpoint(typeof(DemoService), "ServerStream", "sstream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class ServerStreamEndpoint
            {
                private readonly string _subject;
                public ServerStreamEndpoint(AmbientIdentity identity)
                {
                    ScopeInitTracker.EndpointConstructed++;
                    _subject = identity.Subject ?? "missing";
                }

                public async IAsyncEnumerable<Ack> HandleAsync(
                    PingRequest request,
                    CallContext callContext,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    yield return new Ack { Message = _subject + ":" + request.Tag };
                    await Task.CompletedTask.ConfigureAwait(false);
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "ClientStream", "cstream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class ClientStreamEndpoint
            {
                private readonly string _subject;
                public ClientStreamEndpoint(AmbientIdentity identity)
                {
                    ScopeInitTracker.EndpointConstructed++;
                    _subject = identity.Subject ?? "missing";
                }

                public async Task<Ack> HandleAsync(IAsyncEnumerable<PingRequest> requests, CallContext callContext, CancellationToken cancellationToken)
                {
                    var last = "empty";
                    await foreach (var req in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        last = req.Tag;
                    }

                    return new Ack { Message = _subject + ":" + last };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Duplex", "duplex", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
            public sealed class DuplexEndpoint
            {
                private readonly string _subject;
                public DuplexEndpoint(AmbientIdentity identity)
                {
                    ScopeInitTracker.EndpointConstructed++;
                    _subject = identity.Subject ?? "missing";
                }

                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<PingRequest> requests,
                    CallContext callContext,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var req in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return new Ack { Message = _subject + ":" + req.Tag };
                    }
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var tracker = assembly.GetType("Demo.ScopeInitTracker")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        services.AddScoped(assembly.GetType("Demo.AmbientIdentity")!);
        services.AddScoped(assembly.GetType("Demo.ScopedGuard")!);
        services.AddScoped(
            typeof(IOpenTransportCallScopeInitializer),
            assembly.GetType("Demo.IdentityCallInitializer")!
        );
        services.AddScoped(
            typeof(IOpenTransportCallScopeInitializer),
            assembly.GetType("Demo.FragileCallInitializer")!
        );
        services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.PingRequest")!),
            assembly.GetType("Demo.PingValidator")!
        );

        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!
            .CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var handlerScope = createScope(provider);
        await using var handlerScopeLifetime = handlerScope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new TestUserValidator(),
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
            static (_, _) => new ValueTask<string>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        foreach (var path in new[] { "api/unary", "api/sstream", "api/cstream", "api/duplex" })
        {
            var body = await CallJsonAsync(client, path, """{"tag":"hi"}""").ConfigureAwait(false);
            Expect.That(
                body.Contains("\"u1:hi\"", StringComparison.Ordinal),
                $"{path} returned {body}"
            );
        }

        // Wait for all four call scopes to finish disposing before sampling the baseline.
        await ((Task)tracker.GetMethod("WaitForDisposalsAsync")!.Invoke(null, [4])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // Throwing initializer returns 500 internal-error, skips endpoint ctor, and disposes scope.
        var beforeDisposals = (int)tracker.GetProperty("Disposals")!.GetValue(null)!;
        var beforeConstructed = (int)tracker.GetProperty("EndpointConstructed")!.GetValue(null)!;
        tracker.GetProperty("InitThrows")!.SetValue(null, 1);
        var problem = await CallProblemAsync(client, "api/unary", """{"tag":"hi"}""")
            .ConfigureAwait(false);
        Expect.That(
            problem.Status == 500 && problem.Title == "internal-error",
            $"expected 500 internal-error, got {problem.Status} {problem.Title}"
        );
        Expect.That(
            (int)tracker.GetProperty("EndpointConstructed")!.GetValue(null)! == beforeConstructed,
            "endpoint must not construct when initializer throws"
        );
        await (
            (Task)tracker.GetMethod("WaitForDisposalsAsync")!.Invoke(null, [beforeDisposals + 1])!
        )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            (int)tracker.GetProperty("Disposals")!.GetValue(null)! == beforeDisposals + 1,
            "scope must dispose when initializer throws"
        );

        // A throwing initializer constructor takes the same path as a throwing InitializeAsync.
        tracker.GetProperty("InitThrows")!.SetValue(null, 0);
        tracker.GetProperty("CtorThrows")!.SetValue(null, 1);
        beforeConstructed = (int)tracker.GetProperty("EndpointConstructed")!.GetValue(null)!;
        var ctorProblem = await CallProblemAsync(client, "api/unary", """{"tag":"hi"}""")
            .ConfigureAwait(false);
        Expect.That(
            ctorProblem.Status == 500 && ctorProblem.Title == "internal-error",
            $"expected 500 internal-error, got {ctorProblem.Status} {ctorProblem.Title}"
        );
        Expect.That(
            (int)tracker.GetProperty("EndpointConstructed")!.GetValue(null)! == beforeConstructed,
            "endpoint must not construct when an initializer constructor throws"
        );
        await (
            (Task)tracker.GetMethod("WaitForDisposalsAsync")!.Invoke(null, [beforeDisposals + 2])!
        )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            (int)tracker.GetProperty("Disposals")!.GetValue(null)! == beforeDisposals + 2,
            "scope must dispose when an initializer constructor throws"
        );

        // REST projection runs the same IOpenTransportCallScopeInitializer before resolving the endpoint.
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder.Services]);
        builder.Services.AddScoped(assembly.GetType("Demo.AmbientIdentity")!);
        builder.Services.AddScoped(assembly.GetType("Demo.ScopedGuard")!);
        builder.Services.AddScoped(
            typeof(IOpenTransportCallScopeInitializer),
            assembly.GetType("Demo.IdentityCallInitializer")!
        );
        builder.Services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.PingRequest")!),
            assembly.GetType("Demo.PingValidator")!
        );
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = RestHost.Start(
            new RestHostOptions(["https://app.example"], new TestUserValidator())
        );
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, restOptions, true]);
        await app.StartAsync().ConfigureAwait(false);
        using var restClient = app.GetTestClient();
        using var restRequest = new HttpRequestMessage(HttpMethod.Post, "/api/unary");
        restRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
        restRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
        restRequest.Content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"tag":"rest"}"""));
        restRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var restResponse = await restClient.SendAsync(restRequest).ConfigureAwait(false);
        var restBody = await restResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
        Expect.That(
            (int)restResponse.StatusCode == 200
                && restBody.Contains("\"u1:rest\"", StringComparison.Ordinal),
            $"rest unary status={restResponse.StatusCode} body={restBody}"
        );
    }

    [Test]
    public async Task ThrowingCallScopeInitializer_IsNotOfferedToTheMapper_OnAllFourShapes()
    {
        const string source = """
            namespace Demo;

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

            [OpenTransportEndpoint(typeof(DemoService), "Unary", "unary", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 409, 422])]
            public sealed class UnaryEndpoint
            {
                public ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = request.Tag });
            }

            [OpenTransportEndpoint(typeof(DemoService), "ServerStream", "sstream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 409, 422])]
            public sealed class ServerStreamEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    PingRequest request,
                    CallContext callContext,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    yield return new Ack { Message = request.Tag };
                    await Task.CompletedTask.ConfigureAwait(false);
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "ClientStream", "cstream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 409, 422])]
            public sealed class ClientStreamEndpoint
            {
                public Task<Ack> HandleAsync(IAsyncEnumerable<PingRequest> requests, CallContext callContext, CancellationToken cancellationToken) =>
                    Task.FromResult(new Ack { Message = "unused" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "Duplex", "duplex", Transports = OpenTransportTransports.Session, Problems = [400, 409, 422])]
            public sealed class DuplexEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<PingRequest> requests,
                    CallContext callContext,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var req in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return new Ack { Message = req.Tag };
                    }
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var assembly = run.Load();

        Exception fault = new InvalidOperationException("init-failed");
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        services.AddScoped<IOpenTransportCallScopeInitializer>(_ => new FaultingInitializer(() =>
            fault
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var handlerScope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!
            .CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>()(provider);
        await using var handlerScopeLifetime = handlerScope.ConfigureAwait(false);

        var mapper = new ConflictMapper();
        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (context, exception, outcome) =>
                    reports.Enqueue((context, exception, outcome)),
            },
            new TestUserValidator(),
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
            static (_, _) => new ValueTask<string>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        Exception[] faults =
        [
            fault,
            new ProblemException(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            ),
        ];
        (string Path, string? Body)[] calls =
        [
            ("api/unary", """{"tag":"hi"}"""),
            ("api/sstream", """{"tag":"hi"}"""),
            ("api/cstream", null),
            ("api/duplex", null),
        ];
        foreach (var thrown in faults)
        {
            fault = thrown;
            foreach (var (path, body) in calls)
            {
                reports.Clear();
                var problem = await CallProblemAsync(client, path, body).ConfigureAwait(false);
                Expect.That(
                    problem.Status == 500 && problem.Title == "internal-error",
                    $"{path}: {problem.Status} {problem.Title}"
                );
                Expect.That(
                    reports.Count == 1
                        && reports.TryPeek(out var report)
                        && report.Outcome.CallScopeInitializerFault
                        && report.Context.OperationKey == path
                        && ReferenceEquals(report.Exception, thrown),
                    $"{path}: {reports.Count} reports"
                );
            }
        }

        Expect.That(mapper.Calls == 0, $"mapper calls: {mapper.Calls}");
    }

    [Test]
    public async Task GeneratedHubCreateScopeAsync_InitializesBeforeHubAndRefreshesAndFailsClosed()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record EchoRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record EchoReply
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public sealed class SessionAmbient
            {
                public string? Subject { get; set; }
                public int Refreshes { get; set; }
            }

            public static class HubScopeTracker
            {
                public static int InitThrows { get; set; }
                public static int HubConstructed { get; set; }
                public static int ScopeDisposed { get; set; }
                public static void Reset()
                {
                    InitThrows = 0;
                    HubConstructed = 0;
                    ScopeDisposed = 0;
                }
            }

            public sealed class SessionScopeGuard : IDisposable
            {
                public void Dispose() => HubScopeTracker.ScopeDisposed++;
            }

            public sealed class SessionInitializer(SessionAmbient ambient, SessionScopeGuard guard) : IOpenTransportSessionScopeInitializer
            {
                public ValueTask InitializeAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
                {
                    _ = guard;
                    if (HubScopeTracker.InitThrows > 0)
                    {
                        throw new InvalidOperationException("hub-init-failed");
                    }

                    ambient.Subject = context.Principal?.Subject ?? "anon";
                    return ValueTask.CompletedTask;
                }

                public ValueTask OnCredentialRefreshedAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
                {
                    ambient.Subject = context.Principal?.Subject ?? "anon";
                    ambient.Refreshes++;
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "echo", "echo")]
            public sealed class EchoHub
            {
                private readonly SessionAmbient _ambient;
                public EchoHub(SessionAmbient ambient)
                {
                    HubScopeTracker.HubConstructed++;
                    _ambient = ambient;
                }

                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
                public ValueTask<EchoReply> PingAsync(EchoRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new EchoReply { Message = (_ambient.Subject ?? "missing") + ":" + _ambient.Refreshes + ":" + request.Tag });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var tracker = assembly.GetType("Demo.HubScopeTracker")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        services.AddScoped(assembly.GetType("Demo.SessionAmbient")!);
        services.AddScoped(assembly.GetType("Demo.SessionScopeGuard")!);
        services.AddScoped(
            typeof(IOpenTransportSessionScopeInitializer),
            assembly.GetType("Demo.SessionInitializer")!
        );

        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScopeAsync",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider), typeof(SessionScopeContext), typeof(CancellationToken)]
            )!
            .CreateDelegate<
                Func<
                    IServiceProvider,
                    SessionScopeContext,
                    CancellationToken,
                    ValueTask<SessionHandlerScope>
                >
            >();

        // The synchronous CreateScope cannot run a session initializer, so it refuses one instead
        // of skipping it.
        var createScopeSync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!
            .CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>();
        var refused = false;
        try
        {
            _ = createScopeSync(provider);
        }
        catch (InvalidOperationException ex)
        {
            refused = ex.Message.Contains("CreateScopeAsync", StringComparison.Ordinal);
        }

        Expect.That(refused, "CreateScope must refuse a registered session initializer");

        var plainServices = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [plainServices]);
        plainServices.AddScoped(assembly.GetType("Demo.SessionAmbient")!);
        var plainProvider = plainServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using (plainProvider.ConfigureAwait(false))
        {
            var plainScope = createScopeSync(plainProvider);
            await using (plainScope.ConfigureAwait(false))
            {
                Expect.That(plainScope.Handler is not null, "CreateScope without initializers");
            }
        }

        tracker.GetMethod("Reset")!.Invoke(null, null);

        // Valid session sees initialized ambient state and updates on refresh.
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var tokenIndex = 0;
        {
            var server = new SessionServer(
                pair.Server,
                new OpenTransport.Session.SessionOptions(),
                new TestUserValidator(),
                catalog,
                (ctx, ct) => createScopeAsync(provider, ctx, ct)
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) =>
                    new ValueTask<string>(
                        Interlocked.Increment(ref tokenIndex) == 1 ? "u1" : "u1-r"
                    )
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            server.Start();
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var first = await CallJsonAsync(client, "api/echo/ping", """{"tag":"a"}""")
                .ConfigureAwait(false);
            Expect.That(
                first.Contains("\"u1:0:a\"", StringComparison.Ordinal),
                $"initial hub call: {first}"
            );

            _ = await client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            var second = await CallJsonAsync(client, "api/echo/ping", """{"tag":"b"}""")
                .ConfigureAwait(false);
            Expect.That(
                second.Contains("\"u1:1:b\"", StringComparison.Ordinal),
                $"refreshed hub call: {second}"
            );
        }

        Expect.That(
            (int)tracker.GetProperty("ScopeDisposed")!.GetValue(null)! == 1,
            "session scope disposed"
        );

        // Failing initializer skips hub ctor, disposes session scope, and closes InternalError.
        var constructedBefore = (int)tracker.GetProperty("HubConstructed")!.GetValue(null)!;
        var disposedBefore = (int)tracker.GetProperty("ScopeDisposed")!.GetValue(null)!;
        tracker.GetProperty("InitThrows")!.SetValue(null, 1);
        var failPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.Json
        );
        var failServer = new SessionServer(
            failPair.Server,
            new OpenTransport.Session.SessionOptions(),
            new TestUserValidator(),
            catalog,
            (ctx, ct) => createScopeAsync(provider, ctx, ct)
        );
        await using var failServerLifetime = failServer.ConfigureAwait(false);
        var failClient = new SessionClient(
            failPair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("u1")
        );
        await using var failClientLifetime = failClient.ConfigureAwait(false);
        failServer.Start();
        try
        {
            await failClient
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Expected.
        }

        await failPair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            failServer.CloseCode == SessionCloseCode.InternalError,
            $"fail close code {failServer.CloseCode}"
        );
        Expect.That(
            (int)tracker.GetProperty("HubConstructed")!.GetValue(null)! == constructedBefore,
            "hub must not construct when initializer throws"
        );
        Expect.That(
            (int)tracker.GetProperty("ScopeDisposed")!.GetValue(null)! == disposedBefore + 1,
            "session scope must dispose when initializer throws"
        );
    }

    // One service with a single endpoint and a hub; the tests that overlap two principals hold both
    // inside the application until both have arrived.
    private const string OVERLAP_SOURCE = """
        namespace Demo;

        [DataContract]
        public sealed record EchoRequest
        {
            [DataMember]
            public required string Tag { get; init; }
        }

        [DataContract]
        public sealed record EchoReply
        {
            [DataMember]
            public required string Message { get; init; }
        }

        public sealed class SessionAmbient
        {
            public string? Subject { get; set; }
            public int Refreshes { get; set; }
        }

        public sealed class CallAmbient
        {
            public string? Subject { get; set; }
        }

        public static class Meeting
        {
            private static int _arrived;
            private static TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public static int Parties { get; set; } = 1;
            public static readonly SemaphoreSlim Disposals = new(0);

            public static void Reset(int parties)
            {
                Parties = parties;
                _arrived = 0;
                _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public static Task ArriveAsync(CancellationToken cancellationToken)
            {
                var both = _both;
                if (Interlocked.Increment(ref _arrived) >= Parties)
                {
                    both.TrySetResult();
                }

                return both.Task.WaitAsync(cancellationToken);
            }
        }

        public sealed class ScopedGuard : IDisposable
        {
            public void Dispose() => Meeting.Disposals.Release();
        }

        public sealed class SessionInitializer(SessionAmbient ambient, ScopedGuard guard) : IOpenTransportSessionScopeInitializer
        {
            public ValueTask InitializeAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
            {
                _ = guard;
                ambient.Subject = context.Principal?.Subject;
                return ValueTask.CompletedTask;
            }

            public ValueTask OnCredentialRefreshedAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
            {
                ambient.Subject = context.Principal?.Subject;
                ambient.Refreshes++;
                return ValueTask.CompletedTask;
            }
        }

        public sealed class CallInitializer(CallAmbient ambient, ScopedGuard guard) : IOpenTransportCallScopeInitializer
        {
            public ValueTask InitializeAsync(IServiceProvider services, CallContext context, CancellationToken cancellationToken)
            {
                _ = guard;
                ambient.Subject = context.Principal?.Subject;
                return ValueTask.CompletedTask;
            }
        }

        [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
        public sealed class DemoService { }

        [OpenTransportEndpoint(typeof(DemoService), "Unary", "unary", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
        public sealed class UnaryEndpoint(CallAmbient ambient)
        {
            public async ValueTask<EchoReply> HandleAsync(EchoRequest request, CallContext callContext, CancellationToken cancellationToken)
            {
                await Meeting.ArriveAsync(cancellationToken).ConfigureAwait(false);
                return new EchoReply { Message = ambient.Subject + ":" + request.Tag };
            }
        }

        [OpenTransportHub(typeof(DemoService), "echo", "echo")]
        public sealed class EchoHub(SessionAmbient ambient)
        {
            [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
            public async ValueTask<EchoReply> PingAsync(EchoRequest request, CallContext callContext, CancellationToken cancellationToken)
            {
                await Meeting.ArriveAsync(cancellationToken).ConfigureAwait(false);
                return new EchoReply { Message = ambient.Subject + ":" + ambient.Refreshes + ":" + request.Tag };
            }
        }
        """;

    [Test]
    public async Task OverlappingPrincipals_SeeOnlyTheirOwnScopedState_OnSessionRestAndHubs()
    {
        var assembly = Load(OVERLAP_SOURCE);
        var meeting = assembly.GetType("Demo.Meeting")!;
        var reset = meeting.GetMethod("Reset")!;
        var disposals = (SemaphoreSlim)meeting.GetField("Disposals")!.GetValue(null)!;

        var services = new ServiceCollection();
        AddOverlapServices(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = CreateScopeAsyncOf(assembly);

        {
            var firstPair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.Json
            );
            var secondPair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.Json
            );
            var firstServer = new SessionServer(
                firstPair.Server,
                new OpenTransport.Session.SessionOptions(),
                new TokenSubjectValidator(),
                catalog,
                (ctx, ct) => createScopeAsync(provider, ctx, ct)
            );
            await using var firstServerLifetime = firstServer.ConfigureAwait(false);
            var secondServer = new SessionServer(
                secondPair.Server,
                new OpenTransport.Session.SessionOptions(),
                new TokenSubjectValidator(),
                catalog,
                (ctx, ct) => createScopeAsync(provider, ctx, ct)
            );
            await using var secondServerLifetime = secondServer.ConfigureAwait(false);
            var first = NewClient(firstPair, catalog, "u1");
            await using var firstLifetime = first.ConfigureAwait(false);
            var second = NewClient(secondPair, catalog, "u2");
            await using var secondLifetime = second.ConfigureAwait(false);
            firstServer.Start();
            secondServer.Start();
            await first
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            await second
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            foreach (var (path, state) in new[] { ("api/unary", ""), ("api/echo/ping", "0:") })
            {
                reset.Invoke(null, [2]);
                var replies = await Task.WhenAll(
                        CallJsonAsync(first, path, """{"tag":"a"}"""),
                        CallJsonAsync(second, path, """{"tag":"b"}""")
                    )
                    .ConfigureAwait(false);
                Expect.That(
                    replies[0].Contains($"\"u1:{state}a\"", StringComparison.Ordinal)
                        && replies[1].Contains($"\"u2:{state}b\"", StringComparison.Ordinal),
                    $"{path}: {replies[0]} {replies[1]}"
                );
            }
        }

        // Two call scopes and two session scopes.
        await ExpectDisposalsAsync(disposals, 4).ConfigureAwait(false);

        reset.Invoke(null, [2]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddOverlapServices(assembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(
                null,
                [
                    app,
                    RestHost.Start(
                        new RestHostOptions(["https://app.example"], new TokenSubjectValidator())
                    ),
                    true,
                ]
            );
        await app.StartAsync().ConfigureAwait(false);
        using var restClient = app.GetTestClient();
        var answers = await Task.WhenAll(
                PostUnaryAsync(restClient, "u1", """{"tag":"a"}"""),
                PostUnaryAsync(restClient, "u2", """{"tag":"b"}""")
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            answers[0].Contains("\"u1:a\"", StringComparison.Ordinal)
                && answers[1].Contains("\"u2:b\"", StringComparison.Ordinal),
            $"rest: {answers[0]} {answers[1]}"
        );
        await ExpectDisposalsAsync(disposals, 2).ConfigureAwait(false);
    }

    [Test]
    public async Task GeneratedWebSocketMap_InitializesTheSessionScopeAndRefreshesIt()
    {
        var assembly = Load(OVERLAP_SOURCE);
        assembly.GetType("Demo.Meeting")!.GetMethod("Reset")!.Invoke(null, [1]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        AddOverlapServices(assembly, builder.Services);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        app.UseWebSockets();
        var host = (WebSocketSessionHost)
            assembly
                .GetType("Demo.DemoBindings")!
                .GetMethod("MapDemoWebSocket", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(
                    null,
                    [
                        app,
                        AllowedOrigins,
                        new OpenTransport.Session.SessionOptions(),
                        new TestUserValidator(),
                        8,
                    ]
                )!;
        await using var hostLifetime = host.ConfigureAwait(false);
        await app.StartAsync().WaitAsync(Wait).ConfigureAwait(false);
        var address = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var tokenCalls = 0;
        var connected = await WebSocketSessionConnector
            .ConnectAsync(
                new Uri($"ws://127.0.0.1:{new Uri(address).Port}/demo/session-ws"),
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) => new ValueTask<string>($"t{Interlocked.Increment(ref tokenCalls)}"),
                [ProtocolTokens.Json]
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await using var connectedLifetime = connected.ConfigureAwait(false);
        await connected
            .Client.HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var before = await CallJsonAsync(
                connected.Client,
                "api/echo/ping",
                """{"tag":"a"}""",
                SessionTransportKind.WebSocket
            )
            .ConfigureAwait(false);
        Expect.That(before.Contains("\"u1:0:a\"", StringComparison.Ordinal), $"initial: {before}");

        _ = await connected
            .Client.RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var after = await CallJsonAsync(
                connected.Client,
                "api/echo/ping",
                """{"tag":"b"}""",
                SessionTransportKind.WebSocket
            )
            .ConfigureAwait(false);
        Expect.That(after.Contains("\"u1:1:b\"", StringComparison.Ordinal), $"refreshed: {after}");
    }

    [Test]
    public async Task HublessCreateScopeAsync_CreatesNoSessionScope_AndInitializesEveryCall()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record EchoRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record EchoReply
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class Counts
            {
                public static int Guards;
                public static int SessionInits;
                public static int CallInits;
                public static readonly SemaphoreSlim Disposals = new(0);
            }

            public sealed class ScopedGuard : IDisposable
            {
                public ScopedGuard() => Interlocked.Increment(ref Counts.Guards);
                public void Dispose() => Counts.Disposals.Release();
            }

            public sealed class SessionInitializer(ScopedGuard guard) : IOpenTransportSessionScopeInitializer
            {
                public ValueTask InitializeAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
                {
                    _ = guard;
                    Interlocked.Increment(ref Counts.SessionInits);
                    return ValueTask.CompletedTask;
                }

                public ValueTask OnCredentialRefreshedAsync(IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken) =>
                    ValueTask.CompletedTask;
            }

            public sealed class CallInitializer(ScopedGuard guard) : IOpenTransportCallScopeInitializer
            {
                public ValueTask InitializeAsync(IServiceProvider services, CallContext context, CancellationToken cancellationToken)
                {
                    _ = guard;
                    Interlocked.Increment(ref Counts.CallInits);
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Unary", "unary", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class UnaryEndpoint
            {
                public ValueTask<EchoReply> HandleAsync(EchoRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new EchoReply { Message = request.Tag });
            }
            """;

        var assembly = Load(source);
        var counts = assembly.GetType("Demo.Counts")!;
        int Count(string name) => (int)counts.GetField(name)!.GetValue(null)!;
        var disposals = (SemaphoreSlim)counts.GetField("Disposals")!.GetValue(null)!;
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        services.AddScoped(assembly.GetType("Demo.ScopedGuard")!);
        services.AddScoped(
            typeof(IOpenTransportSessionScopeInitializer),
            assembly.GetType("Demo.SessionInitializer")!
        );
        services.AddScoped(
            typeof(IOpenTransportCallScopeInitializer),
            assembly.GetType("Demo.CallInitializer")!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = CreateScopeAsyncOf(assembly);

        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new TokenSubjectValidator(),
            catalog,
            (ctx, ct) => createScopeAsync(provider, ctx, ct)
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        var client = NewClient(pair, catalog, "u1");
        await using var clientLifetime = client.ConfigureAwait(false);
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            Count("Guards") == 0 && Count("SessionInits") == 0,
            $"a session scope was created: {Count("Guards")}, {Count("SessionInits")}"
        );

        for (var call = 1; call <= 2; call++)
        {
            _ = await CallJsonAsync(client, "api/unary", """{"tag":"a"}""").ConfigureAwait(false);
            await ExpectDisposalsAsync(disposals, 1).ConfigureAwait(false);
            Expect.That(
                Count("CallInits") == call && Count("Guards") == call && Count("SessionInits") == 0,
                $"call {call}: {Count("CallInits")}, {Count("Guards")}, {Count("SessionInits")}"
            );
        }
    }

    private static Assembly Load(string source)
    {
        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        return run.Load();
    }

    private static void AddOverlapServices(Assembly assembly, IServiceCollection services)
    {
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        services.AddScoped(assembly.GetType("Demo.SessionAmbient")!);
        services.AddScoped(assembly.GetType("Demo.CallAmbient")!);
        services.AddScoped(assembly.GetType("Demo.ScopedGuard")!);
        services.AddScoped(
            typeof(IOpenTransportSessionScopeInitializer),
            assembly.GetType("Demo.SessionInitializer")!
        );
        services.AddScoped(
            typeof(IOpenTransportCallScopeInitializer),
            assembly.GetType("Demo.CallInitializer")!
        );
    }

    private static Func<
        IServiceProvider,
        SessionScopeContext,
        CancellationToken,
        ValueTask<SessionHandlerScope>
    > CreateScopeAsyncOf(Assembly assembly) =>
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScopeAsync",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider), typeof(SessionScopeContext), typeof(CancellationToken)]
            )!
            .CreateDelegate<
                Func<
                    IServiceProvider,
                    SessionScopeContext,
                    CancellationToken,
                    ValueTask<SessionHandlerScope>
                >
            >();

    private static SessionClient NewClient(
        MemoryDuplexPair pair,
        IOperationCatalog catalog,
        string token
    ) =>
        new(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string>(token)
        );

    private static async Task ExpectDisposalsAsync(SemaphoreSlim disposals, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Expect.That(
                await disposals.WaitAsync(Wait).ConfigureAwait(false),
                $"disposal {i + 1} of {count} did not happen"
            );
        }

        Expect.That(disposals.CurrentCount == 0, $"{disposals.CurrentCount} extra disposals");
    }

    private static async Task<string> PostUnaryAsync(HttpClient client, string token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/unary");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static async Task<string> CallJsonAsync(
        SessionClient client,
        string path,
        string jsonBody,
        SessionTransportKind transport = SessionTransportKind.WebTransport
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        var msg = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            msg,
            new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
        );
        await stream.WriteAsync(msg.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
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
            transport,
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

    // A null body sends nothing: a client-stream or duplex initializer fails before a message is read.
    private static async Task<Problem> CallProblemAsync(
        SessionClient client,
        string path,
        string? jsonBody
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
            var end = new ArrayBufferWriter<byte>();
            FrameCodec.Write(end, SessionFrame.End);
            await stream
                .WriteAsync(end.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
            await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        }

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

    private sealed class FaultingInitializer(Func<Exception> fault)
        : IOpenTransportCallScopeInitializer
    {
        public ValueTask InitializeAsync(
            IServiceProvider services,
            CallContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromException(fault());
    }

    private sealed class ConflictMapper : IOpenTransportExceptionMapper
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return new ValueTask<Problem?>(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            );
        }
    }

    // The token names the subject; each validation expires later than the one before.
    private sealed class TokenSubjectValidator : ICredentialValidator
    {
        private int _sequence;

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            var seq = Interlocked.Increment(ref _sequence);
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal(
                        token,
                        "https://issuer.example",
                        ["User"],
                        now.AddSeconds(seq)
                    ),
                    now.AddMinutes(5 + seq)
                )
            );
        }
    }

    private sealed class TestUserValidator : ICredentialValidator
    {
        private int _sequence;

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            var seq = Interlocked.Increment(ref _sequence);
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal(
                        "u1",
                        "https://issuer.example",
                        ["User"],
                        now.AddSeconds(seq)
                    ),
                    now.AddMinutes(5 + seq)
                )
            );
        }
    }
}
