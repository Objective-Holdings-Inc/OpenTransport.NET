using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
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

internal sealed class IncrementalClientStreamTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Test]
    [Arguments(SessionTransportKind.WebSocket)]
    [Arguments(SessionTransportKind.WebTransport)]
    public async Task SessionClientStreamOver16MiBSucceedsWithoutTrippingByteBudget(
        SessionTransportKind transport
    )
    {
        const string source = """
            namespace Demo;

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
                public required long TotalBytes { get; init; }

                [DataMember]
                public required int Chunks { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                [OpenTransportOperation("Upload", "upload", Transports = OpenTransportTransports.Session, Problems = [400, 413])]
                public async ValueTask<UploadSummary> UploadAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    long total = 0;
                    var count = 0;
                    await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        total += chunk.Data.Length;
                        count++;
                    }

                    return new UploadSummary { TotalBytes = total, Chunks = count };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "UploadSingle", "upload-single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 413])]
            public sealed class UploadSingleEndpoint
            {
                public async ValueTask<UploadSummary> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    long total = 0;
                    var count = 0;
                    await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        total += chunk.Data.Length;
                        count++;
                    }

                    return new UploadSummary { TotalBytes = total, Chunks = count };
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
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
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

        // 18 x 1 MiB = 18 MiB > 16 MiB SessionLimits.SessionBufferedBytes.
        const int chunkCount = 18;
        const int chunkBytes = 1024 * 1024;
        var payload = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('a', chunkBytes) + "\"}");
        var expectedTotal = (long)chunkCount * chunkBytes;

        foreach (var path in new[] { "api/desk/upload", "api/upload-single" })
        {
            var stream = await client
                .OpenCallAsync(new Open(path, []), CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            for (var i = 0; i < chunkCount; i++)
            {
                await WriteMessageAsync(stream, payload).WaitAsync(Wait).ConfigureAwait(false);
            }

            await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);

            var reply = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                reply.Type == FrameType.Message,
                $"{path}: expected Message, got {reply.Type}"
            );
            var text = Encoding.UTF8.GetString(reply.Payload.Span);
            Expect.That(
                text.Contains($"\"totalBytes\":{expectedTotal}", StringComparison.Ordinal)
                    && text.Contains($"\"chunks\":{chunkCount}", StringComparison.Ordinal),
                $"{path}: unexpected summary {text}"
            );
            var end = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(end.Type == FrameType.End, $"{path}: expected End, got {end.Type}");
        }

        Expect.That(server.CloseCode is null, $"session closed unexpectedly: {server.CloseCode}");
    }

    // OT-SES-266, scenario ws-lost-client-connection-gives-the-handler-the-received-items.
    [Test]
    public async Task OtSes266_AHandlerEnumeratesWhatHadArrivedWithItsCancelledToken()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Seen { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static readonly System.Threading.SemaphoreSlim Entered = new(0);
                public static readonly System.Threading.Tasks.TaskCompletionSource<string> Outcome = new();

                [OpenTransportOperation("Upload", "upload", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<Ack> UploadAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var ended = new System.Threading.Tasks.TaskCompletionSource();
                    using var registration = cancellationToken.Register(() => ended.TrySetResult());
                    Entered.Release();
                    await ended.Task.ConfigureAwait(false);
                    var count = 0;
                    var outcome = "completed";
                    try
                    {
                        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        outcome = "failed";
                    }

                    Outcome.TrySetResult(count + " " + outcome);
                    return new Ack { Seen = count };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var assembly = run.Load();
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(false);
        var catalog = CreateCatalog(assembly);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var handlerScope = CreateScopeFactoryDelegate(assembly)(provider);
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

        var stream = await client
            .OpenCallAsync(new Open("api/desk/upload", []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var payload = Encoding.UTF8.GetBytes("{\"data\":\"a\"}");
        for (var i = 0; i < 2; i++)
        {
            await WriteMessageAsync(stream, payload).WaitAsync(Wait).ConfigureAwait(false);
        }

        var hub = assembly.GetType("Demo.DeskHub")!;
        var entered = (SemaphoreSlim)
            hub.GetField("Entered", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var outcome =
            (TaskCompletionSource<string>)
                hub.GetField("Outcome", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        await entered.WaitAsync(Wait).ConfigureAwait(false);
        ((ILostConnection)pair.Client).LoseConnection();

        var seen = await outcome.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(seen == "2 failed", $"the handler saw {seen}");
    }

    // OT-SES-266: a revocation while a request or an item is being validated gives the handler neither.
    [Test]
    [Arguments("api/desk/get")]
    [Arguments("api/desk/upload")]
    public async Task OtSes266_ARevocationDuringValidationGivesTheHandlerNothing(string operation)
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Seen { get; init; }
            }

            public sealed class HeldValidator : IRequestValidator<Chunk>
            {
                public static readonly System.Threading.Tasks.TaskCompletionSource Entered = new();
                public static readonly System.Threading.Tasks.TaskCompletionSource Release = new();

                public async ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                )
                {
                    Entered.TrySetResult();
                    await Release.Task.ConfigureAwait(false);
                    return null;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static int Given;

                [OpenTransportOperation("Get", "get", Transports = OpenTransportTransports.Session, Problems = [400])]
                public ValueTask<Ack> GetAsync(Chunk request, CancellationToken cancellationToken)
                {
                    System.Threading.Interlocked.Increment(ref Given);
                    return new(new Ack { Seen = 1 });
                }

                [OpenTransportOperation("Upload", "upload", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<Ack> UploadAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        System.Threading.Interlocked.Increment(ref Given);
                    }

                    return new Ack { Seen = 0 };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var assembly = run.Load();
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        var validator = assembly.GetType("Demo.HeldValidator")!;
        services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.Chunk")!),
            validator
        );
        var provider = services.BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(false);
        var catalog = CreateCatalog(assembly);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var handlerScope = CreateScopeFactoryDelegate(assembly)(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var handler = new SignallingHandler(handlerScope.Handler!);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handler,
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

        var stream = await client
            .OpenCallAsync(new Open(operation, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(stream, Encoding.UTF8.GetBytes("{\"data\":\"a\"}"))
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);

        var entered = (TaskCompletionSource)
            validator
                .GetField("Entered", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        var release = (TaskCompletionSource)
            validator
                .GetField("Release", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await server
            .RevokeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        release.TrySetResult();
        await handler.Done.Task.WaitAsync(Wait).ConfigureAwait(false);

        var given = (int)
            assembly
                .GetType("Demo.DeskHub")!
                .GetField("Given", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        Expect.That(given == 0, $"the handler was given {given} after the revocation");
    }

    private sealed class SignallingHandler(IOperationHandler inner) : IOperationHandler
    {
        internal TaskCompletionSource Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await inner.HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Done.TrySetResult();
            }
        }
    }

    [Test]
    public async Task SessionClientStreamEarlyExitAndFaultReleaseRetainedBytes()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Seen { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static readonly System.Threading.SemaphoreSlim EarlyExitEntered = new(0);
                public static readonly System.Threading.SemaphoreSlim ZeroReadEntered = new(0);

                [OpenTransportOperation("EarlyExit", "early-exit", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<Ack> EarlyExitAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        EarlyExitEntered.Release();
                        return new Ack { Seen = 1 };
                    }

                    return new Ack { Seen = 0 };
                }

                [OpenTransportOperation("ZeroRead", "zero-read", Transports = OpenTransportTransports.Session, Problems = [400])]
                public ValueTask<Ack> ZeroReadAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    _ = chunks;
                    _ = cancellationToken;
                    ZeroReadEntered.Release();
                    return new(new Ack { Seen = 0 });
                }

                [OpenTransportOperation("FaultAfterFirst", "fault-after-first", Transports = OpenTransportTransports.Session, Problems = [409])]
                public async ValueTask<Ack> FaultAfterFirstAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        throw new ProblemException(
                            new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
                        );
                    }

                    return new Ack { Seen = 0 };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "EarlyExitSingle", "early-exit-single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class EarlyExitSingleEndpoint
            {
                public static readonly System.Threading.SemaphoreSlim Entered = new(0);

                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        Entered.Release();
                        return new Ack { Seen = 1 };
                    }

                    return new Ack { Seen = 0 };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "ZeroReadSingle", "zero-read-single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class ZeroReadSingleEndpoint
            {
                public static readonly System.Threading.SemaphoreSlim Entered = new(0);

                public ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    _ = chunks;
                    _ = cancellationToken;
                    Entered.Release();
                    return new(new Ack { Seen = 0 });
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
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var handlerScope = scopeFactory(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        // Tight 512 KiB session budget; 8 x 128 KiB = 1 MiB would trip it if retained bytes leaked.
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions { SessionBufferBytes = 512 * 1024 },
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

        var chunkPayload = Encoding.UTF8.GetBytes(
            "{\"data\":\"" + new string('b', 128 * 1024) + "\"}"
        );
        var badPayload = Encoding.UTF8.GetBytes("{\"data\":123}");
        var hubType = assembly.GetType("Demo.DeskHub")!;
        var earlyExitEntered = (SemaphoreSlim)
            hubType
                .GetField("EarlyExitEntered", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        var zeroReadEntered = (SemaphoreSlim)
            hubType
                .GetField("ZeroReadEntered", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        var singleEarlyExitEntered = (SemaphoreSlim)
            assembly
                .GetType("Demo.EarlyExitSingleEndpoint")!
                .GetField("Entered", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        var singleZeroReadEntered = (SemaphoreSlim)
            assembly
                .GetType("Demo.ZeroReadSingleEndpoint")!
                .GetField("Entered", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;

        // OT-SES-321 behavioral proof: early-exit and zero-read handlers on BOTH hub and
        // single-endpoint must not send a success response before client END and must judge
        // remaining frames (bad frame -> 400 Problem, never Message).
        await AssertEarlyExitJudgesBadRemainingFrameAsync(
                client,
                "api/desk/early-exit",
                earlyExitEntered,
                chunkPayload,
                badPayload,
                readFirstItem: true
            )
            .ConfigureAwait(false);
        await AssertEarlyExitJudgesBadRemainingFrameAsync(
                client,
                "api/desk/zero-read",
                zeroReadEntered,
                chunkPayload,
                badPayload,
                readFirstItem: false
            )
            .ConfigureAwait(false);
        await AssertEarlyExitJudgesBadRemainingFrameAsync(
                client,
                "api/early-exit-single",
                singleEarlyExitEntered,
                chunkPayload,
                badPayload,
                readFirstItem: true
            )
            .ConfigureAwait(false);
        await AssertEarlyExitJudgesBadRemainingFrameAsync(
                client,
                "api/zero-read-single",
                singleZeroReadEntered,
                chunkPayload,
                badPayload,
                readFirstItem: false
            )
            .ConfigureAwait(false);

        for (var i = 0; i < 8; i++)
        {
            var stream = await client
                .OpenCallAsync(new Open("api/desk/early-exit", []), CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            await WriteMessageAsync(stream, chunkPayload).WaitAsync(Wait).ConfigureAwait(false);
            await earlyExitEntered.WaitAsync(Wait).ConfigureAwait(false);
            await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            var reply = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(reply.Type == FrameType.Message, $"early-exit #{i}: got {reply.Type}");
            var end = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(end.Type == FrameType.End, $"early-exit #{i} end: got {end.Type}");
        }

        for (var i = 0; i < 8; i++)
        {
            var stream = await client
                .OpenCallAsync(new Open("api/desk/fault-after-first", []), CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            await WriteMessageAsync(stream, chunkPayload).WaitAsync(Wait).ConfigureAwait(false);
            var reply = await ReadFrameAsync(stream, client.Transport)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(reply.Type == FrameType.Problem, $"fault #{i}: got {reply.Type}");
            var reason = ProtocolCodec.ReadProblem(
                client.Codec,
                reply.Payload.Span,
                out var problem
            );
            Expect.That(
                reason == WireReason.None && problem is { Status: 409 },
                $"fault #{i} problem"
            );
        }

        Expect.That(server.CloseCode is null, $"session closed unexpectedly: {server.CloseCode}");
    }

    [Test]
    public async Task GeneratedRestClientStreamStreamsOver4MiBAndValidatesIncrementally()
    {
        const string source = """
            namespace Demo;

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
                public required long TotalBytes { get; init; }

                [DataMember]
                public required int Chunks { get; init; }
            }

            public sealed class ChunkValidator : IRequestValidator<Chunk>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) =>
                    new(
                        request.Data == "bad"
                            ? new ProblemError[] { new("bad chunk", "/data") }
                            : null
                    );
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 413, 422])]
            public sealed class UploadEndpoint
            {
                public async ValueTask<UploadSummary> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    long total = 0;
                    var count = 0;
                    await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        total += chunk.Data.Length;
                        count++;
                    }

                    return new UploadSummary { TotalBytes = total, Chunks = count };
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
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        var chunkType = assembly.GetType("Demo.Chunk")!;
        var validatorType = assembly.GetType("Demo.ChunkValidator")!;
        builder.Services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(chunkType),
            validatorType
        );

        var app = builder.Build();
        try
        {
            var options = RestHost.Start(
                new RestHostOptions(["https://app.example"], new AllowUserValidator())
            );
            var restType = assembly.GetType("Demo.DemoRest")!;
            restType
                .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [app, options, false]);
            await app.StartAsync().ConfigureAwait(false);
            using var http = app.GetTestClient();

            // 1. >4 MiB framed stream (5 x 1 MiB) succeeds.
            const int chunkCount = 5;
            const int chunkBytes = 1024 * 1024;
            var oneChunk = Encoding.UTF8.GetBytes(
                "{\"data\":\"" + new string('x', chunkBytes) + "\"}"
            );
            var largeBody = BuildFrames(oneChunk, chunkCount);
            using var okResponse = await PostFramesAsync(http, "/api/upload", largeBody)
                .ConfigureAwait(false);
            Expect.That(
                (int)okResponse.StatusCode == 200,
                $"expected 200, got {(int)okResponse.StatusCode}"
            );
            var okText = await okResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(
                okText.Contains(
                    $"\"totalBytes\":{(long)chunkCount * chunkBytes}",
                    StringComparison.Ordinal
                ) && okText.Contains($"\"chunks\":{chunkCount}", StringComparison.Ordinal),
                $"unexpected response {okText}"
            );

            // 2. Incremental validation rejects bad chunk with 422 validation.
            var badBody = BuildFrames(
                Encoding.UTF8.GetBytes("{\"data\":\"ok\"}"),
                Encoding.UTF8.GetBytes("{\"data\":\"bad\"}")
            );
            using var invalidResponse = await PostFramesAsync(http, "/api/upload", badBody)
                .ConfigureAwait(false);
            Expect.That(
                (int)invalidResponse.StatusCode == 422,
                $"expected 422, got {(int)invalidResponse.StatusCode}"
            );
            var invalidBytes = await invalidResponse
                .Content.ReadAsByteArrayAsync()
                .ConfigureAwait(false);
            var invalidReason = ProtocolCodec.ReadProblem(
                SessionCodecKind.Json,
                invalidBytes,
                out var invalidProblem
            );
            Expect.That(
                invalidReason == WireReason.None
                    && invalidProblem is { Status: 422, Title: "validation" },
                "expected 422 validation problem"
            );
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task GeneratedRestClientStreamEarlyExitJudgesRemainingFrames()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Seen { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Early", "early", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 413])]
            public sealed class EarlyEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        return new Ack { Seen = 1 };
                    }

                    return new Ack { Seen = 0 };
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
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);

        var app = builder.Build();
        try
        {
            var options = RestHost.Start(
                new RestHostOptions(
                    ["https://app.example"],
                    new AllowUserValidator(),
                    messageLimit: 256,
                    clientStreamLimit: 4096
                )
            );
            var restType = assembly.GetType("Demo.DemoRest")!;
            restType
                .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [app, options, false]);
            await app.StartAsync().ConfigureAwait(false);
            using var http = app.GetTestClient();

            var okItem = Encoding.UTF8.GetBytes("{\"data\":\"ok\"}");

            // (a) Trailing garbage after END -> 400 invalid-data.
            var withGarbage = new ArrayBufferWriter<byte>();
            FrameCodec.Write(withGarbage, new SessionFrame(FrameType.Message, okItem));
            FrameCodec.Write(withGarbage, SessionFrame.End);
            withGarbage.Write<byte>([0xAA, 0xBB]);
            using var garbageResp = await PostFramesAsync(
                    http,
                    "/api/early",
                    withGarbage.WrittenMemory.ToArray()
                )
                .ConfigureAwait(false);
            Expect.That(
                (int)garbageResp.StatusCode == 400,
                $"trailing garbage: got {(int)garbageResp.StatusCode}"
            );

            // (b) Oversized frame after item 1 -> 413 payload-too-large.
            var oversizedItem = Encoding.UTF8.GetBytes(
                "{\"data\":\"" + new string('x', 300) + "\"}"
            );
            var withOversized = BuildFrames(okItem, oversizedItem);
            using var oversizedResp = await PostFramesAsync(http, "/api/early", withOversized)
                .ConfigureAwait(false);
            Expect.That(
                (int)oversizedResp.StatusCode == 413,
                $"oversized frame: got {(int)oversizedResp.StatusCode}"
            );

            // (c) Missing END -> 400 invalid-data.
            var missingEnd = new ArrayBufferWriter<byte>();
            FrameCodec.Write(missingEnd, new SessionFrame(FrameType.Message, okItem));
            using var missingEndResp = await PostFramesAsync(
                    http,
                    "/api/early",
                    missingEnd.WrittenMemory.ToArray()
                )
                .ConfigureAwait(false);
            Expect.That(
                (int)missingEndResp.StatusCode == 400,
                $"missing END: got {(int)missingEndResp.StatusCode}"
            );

            // (d) Valid END -> 200.
            var validBody = BuildFrames(okItem);
            using var okResp = await PostFramesAsync(http, "/api/early", validBody)
                .ConfigureAwait(false);
            Expect.That((int)okResp.StatusCode == 200, $"valid END: got {(int)okResp.StatusCode}");
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionClientStreamReleasesRetainedBudgetWhileHandlerHoldsCallOpen()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Count { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static readonly System.Threading.Tasks.TaskCompletionSource FirstItemRead = new(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                );
                public static readonly System.Threading.Tasks.TaskCompletionSource ReleaseFirstCall = new(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                );

                [OpenTransportOperation("Hold", "hold", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> HoldAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        count++;
                        if (count == 1)
                        {
                            FirstItemRead.TrySetResult();
                            await ReleaseFirstCall.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return new Ack { Count = count };
                }

                [OpenTransportOperation("Fast", "fast", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> FastAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        count++;
                    }

                    return new Ack { Count = count };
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
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        try
        {
            var catalog = CreateCatalog(assembly);
            var scopeFactory = CreateScopeFactoryDelegate(assembly);
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var handlerScope = scopeFactory(provider);
            try
            {
                // Budget is 256 KiB; two 192 KiB messages (384 KiB) only fit if call 1 released its charge.
                var server = new SessionServer(
                    pair.Server,
                    new OpenTransport.Session.SessionOptions { SessionBufferBytes = 256 * 1024 },
                    new AllowUserValidator(),
                    catalog,
                    handlerScope.Handler,
                    handlerScope.RecordHubs
                );
                try
                {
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
                    try
                    {
                        await client
                            .HandshakeAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);

                        var hubType = assembly.GetType("Demo.DeskHub")!;
                        var firstItemRead = (TaskCompletionSource)
                            hubType
                                .GetField(
                                    "FirstItemRead",
                                    BindingFlags.Public | BindingFlags.Static
                                )!
                                .GetValue(null)!;
                        var releaseFirstCall = (TaskCompletionSource)
                            hubType
                                .GetField(
                                    "ReleaseFirstCall",
                                    BindingFlags.Public | BindingFlags.Static
                                )!
                                .GetValue(null)!;

                        var payload = Encoding.UTF8.GetBytes(
                            "{\"data\":\"" + new string('c', 192 * 1024) + "\"}"
                        );

                        // Call 1 reads its 192 KiB message and blocks idle inside the handler.
                        var call1 = await client
                            .OpenCallAsync(new Open("api/desk/hold", []), CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(call1, payload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await firstItemRead.Task.WaitAsync(Wait).ConfigureAwait(false);

                        // Call 2 sends 192 KiB while call 1 is still open and holding.
                        var call2 = await client
                            .OpenCallAsync(new Open("api/desk/fast", []), CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(call2, payload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteEndAsync(call2).WaitAsync(Wait).ConfigureAwait(false);

                        var call2Reply = await ReadFrameAsync(call2, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            call2Reply.Type == FrameType.Message,
                            $"call 2 expected Message, got {call2Reply.Type}"
                        );
                        var call2End = await ReadFrameAsync(call2, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            call2End.Type == FrameType.End,
                            $"call 2 expected End, got {call2End.Type}"
                        );

                        // Release call 1 and finish it cleanly.
                        releaseFirstCall.TrySetResult();
                        await WriteEndAsync(call1).WaitAsync(Wait).ConfigureAwait(false);
                        var call1Reply = await ReadFrameAsync(call1, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            call1Reply.Type == FrameType.Message,
                            $"call 1 expected Message, got {call1Reply.Type}"
                        );
                        var call1End = await ReadFrameAsync(call1, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            call1End.Type == FrameType.End,
                            $"call 1 expected End, got {call1End.Type}"
                        );
                        Expect.That(
                            server.CloseCode is null,
                            $"session closed unexpectedly: {server.CloseCode}"
                        );
                    }
                    finally
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await handlerScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionStreamFaultsAbortHandlerAndPreventCommit()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Count { get; init; }
            }

            public sealed class ThrowingChunkValidator : IRequestValidator<Chunk>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                )
                {
                    if (request.Data == "throw")
                    {
                        throw new System.InvalidOperationException("validator boom");
                    }

                    return new((IReadOnlyList<ProblemError>?)null);
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static int ClientStreamCommits;
                public static int DuplexCommits;
                public static System.Threading.SemaphoreSlim StreamExited = new(0);

                [OpenTransportOperation("Commit", "commit", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<Ack> CommitAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                        }

                        System.Threading.Interlocked.Increment(ref ClientStreamCommits);
                        return new Ack { Count = count };
                    }
                    finally
                    {
                        StreamExited.Release();
                    }
                }

                [OpenTransportOperation("Swallow", "swallow", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<Ack> SwallowAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                        }
                    }
                    catch (System.Exception)
                    {
                        // Deliberately swallow to prove the dispatcher still never sends 200/success.
                    }

                    return new Ack { Count = count };
                }

                [OpenTransportOperation("DuplexCommit", "duplex-commit", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async IAsyncEnumerable<Ack> DuplexCommitAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                            yield return new Ack { Count = count };
                        }

                        System.Threading.Interlocked.Increment(ref DuplexCommits);
                    }
                    finally
                    {
                        StreamExited.Release();
                    }
                }

                [OpenTransportOperation("DuplexSwallow", "duplex-swallow", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async IAsyncEnumerable<Ack> DuplexSwallowAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    var enumerator = chunks.GetAsyncEnumerator(cancellationToken);
                    try
                    {
                        while (true)
                        {
                            bool moved;
                            try
                            {
                                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (System.Exception)
                            {
                                // Deliberately swallow to prove the dispatcher still never sends END.
                                yield break;
                            }

                            if (!moved)
                            {
                                break;
                            }

                            count++;
                            yield return new Ack { Count = count };
                        }
                    }
                    finally
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "CommitSingle", "commit-single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class CommitSingleEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                        }

                        System.Threading.Interlocked.Increment(ref DeskHub.ClientStreamCommits);
                        return new Ack { Count = count };
                    }
                    finally
                    {
                        DeskHub.StreamExited.Release();
                    }
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "SwallowSingle", "swallow-single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class SwallowSingleEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                        }
                    }
                    catch (System.Exception)
                    {
                        // Deliberately swallow to prove the dispatcher still never sends 200/success.
                    }

                    return new Ack { Count = count };
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "DuplexCommitSingle", "duplex-commit-single", Transports = OpenTransportTransports.Session, Problems = [400])]
            public sealed class DuplexCommitSingleEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            count++;
                            yield return new Ack { Count = count };
                        }

                        System.Threading.Interlocked.Increment(ref DeskHub.DuplexCommits);
                    }
                    finally
                    {
                        DeskHub.StreamExited.Release();
                    }
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "DuplexSwallowSingle", "duplex-swallow-single", Transports = OpenTransportTransports.Session, Problems = [400])]
            public sealed class DuplexSwallowSingleEndpoint
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    var enumerator = chunks.GetAsyncEnumerator(cancellationToken);
                    try
                    {
                        while (true)
                        {
                            bool moved;
                            try
                            {
                                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (System.Exception)
                            {
                                yield break;
                            }

                            if (!moved)
                            {
                                break;
                            }

                            count++;
                            yield return new Ack { Count = count };
                        }
                    }
                    finally
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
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
        InvokeAddDemo(assembly, services);
        var chunkType = assembly.GetType("Demo.Chunk")!;
        var validatorType = assembly.GetType("Demo.ThrowingChunkValidator")!;
        services.AddScoped(typeof(IRequestValidator<>).MakeGenericType(chunkType), validatorType);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        try
        {
            var catalog = CreateCatalog(assembly);
            var scopeFactory = CreateScopeFactoryDelegate(assembly);
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var handlerScope = scopeFactory(provider);
            try
            {
                var server = new SessionServer(
                    pair.Server,
                    new OpenTransport.Session.SessionOptions(),
                    new AllowUserValidator(),
                    catalog,
                    handlerScope.Handler,
                    handlerScope.RecordHubs
                );
                try
                {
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
                    try
                    {
                        await client
                            .HandshakeAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);

                        var hubType = assembly.GetType("Demo.DeskHub")!;
                        var commitsField = hubType.GetField(
                            "ClientStreamCommits",
                            BindingFlags.Public | BindingFlags.Static
                        )!;
                        var duplexCommitsField = hubType.GetField(
                            "DuplexCommits",
                            BindingFlags.Public | BindingFlags.Static
                        )!;
                        var streamExited = (SemaphoreSlim)
                            hubType
                                .GetField(
                                    "StreamExited",
                                    BindingFlags.Public | BindingFlags.Static
                                )!
                                .GetValue(null)!;

                        var okPayload = Encoding.UTF8.GetBytes("{\"data\":\"ok\"}");
                        var badPayload = Encoding.UTF8.GetBytes("{\"data\":123}");
                        var throwPayload = Encoding.UTF8.GetBytes("{\"data\":\"throw\"}");

                        await AssertStreamFaultSuiteAsync(
                                client,
                                "hub",
                                "api/desk/commit",
                                "api/desk/swallow",
                                "api/desk/duplex-commit",
                                "api/desk/duplex-swallow",
                                okPayload,
                                badPayload,
                                throwPayload,
                                commitsField,
                                duplexCommitsField,
                                streamExited
                            )
                            .ConfigureAwait(false);

                        await AssertStreamFaultSuiteAsync(
                                client,
                                "single",
                                "api/commit-single",
                                "api/swallow-single",
                                "api/duplex-commit-single",
                                "api/duplex-swallow-single",
                                okPayload,
                                badPayload,
                                throwPayload,
                                commitsField,
                                duplexCommitsField,
                                streamExited
                            )
                            .ConfigureAwait(false);

                        Expect.That(
                            server.CloseCode is null,
                            $"session closed unexpectedly: {server.CloseCode}"
                        );
                    }
                    finally
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await handlerScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionAndRestHandlerOwnCancellationDoesNotPreventFaultOrValidation()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Count { get; init; }
            }

            public sealed class CancelOwnTokenValidator : IRequestValidator<Chunk>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                )
                {
                    if (request.Data == "bad-validate")
                    {
                        DeskHub.CurrentOwnCts?.Cancel();
                        cancellationToken.ThrowIfCancellationRequested();
                        return new(new ProblemError[] { new("bad chunk", "/data") });
                    }

                    return new((IReadOnlyList<ProblemError>?)null);
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static System.Threading.CancellationTokenSource? CurrentOwnCts;
                public static readonly System.Threading.SemaphoreSlim FirstItemSeen = new(0);

                [OpenTransportOperation("ClientStream", "client-stream", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
                public async ValueTask<Ack> ClientAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    _ = cancellationToken;
                    using var ownCts = new System.Threading.CancellationTokenSource();
                    System.Threading.Volatile.Write(ref CurrentOwnCts, ownCts);
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(ownCts.Token).ConfigureAwait(false))
                        {
                            count++;
                            if (count == 1)
                            {
                                FirstItemSeen.Release();
                            }
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        // Swallow own-token cancellation to prove dispatcher still wrote fault/reset.
                    }
                    finally
                    {
                        System.Threading.Interlocked.CompareExchange(ref CurrentOwnCts, null, ownCts);
                    }

                    return new Ack { Count = count };
                }

                [OpenTransportOperation("Duplex", "duplex", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
                public async IAsyncEnumerable<Ack> DuplexAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    _ = cancellationToken;
                    using var ownCts = new System.Threading.CancellationTokenSource();
                    System.Threading.Volatile.Write(ref CurrentOwnCts, ownCts);
                    var count = 0;
                    var enumerator = chunks.GetAsyncEnumerator(ownCts.Token);
                    try
                    {
                        while (true)
                        {
                            bool moved;
                            try
                            {
                                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (System.OperationCanceledException)
                            {
                                yield break;
                            }

                            if (!moved)
                            {
                                break;
                            }

                            count++;
                            yield return new Ack { Count = count };
                        }
                    }
                    finally
                    {
                        System.Threading.Interlocked.CompareExchange(ref CurrentOwnCts, null, ownCts);
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "RestUpload", "rest-upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class RestUploadEndpoint
            {
                public async ValueTask<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    _ = cancellationToken;
                    using var ownCts = new System.Threading.CancellationTokenSource();
                    System.Threading.Volatile.Write(ref DeskHub.CurrentOwnCts, ownCts);
                    var count = 0;
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(ownCts.Token).ConfigureAwait(false))
                        {
                            count++;
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        // Swallow own-token cancellation.
                    }
                    finally
                    {
                        System.Threading.Interlocked.CompareExchange(ref DeskHub.CurrentOwnCts, null, ownCts);
                    }

                    return new Ack { Count = count };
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
        var hubType = assembly.GetType("Demo.DeskHub")!;
        var currentOwnCtsField = hubType.GetField(
            "CurrentOwnCts",
            BindingFlags.Public | BindingFlags.Static
        )!;
        var firstItemSeen = (SemaphoreSlim)
            hubType
                .GetField("FirstItemSeen", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
        var chunkType = assembly.GetType("Demo.Chunk")!;
        var validatorType = assembly.GetType("Demo.CancelOwnTokenValidator")!;

        // 1. Session tests: (a) bad frame / missing END while handler's own token cancels on fault write/reset,
        //    and (b) handler's own token cancelled during validation.
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped(typeof(IRequestValidator<>).MakeGenericType(chunkType), validatorType);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        try
        {
            var catalog = CreateCatalog(assembly);
            var scopeFactory = CreateScopeFactoryDelegate(assembly);
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var cancelOnFaultWrite = false;
            var faultCancelTriggers = 0;
            var wrappedServer = new CancelOnFaultWriteSession(
                pair.Server,
                () =>
                    Volatile.Read(ref cancelOnFaultWrite)
                        ? (CancellationTokenSource?)currentOwnCtsField.GetValue(null)
                        : null,
                () => Interlocked.Increment(ref faultCancelTriggers)
            );
            var handlerScope = scopeFactory(provider);
            try
            {
                var server = new SessionServer(
                    wrappedServer,
                    new OpenTransport.Session.SessionOptions(),
                    new AllowUserValidator(),
                    catalog,
                    handlerScope.Handler,
                    handlerScope.RecordHubs
                );
                try
                {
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
                    try
                    {
                        await client
                            .HandshakeAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);

                        var okPayload = Encoding.UTF8.GetBytes("{\"data\":\"ok\"}");
                        var badPayload = Encoding.UTF8.GetBytes("{\"data\":123}");
                        var badValidatePayload = Encoding.UTF8.GetBytes(
                            "{\"data\":\"bad-validate\"}"
                        );

                        // (a1) Client-stream bad frame with own token cancelled -> 400 Problem.
                        Volatile.Write(ref cancelOnFaultWrite, true);
                        var csBad = await client
                            .OpenCallAsync(
                                new Open("api/desk/client-stream", []),
                                CancellationToken.None
                            )
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(csBad, okPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await firstItemSeen.WaitAsync(Wait).ConfigureAwait(false);
                        await WriteMessageAsync(csBad, badPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var csBadReply = await ReadFrameAsync(csBad, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            csBadReply.Type == FrameType.Problem
                                && ProtocolCodec.ReadProblem(
                                    client.Codec,
                                    csBadReply.Payload.Span,
                                    out var csBadProb
                                ) == WireReason.None
                                && csBadProb is { Status: 400, Title: "invalid-data" },
                            $"client-stream bad frame + cancel: got {csBadReply.Type}"
                        );
                        Expect.That(
                            Volatile.Read(ref faultCancelTriggers) == 1,
                            $"expected 1 fault cancel trigger after a1, got {Volatile.Read(ref faultCancelTriggers)}"
                        );

                        // (a2) Duplex missing END with own token cancelled -> FrameError reset, never END.
                        var dupEof = await client
                            .OpenCallAsync(new Open("api/desk/duplex", []), CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(dupEof, okPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupAck = await ReadFrameAsync(dupEof, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(dupAck.Type == FrameType.Message, "duplex ack");
                        await dupEof
                            .FinishAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupEofRead = await dupEof
                            .ReadAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            dupEofRead.Length == 0
                                && dupEof.PeerReset == StreamResetCode.FrameError,
                            $"duplex missing END + cancel: len={dupEofRead.Length}, reset={dupEof.PeerReset}"
                        );
                        Expect.That(
                            Volatile.Read(ref faultCancelTriggers) == 2,
                            $"expected 2 fault cancel triggers after a2, got {Volatile.Read(ref faultCancelTriggers)}"
                        );

                        // (a3) Duplex bad frame with own token cancelled -> 400 Problem, never END.
                        var dupBad = await client
                            .OpenCallAsync(new Open("api/desk/duplex", []), CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(dupBad, okPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupBadAck = await ReadFrameAsync(dupBad, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(dupBadAck.Type == FrameType.Message, "duplex bad ack");
                        await WriteMessageAsync(dupBad, badPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupBadReply = await ReadFrameAsync(dupBad, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            dupBadReply.Type == FrameType.Problem
                                && ProtocolCodec.ReadProblem(
                                    client.Codec,
                                    dupBadReply.Payload.Span,
                                    out var dupBadProb
                                ) == WireReason.None
                                && dupBadProb is { Status: 400, Title: "invalid-data" },
                            $"duplex bad frame + cancel: got {dupBadReply.Type}"
                        );
                        Expect.That(
                            Volatile.Read(ref faultCancelTriggers) == 3,
                            $"expected 3 fault cancel triggers after a3, got {Volatile.Read(ref faultCancelTriggers)}"
                        );

                        // (b1) Session validation while handler's own token cancels -> 422 validation (client-stream & duplex).
                        Volatile.Write(ref cancelOnFaultWrite, false);
                        var csVal = await client
                            .OpenCallAsync(
                                new Open("api/desk/client-stream", []),
                                CancellationToken.None
                            )
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(csVal, okPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await firstItemSeen.WaitAsync(Wait).ConfigureAwait(false);
                        await WriteMessageAsync(csVal, badValidatePayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var csValReply = await ReadFrameAsync(csVal, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            csValReply.Type == FrameType.Problem
                                && ProtocolCodec.ReadProblem(
                                    client.Codec,
                                    csValReply.Payload.Span,
                                    out var csValProb
                                ) == WireReason.None
                                && csValProb is { Status: 422, Title: "validation" },
                            $"client-stream validation + cancel: got {csValReply.Type}"
                        );

                        var dupVal = await client
                            .OpenCallAsync(new Open("api/desk/duplex", []), CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        await WriteMessageAsync(dupVal, okPayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupValAck = await ReadFrameAsync(dupVal, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(dupValAck.Type == FrameType.Message, "duplex val ack");
                        await WriteMessageAsync(dupVal, badValidatePayload)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        var dupValReply = await ReadFrameAsync(dupVal, client.Transport)
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);
                        Expect.That(
                            dupValReply.Type == FrameType.Problem
                                && ProtocolCodec.ReadProblem(
                                    client.Codec,
                                    dupValReply.Payload.Span,
                                    out var dupValProb
                                ) == WireReason.None
                                && dupValProb is { Status: 422, Title: "validation" },
                            $"duplex validation + cancel: got {dupValReply.Type}"
                        );
                    }
                    finally
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await handlerScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }

        // 2. Generated REST client-stream: cancelling handler's own token during validation still returns 422.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        builder.Services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(chunkType),
            validatorType
        );
        var app = builder.Build();
        try
        {
            var options = RestHost.Start(
                new RestHostOptions(["https://app.example"], new AllowUserValidator())
            );
            assembly
                .GetType("Demo.DemoRest")!
                .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [app, options, false]);
            await app.StartAsync().ConfigureAwait(false);
            using var http = app.GetTestClient();

            var body = BuildFrames(
                Encoding.UTF8.GetBytes("{\"data\":\"ok\"}"),
                Encoding.UTF8.GetBytes("{\"data\":\"bad-validate\"}")
            );
            using var resp = await PostFramesAsync(http, "/api/rest-upload", body)
                .ConfigureAwait(false);
            Expect.That(
                (int)resp.StatusCode == 422,
                $"REST validation + cancel: got {(int)resp.StatusCode}"
            );
            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                ProtocolCodec.ReadProblem(SessionCodecKind.Json, bytes, out var restProb)
                    == WireReason.None
                    && restProb is { Status: 422, Title: "validation" },
                "REST validation + cancel expected 422 validation"
            );
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SessionStreamReEnumerationAfterEndAndFaultIsGuarded()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Data { get; init; }
            }

            [DataContract]
            public sealed record ReEnumSummary
            {
                [DataMember]
                public required int First { get; init; }

                [DataMember]
                public required int Second { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                public static int ReadAfterFault;
                public static int SecondEnumerationThrew;
                public static readonly System.Threading.SemaphoreSlim FaultReEnumDone = new(0);

                [OpenTransportOperation("ReEnumEnd", "reenum-end", Transports = OpenTransportTransports.Session)]
                public async ValueTask<ReEnumSummary> ReEnumEndAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var first = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        first++;
                    }

                    var second = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        second++;
                    }

                    return new ReEnumSummary { First = first, Second = second };
                }

                [OpenTransportOperation("ReEnumFault", "reenum-fault", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async ValueTask<ReEnumSummary> ReEnumFaultAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false)) { }
                    }
                    catch (System.OperationCanceledException)
                    {
                        // Fault observed; now re-enumerate to prove it throws immediately without reading queued frames.
                    }

                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            System.Threading.Interlocked.Increment(ref ReadAfterFault);
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        System.Threading.Interlocked.Increment(ref SecondEnumerationThrew);
                    }
                    finally
                    {
                        FaultReEnumDone.Release();
                    }

                    return new ReEnumSummary { First = 0, Second = 0 };
                }

                [OpenTransportOperation("DuplexReEnumEnd", "duplex-reenum-end", Transports = OpenTransportTransports.Session)]
                public async IAsyncEnumerable<ReEnumSummary> DuplexReEnumEndAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    var first = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        first++;
                    }

                    var second = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        second++;
                    }

                    yield return new ReEnumSummary { First = first, Second = second };
                }

                [OpenTransportOperation("DuplexReEnumFault", "duplex-reenum-fault", Transports = OpenTransportTransports.Session, Problems = [400])]
                public async IAsyncEnumerable<ReEnumSummary> DuplexReEnumFaultAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false)) { }
                    }
                    catch (System.OperationCanceledException)
                    {
                        // Fault observed.
                    }

                    try
                    {
                        await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                        {
                            System.Threading.Interlocked.Increment(ref ReadAfterFault);
                        }
                    }
                    catch (System.OperationCanceledException)
                    {
                        System.Threading.Interlocked.Increment(ref SecondEnumerationThrew);
                    }
                    finally
                    {
                        FaultReEnumDone.Release();
                    }

                    yield break;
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
        InvokeAddDemo(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        try
        {
            var catalog = CreateCatalog(assembly);
            var scopeFactory = CreateScopeFactoryDelegate(assembly);
            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
            var handlerScope = scopeFactory(provider);
            try
            {
                var server = new SessionServer(
                    pair.Server,
                    new OpenTransport.Session.SessionOptions(),
                    new AllowUserValidator(),
                    catalog,
                    handlerScope.Handler,
                    handlerScope.RecordHubs
                );
                try
                {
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
                    try
                    {
                        await client
                            .HandshakeAsync(CancellationToken.None)
                            .AsTask()
                            .WaitAsync(Wait)
                            .ConfigureAwait(false);

                        var hubType = assembly.GetType("Demo.DeskHub")!;
                        var readAfterFaultField = hubType.GetField(
                            "ReadAfterFault",
                            BindingFlags.Public | BindingFlags.Static
                        )!;
                        var secondThrewField = hubType.GetField(
                            "SecondEnumerationThrew",
                            BindingFlags.Public | BindingFlags.Static
                        )!;
                        var faultReEnumDone = (SemaphoreSlim)
                            hubType
                                .GetField(
                                    "FaultReEnumDone",
                                    BindingFlags.Public | BindingFlags.Static
                                )!
                                .GetValue(null)!;

                        var okPayload = Encoding.UTF8.GetBytes("{\"data\":\"ok\"}");
                        var badPayload = Encoding.UTF8.GetBytes("{\"data\":123}");

                        // 1. Re-enumeration after END (both 1-item and empty upload) on client-stream and duplex.
                        foreach (
                            var path in new[]
                            {
                                "api/desk/reenum-end",
                                "api/desk/duplex-reenum-end",
                            }
                        )
                        {
                            foreach (var sendItem in new[] { true, false })
                            {
                                var stream = await client
                                    .OpenCallAsync(new Open(path, []), CancellationToken.None)
                                    .AsTask()
                                    .WaitAsync(Wait)
                                    .ConfigureAwait(false);
                                if (sendItem)
                                {
                                    await WriteMessageAsync(stream, okPayload)
                                        .WaitAsync(Wait)
                                        .ConfigureAwait(false);
                                }

                                await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
                                var reply = await ReadFrameAsync(stream, client.Transport)
                                    .WaitAsync(Wait)
                                    .ConfigureAwait(false);
                                Expect.That(
                                    reply.Type == FrameType.Message,
                                    $"{path} (sendItem={sendItem}): got {reply.Type}"
                                );
                                var text = Encoding.UTF8.GetString(reply.Payload.Span);
                                var expectedFirst = sendItem ? 1 : 0;
                                Expect.That(
                                    text.Contains(
                                        $"\"first\":{expectedFirst}",
                                        StringComparison.Ordinal
                                    ) && text.Contains("\"second\":0", StringComparison.Ordinal),
                                    $"{path} (sendItem={sendItem}): unexpected {text}"
                                );
                                var end = await ReadFrameAsync(stream, client.Transport)
                                    .WaitAsync(Wait)
                                    .ConfigureAwait(false);
                                Expect.That(
                                    end.Type == FrameType.End,
                                    $"{path} (sendItem={sendItem}) end: got {end.Type}"
                                );
                            }
                        }

                        // 2. Re-enumeration after fault throws immediately without reading queued frames.
                        var expectedThrows = 0;
                        foreach (
                            var path in new[]
                            {
                                "api/desk/reenum-fault",
                                "api/desk/duplex-reenum-fault",
                            }
                        )
                        {
                            expectedThrows++;
                            var stream = await client
                                .OpenCallAsync(new Open(path, []), CancellationToken.None)
                                .AsTask()
                                .WaitAsync(Wait)
                                .ConfigureAwait(false);
                            await WriteMessageAsync(stream, badPayload)
                                .WaitAsync(Wait)
                                .ConfigureAwait(false);
                            await WriteMessageAsync(stream, okPayload)
                                .WaitAsync(Wait)
                                .ConfigureAwait(false);
                            await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);

                            var faultReply = await ReadFrameAsync(stream, client.Transport)
                                .WaitAsync(Wait)
                                .ConfigureAwait(false);
                            Expect.That(
                                faultReply.Type == FrameType.Problem
                                    && ProtocolCodec.ReadProblem(
                                        client.Codec,
                                        faultReply.Payload.Span,
                                        out var faultProblem
                                    ) == WireReason.None
                                    && faultProblem is { Status: 400, Title: "invalid-data" },
                                $"{path}: expected 400 invalid-data, got {faultReply.Type}"
                            );
                            await faultReEnumDone.WaitAsync(Wait).ConfigureAwait(false);
                            Expect.That(
                                (int)readAfterFaultField.GetValue(null)! == 0,
                                $"{path}: queued frame must not be read after fault"
                            );
                            Expect.That(
                                (int)secondThrewField.GetValue(null)! == expectedThrows,
                                $"{path}: second enumeration must throw OperationCanceledException"
                            );
                        }

                        Expect.That(
                            server.CloseCode is null,
                            $"session closed unexpectedly: {server.CloseCode}"
                        );
                    }
                    finally
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await handlerScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertEarlyExitJudgesBadRemainingFrameAsync(
        SessionClient client,
        string path,
        SemaphoreSlim entered,
        byte[] okPayload,
        byte[] badPayload,
        bool readFirstItem
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        if (readFirstItem)
        {
            await WriteMessageAsync(stream, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        }

        await entered.WaitAsync(Wait).ConfigureAwait(false);
        await WriteMessageAsync(stream, badPayload).WaitAsync(Wait).ConfigureAwait(false);
        await WriteEndAsync(stream).WaitAsync(Wait).ConfigureAwait(false);

        var reply = await ReadFrameAsync(stream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            reply.Type == FrameType.Problem,
            $"{path}: expected 400 Problem on bad remaining frame, got {reply.Type}"
        );
        Expect.That(
            ProtocolCodec.ReadProblem(client.Codec, reply.Payload.Span, out var problem)
                == WireReason.None
                && problem is { Status: 400, Title: "invalid-data" },
            $"{path}: expected 400 invalid-data"
        );
    }

    private static async Task AssertStreamFaultSuiteAsync(
        SessionClient client,
        string label,
        string commitPath,
        string swallowPath,
        string duplexCommitPath,
        string duplexSwallowPath,
        byte[] okPayload,
        byte[] badPayload,
        byte[] throwPayload,
        FieldInfo commitsField,
        FieldInfo duplexCommitsField,
        SemaphoreSlim streamExited
    )
    {
        // 1. Client-stream bad item -> 400 invalid-data, handler does not commit.
        var badStream = await client
            .OpenCallAsync(new Open(commitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(badStream, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        await WriteMessageAsync(badStream, badPayload).WaitAsync(Wait).ConfigureAwait(false);
        var badReply = await ReadFrameAsync(badStream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            badReply.Type == FrameType.Problem
                && ProtocolCodec.ReadProblem(
                    client.Codec,
                    badReply.Payload.Span,
                    out var badProblem
                ) == WireReason.None
                && badProblem is { Status: 400, Title: "invalid-data" },
            $"{label} client-stream bad item: expected 400 invalid-data, got {badReply.Type}"
        );
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That((int)commitsField.GetValue(null)! == 0, $"{label} bad item must not commit");

        // 2. Client-stream missing END (clean EOF) -> reset, handler does not commit.
        var eofStream = await client
            .OpenCallAsync(new Open(commitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(eofStream, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        await eofStream
            .FinishAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var eofRead = await eofStream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            eofRead.Length == 0 && eofStream.PeerReset == StreamResetCode.FrameError,
            $"{label} client-stream missing END: len={eofRead.Length}, reset={eofStream.PeerReset}"
        );
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That((int)commitsField.GetValue(null)! == 0, $"{label} missing END must not commit");

        // 3. Client-stream peer reset -> handler does not commit.
        var resetStream = await client
            .OpenCallAsync(new Open(commitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(resetStream, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        await resetStream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That((int)commitsField.GetValue(null)! == 0, $"{label} peer reset must not commit");

        // 4. Client-stream throwing validator while handler swallows -> 500 internal-error, never success.
        var throwStream = await client
            .OpenCallAsync(new Open(swallowPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(throwStream, throwPayload).WaitAsync(Wait).ConfigureAwait(false);
        var throwReply = await ReadFrameAsync(throwStream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            throwReply.Type == FrameType.Problem
                && ProtocolCodec.ReadProblem(
                    client.Codec,
                    throwReply.Payload.Span,
                    out var throwProblem
                ) == WireReason.None
                && throwProblem is { Status: 500, Title: "internal-error" },
            $"{label} client-stream validator throw: expected 500 internal-error, got {throwReply.Type}"
        );

        // 5. Duplex bad item -> 400 invalid-data, handler does not commit, never END.
        var duplexBad = await client
            .OpenCallAsync(new Open(duplexCommitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(duplexBad, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        var firstAck = await ReadFrameAsync(duplexBad, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(firstAck.Type == FrameType.Message, $"{label} duplex bad ack");
        await WriteMessageAsync(duplexBad, badPayload).WaitAsync(Wait).ConfigureAwait(false);
        var duplexBadReply = await ReadFrameAsync(duplexBad, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            duplexBadReply.Type == FrameType.Problem
                && ProtocolCodec.ReadProblem(
                    client.Codec,
                    duplexBadReply.Payload.Span,
                    out var duplexBadProblem
                ) == WireReason.None
                && duplexBadProblem is { Status: 400, Title: "invalid-data" },
            $"{label} duplex bad item: expected 400 invalid-data, got {duplexBadReply.Type}"
        );
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (int)duplexCommitsField.GetValue(null)! == 0,
            $"{label} duplex bad item must not commit"
        );

        // 6. Duplex missing END (clean EOF) -> FrameError reset, never END, handler does not commit.
        var duplexEof = await client
            .OpenCallAsync(new Open(duplexCommitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(duplexEof, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        var eofAck = await ReadFrameAsync(duplexEof, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(eofAck.Type == FrameType.Message, $"{label} duplex eof ack");
        await duplexEof
            .FinishAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var duplexEofRead = await duplexEof
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            duplexEofRead.Length == 0 && duplexEof.PeerReset == StreamResetCode.FrameError,
            $"{label} duplex missing END: len={duplexEofRead.Length}, reset={duplexEof.PeerReset}"
        );
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (int)duplexCommitsField.GetValue(null)! == 0,
            $"{label} duplex missing END must not commit"
        );

        // 7. Duplex peer reset -> handler does not commit.
        var duplexReset = await client
            .OpenCallAsync(new Open(duplexCommitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(duplexReset, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        var resetAck = await ReadFrameAsync(duplexReset, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(resetAck.Type == FrameType.Message, $"{label} duplex reset ack");
        await duplexReset
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (int)duplexCommitsField.GetValue(null)! == 0,
            $"{label} duplex peer reset must not commit"
        );

        // 8. Duplex throwing validator -> 500 internal-error, never END (both commit & swallow handlers).
        var duplexThrow = await client
            .OpenCallAsync(new Open(duplexCommitPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(duplexThrow, okPayload).WaitAsync(Wait).ConfigureAwait(false);
        var throwAck = await ReadFrameAsync(duplexThrow, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(throwAck.Type == FrameType.Message, $"{label} duplex throw ack");
        await WriteMessageAsync(duplexThrow, throwPayload).WaitAsync(Wait).ConfigureAwait(false);
        var duplexThrowReply = await ReadFrameAsync(duplexThrow, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            duplexThrowReply.Type == FrameType.Problem
                && ProtocolCodec.ReadProblem(
                    client.Codec,
                    duplexThrowReply.Payload.Span,
                    out var duplexThrowProb
                ) == WireReason.None
                && duplexThrowProb is { Status: 500, Title: "internal-error" },
            $"{label} duplex validator throw: expected 500 internal-error, got {duplexThrowReply.Type}"
        );
        await streamExited.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (int)duplexCommitsField.GetValue(null)! == 0,
            $"{label} duplex validator throw must not commit"
        );

        var duplexSwallowThrow = await client
            .OpenCallAsync(new Open(duplexSwallowPath, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(duplexSwallowThrow, okPayload)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var swallowAck = await ReadFrameAsync(duplexSwallowThrow, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(swallowAck.Type == FrameType.Message, $"{label} duplex swallow ack");
        await WriteMessageAsync(duplexSwallowThrow, throwPayload)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var duplexSwallowReply = await ReadFrameAsync(duplexSwallowThrow, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            duplexSwallowReply.Type == FrameType.Problem
                && ProtocolCodec.ReadProblem(
                    client.Codec,
                    duplexSwallowReply.Payload.Span,
                    out var duplexSwallowProb
                ) == WireReason.None
                && duplexSwallowProb is { Status: 500, Title: "internal-error" },
            $"{label} duplex swallow validator throw: expected 500 internal-error, got {duplexSwallowReply.Type}"
        );
    }

    private static byte[] BuildFrames(byte[] singlePayload, int repeat)
    {
        var writer = new ArrayBufferWriter<byte>();
        for (var i = 0; i < repeat; i++)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, singlePayload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
    }

    private static byte[] BuildFrames(params byte[][] payloads)
    {
        var writer = new ArrayBufferWriter<byte>();
        foreach (var payload in payloads)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, payload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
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
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            "application/vnd.opentransport.json-frames"
        );
        request.Content = content;
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static void InvokeAddDemo(Assembly assembly, IServiceCollection services)
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        bindings
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
    }

    private static IOperationCatalog CreateCatalog(Assembly assembly) =>
        (IOperationCatalog)Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;

    private static Func<IServiceProvider, SessionHandlerScope> CreateScopeFactoryDelegate(
        Assembly assembly
    )
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        var method = bindings.GetMethod(
            "CreateScope",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IServiceProvider)]
        )!;
        return provider => (SessionHandlerScope)method.Invoke(null, [provider])!;
    }

    private static async Task WriteMessageAsync(IDuplexStream stream, ReadOnlyMemory<byte> payload)
    {
        var msg = new ArrayBufferWriter<byte>();
        FrameCodec.Write(msg, new SessionFrame(FrameType.Message, payload));
        await stream.WriteAsync(msg.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task WriteEndAsync(IDuplexStream stream)
    {
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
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

    private sealed class CancelOnFaultWriteSession(
        IDuplexSession inner,
        Func<CancellationTokenSource?> getCts,
        Action onCancelled
    ) : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner
                    .AcceptStreamsAsync(cancellationToken)
                    .WithCancellation(cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                yield return new CancelOnFaultWriteStream(stream, getCts, onCancelled);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class CancelOnFaultWriteStream(
        IDuplexStream inner,
        Func<CancellationTokenSource?> getCts,
        Action onCancelled
    ) : IDuplexStream
    {
        private bool _sawEmptyRead;
        private int _cancelledForEmptyRead;

        public StreamResetCode? PeerReset
        {
            get
            {
                if (
                    Volatile.Read(ref _sawEmptyRead)
                    && Interlocked.Exchange(ref _cancelledForEmptyRead, 1) == 0
                    && getCts() is { } cts
                )
                {
                    onCancelled();
                    cts.Cancel();
                }

                return inner.PeerReset;
            }
        }

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (frame.Length > 0 && frame.Span[0] == (byte)FrameType.Problem && getCts() is { } cts)
            {
                onCancelled();
                await cts.CancelAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            var bytes = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                Volatile.Write(ref _sawEmptyRead, true);
            }

            return bytes;
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.FinishAsync(cancellationToken);
        }

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.ResetAsync(code, cancellationToken);
        }

        public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.StopSendingAsync(code, cancellationToken);
        }
    }
}
