using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ExceptionMapperTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task GeneratedDispatchers_RouteUnhandledAndSpuriousCancelThroughExceptionMapper()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class FaultControl
            {
                public static Exception Fault { get; set; } = new InvalidOperationException("boom");
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Fail", "fail", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Problems = [409, 503])]
            public sealed class FailEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromException<Ack>(FaultControl.Fault);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcherSource = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcherSource.Contains(
                "operation.WriteUnhandledExceptionAsync(ex, cancellationToken)",
                StringComparison.Ordinal
            ),
            "dispatcher must delegate unhandled exceptions to OperationCall.WriteUnhandledExceptionAsync"
        );
        Expect.That(
            dispatcherSource.Contains(
                "when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)",
                StringComparison.Ordinal
            ),
            "dispatcher must guard OperationCanceledException on call token"
        );

        var assembly = run.Load();
        var faultControl = assembly.GetType("Demo.FaultControl")!;
        var mapper = new ScriptableMapper(
            (ex, _, _) =>
                ex is InvalidOperationException
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "mapped",
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    )
                : ex is TaskCanceledException
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "timeout",
                            [],
                            503,
                            "unavailable",
                            "https://app.example/problems/unavailable"
                        )
                    )
                : new ValueTask<Problem?>(
                    new Problem(
                        "disallowed",
                        [],
                        408,
                        "timeout",
                        "https://app.example/problems/408"
                    )
                )
        );

        // Session execution
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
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
        var scope = createScope(provider);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions { ExceptionMapper = mapper },
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        faultControl.GetProperty("Fault")!.SetValue(null, new InvalidOperationException("boom"));
        var mapped = await CallProblemAsync(client, "api/fail").ConfigureAwait(false);
        Expect.That(
            mapped.Status == 409 && mapped.Title == "conflict",
            $"session 409: {mapped.Status} {mapped.Title}"
        );

        faultControl.GetProperty("Fault")!.SetValue(null, new TaskCanceledException("spurious"));
        var spurious = await CallProblemAsync(client, "api/fail").ConfigureAwait(false);
        Expect.That(
            spurious.Status == 503 && spurious.Title == "unavailable",
            $"session spurious 503: {spurious.Status} {spurious.Title}"
        );

        faultControl.GetProperty("Fault")!.SetValue(null, new TimeoutException("disallowed-408"));
        var disallowed = await CallProblemAsync(client, "api/fail").ConfigureAwait(false);
        Expect.That(
            disallowed.Status == 500
                && disallowed.Title == "internal-error"
                && disallowed.Detail is null,
            $"session 408 collapse: {disallowed.Status} {disallowed.Title}"
        );

        // REST execution using DI fallback.
        faultControl.GetProperty("Fault")!.SetValue(null, new InvalidOperationException("boom"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder.Services, null]);
        builder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = RestHost.Start(new RestHostOptions(new AllowUserValidator()));
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, restOptions, true]);
        await app.StartAsync().ConfigureAwait(false);
        using var restClient = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/fail");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await restClient.SendAsync(request).ConfigureAwait(false);
        Expect.That((int)response.StatusCode == 409, $"rest mapped status {response.StatusCode}");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GeneratedStartWebTransport_AttachesDiExceptionMapperOnlyWhenNoneIsSet(
        bool explicitSet
    )
    {
        // The WebTransport types are stubs: the host keeps the options the generated code passes.
        const string source = """
            namespace Demo
            {
                [DataContract]
                public sealed record Ack
                {
                    [DataMember]
                    public required string Message { get; init; }
                }

                [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class PingEndpoint
                {
                    public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Ack { Message = "ok" });
                }
            }

            namespace OpenTransport.WebTransport
            {
                public sealed class WebTransportListenerOptions { }

                public sealed class WebTransportListener : System.IAsyncDisposable
                {
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                }
            }

            namespace OpenTransport.Session.WebTransport
            {
                public sealed class WebTransportServerSession : System.IAsyncDisposable
                {
                    public IDuplexSession Transport => throw new System.NotSupportedException();

                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                }

                public sealed class WebTransportSessionHost
                {
                    public static SessionOptions? Captured { get; private set; }

                    public bool TakingSessions { get; set; } = true;

                    public global::OpenTransport.WebTransport.WebTransportListener Listener { get; } = null!;

                    public void AttachSubjectRevoker(SubjectRevoker revoker) { }

                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                    public static Task<WebTransportSessionHost> ListenAsync(
                        global::OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions,
                        string mount,
                        IReadOnlyList<string> allowedOrigins,
                        SessionOptions options,
                        ICredentialValidator validator,
                        IOperationCatalog catalog,
                        int maxSessions,
                        System.Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
                        CancellationToken cancellationToken
                    )
                    {
                        Captured = options;
                        return Task.FromResult(new WebTransportSessionHost());
                    }

                    public async IAsyncEnumerable<WebTransportServerSession> AcceptAsync()
                    {
                        await Task.CompletedTask;
                        yield break;
                    }
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        var assembly = run.Load();
        var diMapper = new ScriptableMapper(
            static (_, _, _) => new ValueTask<Problem?>((Problem?)null)
        );
        var explicitMapper = new ScriptableMapper(
            static (_, _, _) => new ValueTask<Problem?>((Problem?)null)
        );
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
        services.AddSingleton<IOpenTransportExceptionMapper>(diMapper);
        var provider = services.BuildServiceProvider();
        await using var providerLifetime = provider.ConfigureAwait(false);
        var listener = Activator.CreateInstance(
            assembly.GetType("OpenTransport.WebTransport.WebTransportListenerOptions")!
        );
        var options = new OpenTransport.Session.SessionOptions
        {
            ExceptionMapper = explicitSet ? explicitMapper : null,
        };
        var start = (Task)
            assembly
                .GetType("Demo.DemoBindings")!
                .GetMethod("StartDemoWebTransport", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(
                    null,
                    [
                        listener,
                        options,
                        new AllowUserValidator(),
                        1,
                        provider,
                        CancellationToken.None,
                        null,
                    ]
                )!;
        await start.WaitAsync(Wait).ConfigureAwait(false);

        var captured = (OpenTransport.Session.SessionOptions)
            assembly
                .GetType("OpenTransport.Session.WebTransport.WebTransportSessionHost")!
                .GetProperty("Captured")!
                .GetValue(null)!;
        Expect.That(
            ReferenceEquals(captured.ExceptionMapper, explicitSet ? explicitMapper : diMapper),
            explicitSet
                ? "an explicit SessionOptions.ExceptionMapper is kept"
                : "the DI mapper is attached when none is set"
        );
    }

    [Test]
    public async Task GeneratedStartWebTransport_InitializesTheSessionScopeAfterAuthenticate()
    {
        // The stub host offers a per-accept factory too, so generated code that used it would
        // compile and fail here.
        const string source = """
            namespace Demo
            {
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
                }

                public sealed class SessionInitializer(SessionAmbient ambient) : IOpenTransportSessionScopeInitializer
                {
                    public static int Initialized { get; set; }

                    public ValueTask InitializeAsync(System.IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken)
                    {
                        Initialized++;
                        ambient.Subject = context.Principal?.Subject;
                        return ValueTask.CompletedTask;
                    }

                    public ValueTask OnCredentialRefreshedAsync(System.IServiceProvider services, SessionScopeContext context, CancellationToken cancellationToken) =>
                        ValueTask.CompletedTask;
                }

                [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
                public sealed class DemoService { }

                [OpenTransportHub(typeof(DemoService), "echo", "echo")]
                public sealed class EchoHub(SessionAmbient ambient)
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
                    public ValueTask<EchoReply> PingAsync(EchoRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new EchoReply { Message = (ambient.Subject ?? "missing") + ":" + request.Tag });
                }
            }

            namespace OpenTransport.WebTransport
            {
                public sealed class WebTransportListenerOptions { }

                public sealed class WebTransportListener : System.IAsyncDisposable
                {
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                }
            }

            namespace OpenTransport.Session.WebTransport
            {
                public sealed class WebTransportServerSession : System.IAsyncDisposable
                {
                    public IDuplexSession Transport => throw new System.NotSupportedException();

                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                }

                public sealed class WebTransportSessionHost
                {
                    public static System.Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>>? Factory { get; private set; }

                    public bool TakingSessions { get; set; } = true;

                    public global::OpenTransport.WebTransport.WebTransportListener Listener { get; } = null!;

                    public void AttachSubjectRevoker(SubjectRevoker revoker) { }

                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                    public static Task<WebTransportSessionHost> ListenAsync(
                        global::OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions,
                        string mount,
                        IReadOnlyList<string> allowedOrigins,
                        SessionOptions options,
                        ICredentialValidator validator,
                        IOperationCatalog catalog,
                        int maxSessions,
                        System.Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
                        CancellationToken cancellationToken
                    )
                    {
                        Factory = scopeFactory;
                        return Task.FromResult(new WebTransportSessionHost());
                    }

                    public static Task<WebTransportSessionHost> ListenAsync(
                        global::OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions,
                        string mount,
                        IReadOnlyList<string> allowedOrigins,
                        SessionOptions options,
                        ICredentialValidator validator,
                        IOperationCatalog catalog,
                        int maxSessions,
                        System.Func<SessionHandlerScope> scopeFactory,
                        CancellationToken cancellationToken
                    ) => Task.FromResult(new WebTransportSessionHost());

                    public async IAsyncEnumerable<WebTransportServerSession> AcceptAsync()
                    {
                        await Task.CompletedTask;
                        yield break;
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
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
        services.AddScoped(assembly.GetType("Demo.SessionAmbient")!);
        services.AddScoped(
            typeof(IOpenTransportSessionScopeInitializer),
            assembly.GetType("Demo.SessionInitializer")!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var listener = Activator.CreateInstance(
            assembly.GetType("OpenTransport.WebTransport.WebTransportListenerOptions")!
        );
        var start = (Task)
            assembly
                .GetType("Demo.DemoBindings")!
                .GetMethod("StartDemoWebTransport", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(
                    null,
                    [
                        listener,
                        new OpenTransport.Session.SessionOptions(),
                        new AllowUserValidator(),
                        1,
                        provider,
                        CancellationToken.None,
                        null,
                    ]
                )!;
        await start.WaitAsync(Wait).ConfigureAwait(false);

        var factory = (Func<
            SessionScopeContext,
            CancellationToken,
            ValueTask<SessionHandlerScope>
        >?)
            assembly
                .GetType("OpenTransport.Session.WebTransport.WebTransportSessionHost")!
                .GetProperty("Factory")!
                .GetValue(null);
        Expect.That(factory is not null, "Start must pass the post-AUTHENTICATE scope factory");
        var initialized = assembly.GetType("Demo.SessionInitializer")!.GetProperty("Initialized")!;
        Expect.That((int)initialized.GetValue(null)! == 0, "initialized before a session");

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            factory!
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            (int)initialized.GetValue(null)! == 1,
            $"initializations {initialized.GetValue(null)}"
        );

        var stream = await client
            .OpenCallAsync(new Open("api/echo/ping", []), CancellationToken.None)
            .ConfigureAwait(false);
        var message = new ArrayBufferWriter<byte>();
        var body = System.Text.Encoding.UTF8.GetBytes("""{"tag":"a"}""");
        FrameCodec.Write(message, new SessionFrame(FrameType.Message, body));
        await stream
            .WriteAsync(message.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        var reply = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var text = System.Text.Encoding.UTF8.GetString(reply.Span);
        Expect.That(text.Contains("\"u1:a\"", StringComparison.Ordinal), $"hub reply: {text}");
    }

    [Test]
    public async Task GeneratedHandlers_ReportEncodeFailuresAndClientStreamValidatorThrowsThroughMapper()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required int Seq { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class StreamControl
            {
                public static bool EmitFirstBeforeNull { get; set; }
            }

            public sealed class ThrowingChunkValidator : IRequestValidator<Chunk>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromException<IReadOnlyList<ProblemError>?>(
                        new InvalidOperationException("validator-boom")
                    );
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "BadUnary", "bad-unary", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class BadUnaryEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = null! });
            }

            [OpenTransportEndpoint(typeof(DemoService), "BadStream", "bad-stream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class BadStreamEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    Chunk request,
                    [EnumeratorCancellation] CancellationToken cancellationToken = default
                )
                {
                    if (StreamControl.EmitFirstBeforeNull)
                    {
                        yield return new Ack { Message = "ok" };
                    }

                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return new Ack { Message = null! };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class UploadEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                    }

                    return new Ack { Message = "ok" };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Masking", "masking", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class MaskingEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        throw new ProblemException(
                            new Problem(null, [], 409, "masked", "https://app.example/problems/masked")
                        );
                    }

                    return new Ack { Message = "ok" };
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
        var streamControl = assembly.GetType("Demo.StreamControl")!;
        var seen = new List<(string Key, Exception Ex)>();
        var mapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                seen.Add((ctx.OperationKey, ex));
                return new ValueTask<Problem?>(
                    new Problem(
                        "conflict",
                        [],
                        409,
                        "conflict",
                        "https://app.example/problems/conflict"
                    )
                );
            }
        );

        // Session unary and server-stream encode failures.
        var sessionServices = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [sessionServices, null]);
        var sessionProvider = sessionServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var sessionProviderLifetime = sessionProvider.ConfigureAwait(false);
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
        var scope = createScope(sessionProvider);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions { ExceptionMapper = mapper },
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var sessionUnary = await CallProblemAsync(client, "api/bad-unary").ConfigureAwait(false);
        Expect.That(
            sessionUnary is { Status: 500, Title: "internal-error", Detail: null },
            $"session bad-unary: {sessionUnary.Status} {sessionUnary.Title}"
        );

        streamControl.GetProperty("EmitFirstBeforeNull")!.SetValue(null, false);
        var sessionStream = await CallStreamProblemAsync(
                client,
                "api/bad-stream",
                "{\"seq\":1}"u8.ToArray()
            )
            .ConfigureAwait(false);
        Expect.That(
            sessionStream is { Status: 500, Title: "internal-error", Detail: null },
            $"session bad-stream: {sessionStream.Status} {sessionStream.Title}"
        );

        // REST unary, server-stream before & after first item, and client-stream validator throw.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder.Services, null]);
        builder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        var validatorServiceType = typeof(IRequestValidator<>).MakeGenericType(
            assembly.GetType("Demo.Chunk")!
        );
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = RestHost.Start(new RestHostOptions(new AllowUserValidator()));
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, restOptions, true]);
        await app.StartAsync().ConfigureAwait(false);
        using var restClient = app.GetTestClient();

        using (var unaryReq = new HttpRequestMessage(HttpMethod.Get, "/api/bad-unary"))
        {
            unaryReq.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
            unaryReq.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var unaryResp = await restClient.SendAsync(unaryReq).ConfigureAwait(false);
            var body = await unaryResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                (int)unaryResp.StatusCode == 500
                    && ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var unaryProb)
                        == WireReason.None
                    && unaryProb is { Status: 500, Title: "internal-error", Detail: null },
                $"rest bad-unary: {unaryResp.StatusCode}"
            );
        }

        streamControl.GetProperty("EmitFirstBeforeNull")!.SetValue(null, false);
        using (var beforeReq = new HttpRequestMessage(HttpMethod.Post, "/api/bad-stream"))
        {
            beforeReq.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
            beforeReq.Headers.TryAddWithoutValidation(
                "Accept",
                "application/vnd.opentransport.json-frames"
            );
            var content = new ByteArrayContent("{\"seq\":1}"u8.ToArray());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            beforeReq.Content = content;
            using var beforeResp = await restClient.SendAsync(beforeReq).ConfigureAwait(false);
            var body = await beforeResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                (int)beforeResp.StatusCode == 500
                    && ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var beforeProb)
                        == WireReason.None
                    && beforeProb is { Status: 500, Title: "internal-error", Detail: null },
                $"rest bad-stream before: {beforeResp.StatusCode}"
            );
        }

        streamControl.GetProperty("EmitFirstBeforeNull")!.SetValue(null, true);
        using (var afterReq = new HttpRequestMessage(HttpMethod.Post, "/api/bad-stream"))
        {
            afterReq.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
            afterReq.Headers.TryAddWithoutValidation(
                "Accept",
                "application/vnd.opentransport.json-frames"
            );
            var content = new ByteArrayContent("{\"seq\":1}"u8.ToArray());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            afterReq.Content = content;
            using var afterResp = await restClient.SendAsync(afterReq).ConfigureAwait(false);
            var body = await afterResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                (int)afterResp.StatusCode == 200,
                $"rest bad-stream after: {afterResp.StatusCode}"
            );
            var problem = ReadLastProblemFrame(body);
            Expect.That(
                problem is { Status: 500, Title: "internal-error", Detail: null },
                $"rest bad-stream after problem: {problem.Status} {problem.Title}"
            );
        }

        // Use a separate REST host with ThrowingChunkValidator so it does not intercept /api/bad-stream.
        var validatingRestBuilder = WebApplication.CreateBuilder();
        validatingRestBuilder.WebHost.UseTestServer();
        validatingRestBuilder.Logging.ClearProviders();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [validatingRestBuilder.Services, null]);
        validatingRestBuilder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        validatingRestBuilder.Services.AddSingleton(
            validatorServiceType,
            Activator.CreateInstance(assembly.GetType("Demo.ThrowingChunkValidator")!)!
        );
        var validatingRestApp = validatingRestBuilder.Build();
        await using var validatingRestAppLifetime = validatingRestApp.ConfigureAwait(false);
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [validatingRestApp, restOptions, true]);
        await validatingRestApp.StartAsync().ConfigureAwait(false);
        using var validatingRestClient = validatingRestApp.GetTestClient();

        var frames = new ArrayBufferWriter<byte>();
        FrameCodec.Write(frames, new SessionFrame(FrameType.Message, "{\"seq\":1}"u8.ToArray()));
        FrameCodec.Write(frames, SessionFrame.End);
        using (var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload"))
        {
            uploadReq.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
            uploadReq.Headers.TryAddWithoutValidation("Accept", "application/json");
            var content = new ByteArrayContent(frames.WrittenMemory.ToArray());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                "application/vnd.opentransport.json-frames"
            );
            uploadReq.Content = content;
            using var uploadResp = await validatingRestClient
                .SendAsync(uploadReq)
                .ConfigureAwait(false);
            Expect.That(
                (int)uploadResp.StatusCode == 409,
                $"rest upload validator throw should map to declared 409, got {uploadResp.StatusCode}"
            );
        }

        // A handler that catches the validator fault and throws its own problem does not mask it.
        using (var maskReq = new HttpRequestMessage(HttpMethod.Post, "/api/masking"))
        {
            maskReq.Headers.TryAddWithoutValidation("Authorization", "Bearer u1");
            maskReq.Headers.TryAddWithoutValidation("Accept", "application/json");
            var content = new ByteArrayContent(frames.WrittenMemory.ToArray());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                "application/vnd.opentransport.json-frames"
            );
            maskReq.Content = content;
            using var maskResp = await validatingRestClient
                .SendAsync(maskReq)
                .ConfigureAwait(false);
            var body = await maskResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                (int)maskResp.StatusCode == 409
                    && ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var maskProb)
                        == WireReason.None
                    && maskProb is { Title: "conflict" },
                $"rest masking: {maskResp.StatusCode}"
            );
        }

        // A Session client-stream validator fault reaches the mapper too.
        var validatingServices = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [validatingServices, null]);
        validatingServices.AddSingleton(
            validatorServiceType,
            Activator.CreateInstance(assembly.GetType("Demo.ThrowingChunkValidator")!)!
        );
        var validatingProvider = validatingServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var validatingProviderLifetime = validatingProvider.ConfigureAwait(false);
        var validatingPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.Json
        );
        var validatingScope = createScope(validatingProvider);
        await using var validatingScopeLifetime = validatingScope.ConfigureAwait(false);
        var validatingServer = new SessionServer(
            validatingPair.Server,
            new OpenTransport.Session.SessionOptions { ExceptionMapper = mapper },
            new AllowUserValidator(),
            catalog,
            validatingScope.Handler,
            validatingScope.RecordHubs
        );
        await using var validatingServerLifetime = validatingServer.ConfigureAwait(false);
        var validatingClient = new SessionClient(
            validatingPair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var validatingClientLifetime = validatingClient.ConfigureAwait(false);
        validatingServer.Start();
        await validatingClient
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var sessionUpload = await CallStreamProblemAsync(
                validatingClient,
                "api/upload",
                "{\"seq\":1}"u8.ToArray()
            )
            .ConfigureAwait(false);
        Expect.That(
            sessionUpload is { Status: 409, Title: "conflict" },
            $"session upload validator: {sessionUpload.Status} {sessionUpload.Title}"
        );

        Expect.That(
            seen.Count == 8
                && seen[6].Key == "api/masking"
                && seen[6].Ex is InvalidOperationException { Message: "validator-boom" }
                && seen[7].Key == "api/upload"
                && seen[7].Ex is InvalidOperationException { Message: "validator-boom" }
                && seen[0].Key == "api/bad-unary"
                && seen[0].Ex is WireEncodeException { Reason: WireReason.NullNotAllowed }
                && seen[1].Key == "api/bad-stream"
                && seen[1].Ex is WireEncodeException { Reason: WireReason.NullNotAllowed }
                && seen[2].Key == "api/bad-unary"
                && seen[2].Ex is WireEncodeException { Reason: WireReason.NullNotAllowed }
                && seen[3].Key == "api/bad-stream"
                && seen[3].Ex is WireEncodeException { Reason: WireReason.NullNotAllowed }
                && seen[4].Key == "api/bad-stream"
                && seen[4].Ex is WireEncodeException { Reason: WireReason.NullNotAllowed }
                && seen[5].Key == "api/upload"
                && seen[5].Ex is InvalidOperationException { Message: "validator-boom" },
            $"unexpected mapper observations: {seen.Count}"
        );
    }

    [Test]
    public async Task GeneratedValidators_ThrowingProblemException_BypassTheMapper()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required int Seq { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public sealed class ProblemChunkValidator : IRequestValidator<Chunk>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) =>
                    throw new ProblemException(
                        new Problem(null, [], 409, "explicit", "https://app.example/problems/x")
                    );
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(
                typeof(DemoService),
                "One",
                "one",
                Method = OpenTransportMethod.Post,
                Transports = OpenTransportTransports.All,
                Problems = [409]
            )]
            public sealed class OneEndpoint
            {
                public ValueTask<Ack> HandleAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }

            [OpenTransportEndpoint(
                typeof(DemoService),
                "Many",
                "many",
                Method = OpenTransportMethod.Post,
                Transports = OpenTransportTransports.All,
                Problems = [409]
            )]
            public sealed class ManyEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    Chunk request,
                    [EnumeratorCancellation] CancellationToken cancellationToken = default
                )
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    yield return new Ack { Message = "ok" };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var assembly = run.Load();
        var mapperCalls = 0;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
            {
                Interlocked.Increment(ref mapperCalls);
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
        services.AddSingleton(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.Chunk")!),
            Activator.CreateInstance(assembly.GetType("Demo.ProblemChunkValidator")!)!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var scope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!
            .CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>()(provider);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions { ExceptionMapper = mapper },
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        foreach (var path in new[] { "api/one", "api/many" })
        {
            var problem = await CallStreamProblemAsync(client, path, "{\"seq\":1}"u8.ToArray())
                .ConfigureAwait(false);
            Expect.That(
                problem is { Status: 409, Title: "explicit" },
                $"{path}: {problem.Status} {problem.Title}"
            );
        }

        Expect.That(Volatile.Read(ref mapperCalls) == 0, $"mapper calls: {mapperCalls}");
    }

    [Test]
    public async Task GeneratedRecordHubEncodeFailure_Forces500_EvenWhenTheMapperReturns409()
    {
        const string source = """
            namespace Demo;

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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "notes", "notes")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed class NotesHub : IRecordHubHandler<NotePatch, Note>
            {
                [OpenTransportOperation(
                    "Open",
                    "open/{id}",
                    Transports = OpenTransportTransports.Session,
                    Problems = [409]
                )]
                public IAsyncEnumerable<Note> OpenAsync(
                    Guid id,
                    IAsyncEnumerable<NotePatch> patches
                ) =>
                    throw new NotImplementedException();

                public ValueTask<RecordOpenResult<Note>> OpenAsync(
                    Guid? id,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult(
                        RecordOpenResult<Note>.Opened(
                            id!.Value,
                            new Note { Id = id.Value, Title = null! }
                        )
                    );

                public ValueTask<RecordApplyResult<Note>> ApplyAsync(
                    Guid id,
                    NotePatch request,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var assembly = run.Load();
        Exception? seen = null;
        var mapper = new ScriptableMapper(
            (ex, _, _) =>
            {
                seen = ex;
                return new ValueTask<Problem?>(
                    new Problem(null, [], 409, "conflict", "https://app.example/problems/c")
                );
            }
        );
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var scope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!
            .CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>()(provider);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions { ExceptionMapper = mapper },
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var key = scope.RecordHubs![0].OperationKey;
        var stream = await client
            .OpenCallAsync(
                new Open(key, [new OpenParameter("id", new SlotValue.UuidValue(Guid.NewGuid()))]),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var bytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            bytes.Span,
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
            problemReason == WireReason.None
                && problem is { Status: 500, Title: "internal-error", Detail: null },
            $"record encode: {problem?.Status} {problem?.Title}"
        );
        Expect.That(
            seen is WireEncodeException { Reason: WireReason.NullNotAllowed },
            $"mapper saw {seen?.GetType().Name}"
        );
    }

    [Test]
    public async Task GeneratedStreams_ReportAHandlerFaultAfterAnIncomingFault_AndNotTheAbort()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required int Seq { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class Probe
            {
                public static System.Threading.Tasks.TaskCompletionSource Disposed { get; set; } =
                    new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

                public static ProblemException Raised { get; } =
                    new(new Problem(null, [], 409, "late", "https://app.example/problems/late"));
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Replace", "replace", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class ReplaceEndpoint : System.IDisposable
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        throw new InvalidOperationException("after-fault");
                    }

                    return new Ack { Message = "ok" };
                }

                public void Dispose() => Probe.Disposed.TrySetResult();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Pass", "pass", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class PassEndpoint : System.IDisposable
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                    }

                    return new Ack { Message = "ok" };
                }

                public void Dispose() => Probe.Disposed.TrySetResult();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Repeat", "repeat", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class RethrowEndpoint : System.IDisposable
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        try
                        {
                            await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                            {
                            }
                        }
                        catch (System.OperationCanceledException)
                        {
                        }

                        throw;
                    }

                    return new Ack { Message = "ok" };
                }

                public void Dispose() => Probe.Disposed.TrySetResult();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Late", "late", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [409])]
            public sealed class LateEndpoint : System.IDisposable
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        throw Probe.Raised;
                    }

                    return new Ack { Message = "ok" };
                }

                public void Dispose() => Probe.Disposed.TrySetResult();
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var disposed = assembly.GetType("Demo.Probe")!.GetProperty("Disposed")!;
        var seen = new ConcurrentQueue<(string Key, Exception Ex)>();
        var mapper = new ScriptableMapper(
            (ex, ctx, _) =>
            {
                seen.Enqueue((ctx.OperationKey, ex));
                return new ValueTask<Problem?>((Problem?)null);
            }
        );
        var reports = new ConcurrentQueue<(string Key, Exception Ex, bool WriteFault)>();
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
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
        var scope = createScope(provider);
        await using var scopeLifetime = scope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (ctx, ex, outcome) =>
                    reports.Enqueue((ctx.OperationKey, ex, outcome.TransportWriteFault)),
            },
            new AllowUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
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
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // A decode fault: the one PROBLEM 400 is written, then the handler throws its own exception.
        var decodeFault = await CallStreamProblemAsync(
                client,
                "api/replace",
                "{\"seq\":\"x\"}"u8.ToArray()
            )
            .ConfigureAwait(false);
        Expect.That(decodeFault.Status == 400, $"decode fault: {decodeFault.Status}");
        await ((TaskCompletionSource)disposed.GetValue(null)!)
            .Task.WaitAsync(Wait)
            .ConfigureAwait(false);

        // An invalid frame: the stream is reset, then the handler throws its own exception.
        disposed.SetValue(
            null,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        var invalid = await client
            .OpenCallAsync(new Open("api/replace", []), CancellationToken.None)
            .ConfigureAwait(false);
        var refused = new ArrayBufferWriter<byte>();
        FrameCodec.Write(refused, new SessionFrame(FrameType.Problem, "{}"u8.ToArray()));
        await invalid
            .WriteAsync(refused.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);
        var answer = await invalid
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await ((TaskCompletionSource)disposed.GetValue(null)!)
            .Task.WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            answer.Length == 0 && invalid.PeerReset == StreamResetCode.FrameError,
            $"invalid frame: {answer.Length} {invalid.PeerReset}"
        );

        // The dispatcher's own abort, let through by the handler, is no handler fault.
        disposed.SetValue(
            null,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        var passed = await CallStreamProblemAsync(client, "api/pass", "{\"seq\":\"x\"}"u8.ToArray())
            .ConfigureAwait(false);
        Expect.That(passed.Status == 400, $"pass: {passed.Status}");
        await ((TaskCompletionSource)disposed.GetValue(null)!)
            .Task.WaitAsync(Wait)
            .ConfigureAwait(false);

        // The first abort, rethrown after a second enumeration, is still the dispatcher's own.
        disposed.SetValue(
            null,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        var rethrown = await CallStreamProblemAsync(
                client,
                "api/repeat",
                "{\"seq\":\"x\"}"u8.ToArray()
            )
            .ConfigureAwait(false);
        Expect.That(rethrown.Status == 400, $"rethrow: {rethrown.Status}");
        await ((TaskCompletionSource)disposed.GetValue(null)!)
            .Task.WaitAsync(Wait)
            .ConfigureAwait(false);

        // A ProblemException after the fault: reported, never mapped, and no second ending.
        disposed.SetValue(
            null,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        var late = await CallStreamProblemAsync(client, "api/late", "{\"seq\":\"x\"}"u8.ToArray())
            .ConfigureAwait(false);
        Expect.That(late.Status == 400, $"late: {late.Status}");
        await ((TaskCompletionSource)disposed.GetValue(null)!)
            .Task.WaitAsync(Wait)
            .ConfigureAwait(false);
        var raised = assembly.GetType("Demo.Probe")!.GetProperty("Raised")!.GetValue(null);
        var reported = reports.ToArray();
        Expect.That(
            reported.Length == 1
                && reported[0].Key == "api/late"
                && ReferenceEquals(reported[0].Ex, raised)
                && !reported[0].WriteFault,
            $"reports: {string.Join(",", reported.Select(e => e.Key + " " + e.Ex.GetType().Name))}"
        );

        var observed = seen.ToArray();
        Expect.That(
            observed.Length == 2
                && Array.TrueForAll(
                    observed,
                    entry =>
                        entry.Key == "api/replace"
                        && entry.Ex is InvalidOperationException { Message: "after-fault" }
                ),
            $"mapper observations: {string.Join(",", observed.Select(e => e.Key + " " + e.Ex.Message))}"
        );
    }

    private static async Task<Problem> CallStreamProblemAsync(
        SessionClient client,
        string path,
        ReadOnlyMemory<byte> requestPayload
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        var message = new ArrayBufferWriter<byte>();
        FrameCodec.Write(message, new SessionFrame(FrameType.Message, requestPayload));
        await stream
            .WriteAsync(message.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        while (true)
        {
            var frameBytes = await stream
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                frameBytes.Length > 0,
                $"unexpected end of stream (PeerReset={stream.PeerReset})"
            );
            var reason = FrameCodec.TryRead(
                frameBytes.Span,
                SessionTransportKind.WebTransport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(
                reason == FrameReason.None && frame is not null && consumed == frameBytes.Length,
                $"frame reason {reason}, consumed {consumed}/{frameBytes.Length}"
            );
            if (frame!.Type == FrameType.Problem)
            {
                var problemReason = ProtocolCodec.ReadProblem(
                    SessionCodecKind.Json,
                    frame.Payload.Span,
                    out var problem
                );
                Expect.That(
                    problemReason == WireReason.None && problem is not null,
                    $"problem decode: {problemReason}"
                );
                var after = await stream
                    .ReadAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(Wait)
                    .ConfigureAwait(false);
                Expect.That(after.Length == 0, "a frame follows the PROBLEM");
                return problem!;
            }
        }
    }

    private static Problem ReadLastProblemFrame(byte[] bytes)
    {
        var offset = 0;
        SessionFrame? last = null;
        while (offset < bytes.Length)
        {
            var reason = FrameCodec.TryRead(
                bytes.AsSpan(offset),
                SessionTransportKind.WebSocket,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(reason == FrameReason.None && frame is not null, $"frame reason {reason}");
            last = frame;
            offset += consumed;
        }

        Expect.That(last is { Type: FrameType.Problem }, $"expected PROBLEM, got {last?.Type}");
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            last!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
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

    private sealed class AllowUserValidator : ICredentialValidator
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

    private sealed class ScriptableMapper(
        Func<Exception, CallContext, CancellationToken, ValueTask<Problem?>> map
    ) : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        ) => map(exception, context, cancellationToken);
    }
}
