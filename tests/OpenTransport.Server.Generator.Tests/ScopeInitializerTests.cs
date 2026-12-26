using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ScopeInitializerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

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
                public static int InitThrows { get; set; }
                public static int Disposals { get; set; }
                public static int EndpointConstructed { get; set; }
                public static void Reset()
                {
                    InitThrows = 0;
                    Disposals = 0;
                    EndpointConstructed = 0;
                }
            }

            public sealed class ScopedGuard : IDisposable
            {
                public void Dispose() => ScopeInitTracker.Disposals++;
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
        Expect.That(
            (int)tracker.GetProperty("Disposals")!.GetValue(null)! == beforeDisposals + 1,
            "scope must dispose when initializer throws"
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
        var restOptions = new RestHostOptions(["https://app.example"], new TestUserValidator());
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, restOptions, true]);
        await app.StartAsync().ConfigureAwait(false);
        using var restClient = app.GetTestClient();
        using var restRequest = new HttpRequestMessage(HttpMethod.Post, "/api/unary");
        restRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
        restRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
        restRequest.Content = new StringContent(
            """{"tag":"rest"}""",
            Encoding.UTF8,
            "application/json"
        );
        using var restResponse = await restClient.SendAsync(restRequest).ConfigureAwait(false);
        var restBody = await restResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
        Expect.That(
            (int)restResponse.StatusCode == 200
                && restBody.Contains("\"u1:rest\"", StringComparison.Ordinal),
            $"rest unary status={restResponse.StatusCode} body={restBody}"
        );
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

                [OpenTransportOperation("Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.Session, Problems = [400, 422])]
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

    private static async Task<string> CallJsonAsync(
        SessionClient client,
        string path,
        string jsonBody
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

    private static async Task<Problem> CallProblemAsync(
        SessionClient client,
        string path,
        string jsonBody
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
