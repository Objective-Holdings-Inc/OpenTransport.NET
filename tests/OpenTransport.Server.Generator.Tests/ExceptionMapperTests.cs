using System;
using System.Buffers;
using System.Net.Http;
using System.Reflection;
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
                "WriteUnhandledExceptionAsync(operation, ex, cancellationToken)",
                StringComparison.Ordinal
            ),
            "dispatcher must delegate unhandled exceptions to OperationCall.WriteUnhandledExceptionAsync"
        );
        Expect.That(
            dispatcherSource.Contains(
                "when (cancellationToken.IsCancellationRequested)",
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
            .Invoke(null, [services]);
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
            static (_, _) => new ValueTask<string>("u1")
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
            .Invoke(null, [builder.Services]);
        builder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var restOptions = new RestHostOptions(["https://app.example"], new AllowUserValidator());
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
    public void GeneratedStartWebTransport_EmitsDiExceptionMapperFallback()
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

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """;

        var wtStubRef = ServerHarness.CompileLibrary(
            """
            namespace OpenTransport.WebTransport
            {
                public sealed class WebTransportListenerOptions { }
            }

            namespace OpenTransport.Session.WebTransport
            {
                public sealed class WebTransportSessionHost { }
            }
            """,
            "WebTransportHostStub"
        );
        var run = ServerHarness.GenerateCatalog(source, extraReferences: [wtStubRef]);
        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindings.Contains("WithExceptionMapper(exceptionMapper)", StringComparison.Ordinal),
            "StartDemoWebTransport must wire DI IOpenTransportExceptionMapper fallback"
        );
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
