using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Timeouts;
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

internal sealed class RestConventionsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private const string SERVICE_SOURCE = """
        using System.Runtime.CompilerServices;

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

        [DataContract]
        public sealed record Chunk
        {
            [DataMember]
            public required string Data { get; init; }
        }

        [DataContract]
        public sealed record UploadSummary
        {
            [DataMember]
            public required int Chunks { get; init; }

            [DataMember]
            public required long TotalBytes { get; init; }
        }

        public static class GateControl
        {
            public static TaskCompletionSource? PingEntered { get; set; }
            public static TaskCompletionSource? PingRelease { get; set; }
            public static TaskCompletionSource? WatchEntered { get; set; }
            public static TaskCompletionSource? WatchRelease { get; set; }
        }

        [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
        public sealed class DemoService { }

        [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
        public sealed class PingEndpoint
        {
            public async ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken)
            {
                _ = callContext;
                GateControl.PingEntered?.TrySetResult();
                if (GateControl.PingRelease is { } gate)
                {
                    await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return new Ack { Message = request.Tag };
            }
        }

        [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 413])]
        public sealed class UploadEndpoint
        {
            public async ValueTask<UploadSummary> HandleAsync(IAsyncEnumerable<Chunk> chunks, CallContext callContext, CancellationToken cancellationToken)
            {
                _ = callContext;
                var count = 0;
                long total = 0;
                await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    count++;
                    total += chunk.Data.Length;
                }

                return new UploadSummary { Chunks = count, TotalBytes = total };
            }
        }

        [OpenTransportEndpoint(typeof(DemoService), "Watch", "watch", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
        public sealed class WatchEndpoint
        {
            public async IAsyncEnumerable<Ack> HandleAsync(PingRequest request, CallContext callContext, [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                _ = callContext;
                GateControl.WatchEntered?.TrySetResult();
                if (GateControl.WatchRelease is { } gate)
                {
                    await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                yield return new Ack { Message = request.Tag };
            }
        }

        [OpenTransportEndpoint(typeof(DemoService), "SessionOnly", "session-only", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.WebSocket)]
        public sealed class SessionOnlyEndpoint
        {
            public ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken)
            {
                _ = cancellationToken;
                return ValueTask.FromResult(new Ack { Message = request.Tag });
            }
        }
        """;

    [Test]
    public async Task MapDemoRest_ReturnsConventionBuilder_ScopesConventionsToRestRoutes_AndEnforcesOverrides()
    {
        var run = ServerHarness.GenerateCatalog(SERVICE_SOURCE);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var restType = assembly.GetType("Demo.DemoRest")!;
        var mapMethod = restType.GetMethod(
            "MapDemoRest",
            BindingFlags.Public | BindingFlags.Static
        )!;
        Expect.That(
            mapMethod.ReturnType == typeof(IEndpointConventionBuilder),
            $"expected IEndpointConventionBuilder return, got {mapMethod.ReturnType}"
        );
        var parameters = mapMethod.GetParameters();
        Expect.That(
            parameters.Length == 3
                && parameters[0].ParameterType == typeof(IEndpointRouteBuilder)
                && parameters[1].ParameterType == typeof(RestHostOptions)
                && parameters[2].ParameterType == typeof(bool)
                && parameters[2].HasDefaultValue
                && Equals(parameters[2].DefaultValue, false),
            "MapDemoRest must keep exact 3-parameter signature"
        );

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var options = new RestHostOptions(
            ["https://app.example"],
            new AllowUserValidator(),
            timeProvider: clock,
            clientStreamLimit: 256
        )
        {
            RequestTimeout = TimeSpan.FromSeconds(10),
            ConfigureEndpoint = static (op, builder) =>
                builder.WithMetadata(new HostTag("host:" + op.Descriptor.Key)),
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                ["api/ping"] = new()
                {
                    RequestTimeout = TimeSpan.FromSeconds(3),
                    ConfigureEndpoint = static builder =>
                        builder.WithMetadata(new OpTag("op:api/ping")),
                },
                ["api/upload"] = new()
                {
                    ClientStreamLimit = 1024,
                    ConfigureEndpoint = static builder =>
                        builder.WithMetadata(new OpTag("op:api/upload")),
                },
                ["api/watch"] = new()
                {
                    RequestTimeout = Timeout.InfiniteTimeSpan,
                    ConfigureEndpoint = static builder =>
                        builder.WithMetadata(new OpTag("op:api/watch")),
                },
            },
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var bindingsType = assembly.GetType("Demo.DemoBindings")!;
        bindingsType
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder.Services]);

        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var conventionBuilder = (IEndpointConventionBuilder)
            mapMethod.Invoke(null, [app, options, true])!;
        conventionBuilder.WithMetadata(new ServiceTag("demo-service"));

        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        // 1. Verify whole-service and per-operation metadata attach to REST routes ONLY.
        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        RouteEndpoint? pingEp = null;
        RouteEndpoint? uploadEp = null;
        RouteEndpoint? watchEp = null;
        RouteEndpoint? notAllowedEp = null;
        var fallbackCount = 0;
        foreach (var endpoint in dataSource.Endpoints)
        {
            if (endpoint is not RouteEndpoint route)
            {
                continue;
            }

            switch (route.RoutePattern.RawText)
            {
                case "/api/ping":
                    pingEp = route;
                    break;
                case "/api/upload":
                    uploadEp = route;
                    break;
                case "/api/watch":
                    watchEp = route;
                    break;
                case "/api/session-only":
                    notAllowedEp = route;
                    break;
                default:
                    fallbackCount++;
                    Expect.That(
                        route.Metadata.GetMetadata<ServiceTag>() is null,
                        "fallback must not receive whole-service metadata"
                    );
                    Expect.That(
                        route.Metadata.GetMetadata<HostTag>() is null,
                        "fallback must not receive host ConfigureEndpoint metadata"
                    );
                    break;
            }
        }

        Expect.That(
            pingEp is not null && uploadEp is not null && watchEp is not null,
            "all 3 REST endpoints must be mapped"
        );
        Expect.That(notAllowedEp is not null, "session-only 405 endpoint must be mapped");
        Expect.That(fallbackCount == 1, $"expected 1 fallback endpoint, got {fallbackCount}");

        Expect.That(
            pingEp!.Metadata.GetMetadata<ServiceTag>()?.Value == "demo-service"
                && pingEp.Metadata.GetMetadata<HostTag>()?.Value == "host:api/ping"
                && pingEp.Metadata.GetMetadata<OpTag>()?.Value == "op:api/ping"
                && pingEp.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && pingEp.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "ping endpoint metadata"
        );
        Expect.That(
            uploadEp!.Metadata.GetMetadata<ServiceTag>()?.Value == "demo-service"
                && uploadEp.Metadata.GetMetadata<HostTag>()?.Value == "host:api/upload"
                && uploadEp.Metadata.GetMetadata<OpTag>()?.Value == "op:api/upload"
                && uploadEp.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && uploadEp.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "upload endpoint metadata"
        );
        Expect.That(
            watchEp!.Metadata.GetMetadata<ServiceTag>()?.Value == "demo-service"
                && watchEp.Metadata.GetMetadata<HostTag>()?.Value == "host:api/watch"
                && watchEp.Metadata.GetMetadata<OpTag>()?.Value == "op:api/watch"
                && watchEp.Metadata.GetMetadata<DisableRequestTimeoutAttribute>() is not null
                && watchEp.Metadata.GetMetadata<RequestTimeoutPolicy>() is null,
            "watch endpoint metadata"
        );
        Expect.That(
            notAllowedEp!.Metadata.GetMetadata<ServiceTag>() is null
                && notAllowedEp.Metadata.GetMetadata<HostTag>() is null,
            "405 not-allowed endpoint must not receive REST conventions"
        );

        // 2. Normal unary wire behavior unchanged, plus 405 and 404 routes still work.
        using (
            var okPing = await PostJsonAsync(client, "/api/ping", """{"tag":"hello"}""")
                .ConfigureAwait(false)
        )
        {
            Expect.That(okPing.StatusCode == HttpStatusCode.OK, $"ping status {okPing.StatusCode}");
            var text = await okPing.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(text == """{"message":"hello"}""", "ping body: " + text);
        }

        using (
            var notAllowedResp = await PostJsonAsync(
                    client,
                    "/api/session-only",
                    """{"tag":"no"}"""
                )
                .ConfigureAwait(false)
        )
        {
            Expect.That(
                (int)notAllowedResp.StatusCode == 405,
                $"expected 405, got {(int)notAllowedResp.StatusCode}"
            );
        }

        using (
            var fallbackResp = await PostJsonAsync(client, "/api/unknown", """{"tag":"no"}""")
                .ConfigureAwait(false)
        )
        {
            Expect.That(
                (int)fallbackResp.StatusCode == 404,
                $"expected 404, got {(int)fallbackResp.StatusCode}"
            );
        }

        // 3. Per-operation ClientStreamLimit override (1024 over host 256) takes effect on /api/upload.
        var oneChunk = Encoding.UTF8.GetBytes("""{"data":"0123456789abcdef"}""");
        var raisedBody = BuildFrames(oneChunk, 12);
        Expect.That(
            raisedBody.Length > 256 && raisedBody.Length <= 1024,
            $"raised body length {raisedBody.Length}"
        );
        using (
            var uploadOk = await PostFramesAsync(client, "/api/upload", raisedBody)
                .ConfigureAwait(false)
        )
        {
            Expect.That(
                uploadOk.StatusCode == HttpStatusCode.OK,
                $"upload ok status {uploadOk.StatusCode}"
            );
            var text = await uploadOk.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(text == """{"chunks":12,"totalBytes":192}""", "upload body: " + text);
        }

        var overOverrideBody = BuildFrames(oneChunk, 45);
        Expect.That(overOverrideBody.Length > 1024, $"over body length {overOverrideBody.Length}");
        using (
            var uploadTooLarge = await PostFramesAsync(client, "/api/upload", overOverrideBody)
                .ConfigureAwait(false)
        )
        {
            Expect.That(
                (int)uploadTooLarge.StatusCode == 413,
                $"expected 413, got {(int)uploadTooLarge.StatusCode}"
            );
        }

        // 4. Finite RequestTimeout override (3s) on /api/ping -> 503 unavailable.
        var gateControl = assembly.GetType("Demo.GateControl")!;
        var pingEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pingRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        gateControl.GetProperty("PingEntered")!.SetValue(null, pingEntered);
        gateControl.GetProperty("PingRelease")!.SetValue(null, pingRelease);

        var pingTask = PostJsonAsync(client, "/api/ping", """{"tag":"slow"}""");
        await pingEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        using (var timedOutResp = await pingTask.WaitAsync(Wait).ConfigureAwait(false))
        {
            Expect.That(
                (int)timedOutResp.StatusCode == 503,
                $"expected 503, got {(int)timedOutResp.StatusCode}"
            );
            var body = await timedOutResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var reason = ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var problem);
            Expect.That(
                reason == WireReason.None
                    && problem is not null
                    && problem.Status == 503
                    && problem.Title == "unavailable",
                $"unexpected timeout problem: {reason} {problem?.Title}"
            );
        }

        gateControl.GetProperty("PingEntered")!.SetValue(null, null);
        gateControl.GetProperty("PingRelease")!.SetValue(null, null);

        // 5. Infinite RequestTimeout override on /api/watch disables host 10s default timeout.
        var watchEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var watchRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        gateControl.GetProperty("WatchEntered")!.SetValue(null, watchEntered);
        gateControl.GetProperty("WatchRelease")!.SetValue(null, watchRelease);

        var watchTask = PostJsonForFramesAsync(client, "/api/watch", """{"tag":"streamed"}""");
        await watchEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromMinutes(5));
        Expect.That(!watchTask.IsCompleted, "watch with infinite timeout must not cancel");
        watchRelease.TrySetResult();
        using (var watchResp = await watchTask.WaitAsync(Wait).ConfigureAwait(false))
        {
            Expect.That(
                watchResp.StatusCode == HttpStatusCode.OK,
                $"watch status {watchResp.StatusCode}"
            );
            var bytes = await watchResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var frames = ReadAllFrames(bytes);
            Expect.That(
                frames.Count == 2
                    && frames[0].Type == FrameType.Message
                    && Encoding.UTF8.GetString(frames[0].Payload.Span) == """{"message":"streamed"}"""
                    && frames[1].Type == FrameType.End,
                $"watch frames count {frames.Count}"
            );
        }
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client,
        string path,
        string json
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer user-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        request.Content = content;
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> PostJsonForFramesAsync(
        HttpClient client,
        string path,
        string json
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer user-token");
        request.Headers.TryAddWithoutValidation(
            "Accept",
            "application/vnd.opentransport.json-frames"
        );
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        request.Content = content;
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> PostFramesAsync(
        HttpClient client,
        string path,
        byte[] body
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer user-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.opentransport.json-frames"
        );
        request.Content = content;
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static byte[] BuildFrames(byte[] payload, int count)
    {
        var writer = new ArrayBufferWriter<byte>();
        for (var i = 0; i < count; i++)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, payload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
    }

    private static List<SessionFrame> ReadAllFrames(byte[] bytes)
    {
        var frames = new List<SessionFrame>();
        var offset = 0;
        while (offset < bytes.Length)
        {
            var reason = FrameCodec.TryRead(
                bytes.AsSpan(offset),
                SessionTransportKind.WebSocket,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(reason == FrameReason.None && frame is not null, "frame reason " + reason);
            frames.Add(frame!);
            offset += consumed;
        }

        return frames;
    }

    [Test]
    public void RestOnlyAndMixedServices_ExposeOrdinalOperationKeysAndConstants()
    {
        // 1. REST-only service: no *Catalog.g.cs; *Rest.g.cs exposes Op_* and immutable ordinal OperationKeys.
        const string restOnlySource = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("alpha", "api", "alpha/.well-known/ot", Roles = ["User"])]
            public sealed class AlphaService { }

            [OpenTransportEndpoint(typeof(AlphaService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }

            [OpenTransportEndpoint(typeof(AlphaService), "Status", "status", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class StatusEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "up" });
            }
            """;

        var restOnlyRun = ServerHarness.GenerateCatalog(restOnlySource);
        Expect.That(
            restOnlyRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", restOnlyRun.GeneratorDiagnostics)
        );
        Expect.That(
            restOnlyRun.CompileProblems.Count == 0,
            string.Join("\n", restOnlyRun.CompileProblems)
        );
        Expect.That(
            !restOnlyRun.Files.ContainsKey("AlphaCatalog.g.cs"),
            "REST-only service must not emit AlphaCatalog.g.cs"
        );
        Expect.That(
            restOnlyRun.Files.ContainsKey("AlphaRest.g.cs"),
            "REST-only service must emit AlphaRest.g.cs"
        );

        var restOnlyAssembly = restOnlyRun.Load();
        var alphaRest = restOnlyAssembly.GetType("Demo.AlphaRest")!;
        var opPing = (string)alphaRest.GetField("Op_Ping")!.GetRawConstantValue()!;
        var opStatus = (string)alphaRest.GetField("Op_Status")!.GetRawConstantValue()!;
        Expect.That(opPing == "api/ping", $"Op_Ping was {opPing}");
        Expect.That(opStatus == "api/status", $"Op_Status was {opStatus}");

        var alphaKeys = (IReadOnlySet<string>)
            alphaRest.GetProperty("OperationKeys")!.GetValue(null)!;
        Expect.That(
            alphaKeys is not HashSet<string>,
            "OperationKeys must not expose mutable HashSet"
        );
        Expect.That(alphaKeys.Count == 2, $"expected 2 REST keys, got {alphaKeys.Count}");
        Expect.That(alphaKeys.Contains(opPing), "contains Op_Ping");
        Expect.That(alphaKeys.Contains(opStatus), "contains Op_Status");
        Expect.That(!alphaKeys.Contains("API/PING"), "ordinal comparison");

        // Constants work directly as RestHostOptions.OperationOptions keys.
        var hostOptions = new RestHostOptions(["https://app.example"], new AllowUserValidator())
        {
            OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
            {
                [opPing] = new() { MessageLimit = 1024 },
            },
        };
        Expect.That(
            hostOptions.OperationOptions[opPing].MessageLimit == 1024,
            "Op_Ping usable as OperationOptions key"
        );

        // 2. Mixed service: Rest.Op_* matches Catalog.Op_* and excludes session-only operations.
        const string mixedSource = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("beta", "api", "beta/.well-known/ot", Roles = ["User"])]
            public sealed class BetaService { }

            [OpenTransportEndpoint(typeof(BetaService), "Both", "both", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class BothEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "both" });
            }

            [OpenTransportEndpoint(typeof(BetaService), "SessionOnly", "session-only", Transports = OpenTransportTransports.Session)]
            public sealed class SessionOnlyEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "session" });
            }
            """;

        var mixedRun = ServerHarness.GenerateCatalog(mixedSource);
        Expect.That(
            mixedRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", mixedRun.GeneratorDiagnostics)
        );
        Expect.That(
            mixedRun.CompileProblems.Count == 0,
            string.Join("\n", mixedRun.CompileProblems)
        );
        var mixedAssembly = mixedRun.Load();
        var betaRest = mixedAssembly.GetType("Demo.BetaRest")!;
        var betaCatalog = mixedAssembly.GetType("Demo.BetaCatalog")!;
        var restBoth = (string)betaRest.GetField("Op_Both")!.GetRawConstantValue()!;
        var catalogBoth = (string)betaCatalog.GetField("Op_Both")!.GetRawConstantValue()!;
        Expect.That(restBoth == catalogBoth, $"Op_Both mismatch: {restBoth} vs {catalogBoth}");
        var betaKeys = (IReadOnlySet<string>)
            betaRest.GetProperty("OperationKeys")!.GetValue(null)!;
        Expect.That(
            betaKeys.Count == 1
                && betaKeys.Contains(restBoth)
                && !betaKeys.Contains("api/session-only"),
            "mixed OperationKeys must include only REST operations"
        );

        // 3. Zero-REST-operation service emits empty OperationKeys.
        const string zeroRestSource = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("gamma", "api", "gamma/.well-known/ot", Roles = ["User"])]
            public sealed class GammaService { }

            [OpenTransportEndpoint(typeof(GammaService), "OnlySession", "only-session", Transports = OpenTransportTransports.Session)]
            public sealed class OnlySessionEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "s" });
            }
            """;

        var zeroRun = ServerHarness.GenerateCatalog(zeroRestSource);
        Expect.That(
            zeroRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", zeroRun.GeneratorDiagnostics)
        );
        Expect.That(zeroRun.CompileProblems.Count == 0, string.Join("\n", zeroRun.CompileProblems));
        var zeroAssembly = zeroRun.Load();
        var gammaKeys = (IReadOnlySet<string>)
            zeroAssembly.GetType("Demo.GammaRest")!.GetProperty("OperationKeys")!.GetValue(null)!;
        Expect.That(gammaKeys.Count == 0, $"expected 0 REST keys, got {gammaKeys.Count}");
    }

    private sealed record ServiceTag(string Value);

    private sealed record HostTag(string Value);

    private sealed record OpTag(string Value);

    private sealed class AllowUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            if (!string.Equals(token, "user-token", StringComparison.Ordinal))
            {
                return new ValueTask<CredentialValidation>(CredentialValidation.Refused);
            }

            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal("u1", "https://issuer.example", ["User"], now),
                    now.AddMinutes(5)
                )
            );
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _utcNow.UtcTicks;
            }
        }

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new ManualTimer(this, callback, state);
            try
            {
                timer.Change(dueTime, period);
                lock (_gate)
                {
                    _timers.Add(timer);
                }

                return timer;
            }
            catch
            {
                timer.Dispose();
                throw;
            }
        }

        internal void Advance(TimeSpan delta)
        {
            var fire = new List<(TimerCallback Callback, object? State)>();
            lock (_gate)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_utcNow, fire);
                }
            }

            foreach (var (callback, state) in fire)
            {
                callback(state);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider provider,
            TimerCallback callback,
            object? state
        ) : ITimer
        {
            private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(
                uint.MaxValue - 1
            );
            private DateTimeOffset? _due;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (provider._gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    if (
                        dueTime != Timeout.InfiniteTimeSpan
                        && (dueTime < TimeSpan.Zero || dueTime > LongestWait)
                    )
                    {
                        throw new ArgumentOutOfRangeException(nameof(dueTime));
                    }

                    _period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _due = null;
                        return true;
                    }

                    _due =
                        provider._utcNow
                        + TimeSpan.FromTicks(
                            dueTime.Ticks
                                / TimeSpan.TicksPerMillisecond
                                * TimeSpan.TicksPerMillisecond
                        );
                    return true;
                }
            }

            internal void CollectDue(
                DateTimeOffset now,
                List<(TimerCallback Callback, object? State)> fire
            )
            {
                if (_disposed || _due is not { } due || due > now)
                {
                    return;
                }

                fire.Add((callback, state));
                _due =
                    _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                        ? null
                        : now + _period;
            }

            public void Dispose()
            {
                lock (provider._gate)
                {
                    _disposed = true;
                    _due = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
