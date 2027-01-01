using System;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

/// <summary>
/// End-to-end Session dispatcher parity and security regression tests for
/// <see cref="ProblemCodes.FilterHandlerProblem"/> (OT-SES-410, OT-SES-411, OT-SES-412).
/// </summary>
internal sealed class SessionProblemFilterParityTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private const string TokenProviderFailedType =
        "https://opentransport.dev/problems/token-provider-failed";

    private const string ConnectionLostType = "https://opentransport.dev/problems/connection-lost";

    [Test]
    public async Task GeneratedSessionDispatcherFiltersHandlerProblems()
    {
        const string source = """
            namespace Demo;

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

            public static class FaultControl
            {
                public static Problem? NextProblem { get; set; }
            }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                [OpenTransportOperation("Before", "before", Transports = OpenTransportTransports.Session, Problems = [404, 503])]
                public async IAsyncEnumerable<Ack> BeforeAsync(
                    Chunk request,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    _ = request;
                    await Task.CompletedTask.ConfigureAwait(false);
                    if (FaultControl.NextProblem is not null)
                    {
                        throw new ProblemException(FaultControl.NextProblem);
                    }

                    yield break;
                }

                [OpenTransportOperation("After", "after", Transports = OpenTransportTransports.Session, Problems = [404, 503])]
                public async IAsyncEnumerable<Ack> AfterAsync(
                    Chunk request,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    _ = request;
                    yield return new Ack { Message = "first" };
                    await Task.CompletedTask.ConfigureAwait(false);
                    throw new ProblemException(FaultControl.NextProblem!);
                }

                [OpenTransportOperation("Upload", "upload", Transports = OpenTransportTransports.Session, Problems = [404, 503])]
                public async ValueTask<Ack> UploadAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        throw new ProblemException(FaultControl.NextProblem!);
                    }

                    return new Ack { Message = "none" };
                }

                [OpenTransportOperation("Chat", "chat", Transports = OpenTransportTransports.Session, Problems = [404, 503])]
                public async IAsyncEnumerable<Ack> ChatAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        throw new ProblemException(FaultControl.NextProblem!);
                    }

                    yield break;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Get", "get", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Session | OpenTransportTransports.Rest, Problems = [404, 503])]
            public sealed class GetEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken)
                {
                    _ = cancellationToken;
                    throw new ProblemException(FaultControl.NextProblem!);
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "ConflictOnly", "conflict", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Session | OpenTransportTransports.Rest, Problems = [409])]
            public sealed class ConflictOnlyEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken)
                {
                    _ = cancellationToken;
                    throw new ProblemException(FaultControl.NextProblem!);
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            Regex.IsMatch(
                dispatcher,
                @"ProblemException ex\)\s*\{\s*await operation\.WriteUnhandledExceptionAsync\(ex, cancellationToken\)",
                RegexOptions.None,
                TimeSpan.FromSeconds(5)
            ),
            "generated session dispatcher must delegate ProblemException to the call"
        );

        var assembly = run.Load();
        var faultControl = assembly.GetType("Demo.FaultControl")!;
        var nextProblem = faultControl.GetProperty("NextProblem")!;
        var services = new ServiceCollection();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var createScope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!;
        var handlerScope = (SessionHandlerScope)createScope.Invoke(null, [provider])!;
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;

        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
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
            static (_, _) => new ValueTask<string?>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1. Listed application problem passes identically.
        nextProblem.SetValue(
            null,
            new Problem(
                "missing",
                [],
                404,
                "No such item",
                "https://app.example/problems/no-such-item"
            )
        );
        var listed = await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false);
        Expect.That(listed.Status == 404, $"listed status {listed.Status}");
        Expect.That(listed.Title == "No such item", listed.Title);
        Expect.That(listed.Type == "https://app.example/problems/no-such-item", listed.Type);

        // 2. Unlisted status (409 on [404, 503]) -> 500 internal-error.
        nextProblem.SetValue(
            null,
            new Problem(null, [], 409, "Conflict", "https://app.example/problems/conflict")
        );
        AssertInternalError(await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false));

        // 3. Unlisted protocol-table problems (403 Forbidden on [404, 503], 404 RecordNotFound on [409])
        // and forged https://opentransport.dev/problems/anything -> 500 internal-error.
        nextProblem.SetValue(null, ProblemCodes.Forbidden);
        AssertInternalError(await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false));

        nextProblem.SetValue(null, ProblemCodes.RecordNotFound);
        AssertInternalError(
            await CallExpectProblemAsync(client, "api/conflict").ConfigureAwait(false)
        );

        nextProblem.SetValue(
            null,
            new Problem(null, [], 404, "anything", ProblemCodes.TypePrefix + "anything")
        );
        AssertInternalError(
            await CallExpectProblemAsync(client, "api/conflict").ConfigureAwait(false)
        );

        // 4. OT-SES-412 reserved local types -> 500 internal-error EVEN when 503 is listed.
        nextProblem.SetValue(
            null,
            new Problem(null, [], 503, "token-provider-failed", TokenProviderFailedType)
        );
        AssertInternalError(await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false));

        nextProblem.SetValue(
            null,
            new Problem(null, [], 503, "connection-lost", ConnectionLostType)
        );
        AssertInternalError(await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false));

        // 5. Status outside OT-SES-401 (418) -> 500 internal-error.
        nextProblem.SetValue(
            null,
            new Problem(null, [], 418, "teapot", "https://app.example/problems/teapot")
        );
        AssertInternalError(await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false));

        // 6. A listed problem that is too large or cannot be encoded -> 500 internal-error.
        foreach (var detail in new[] { new string('x', SessionLimits.ProblemPayload), "\ud800" })
        {
            nextProblem.SetValue(
                null,
                new Problem(
                    detail,
                    [],
                    404,
                    "unsendable",
                    "https://app.example/problems/unsendable"
                )
            );
            AssertInternalError(
                await CallExpectProblemAsync(client, "api/get").ConfigureAwait(false)
            );
        }

        // 7. The streaming shapes filter an undeclared status and a reserved type as unary does.
        Problem[] refused =
        [
            new Problem(null, [], 409, "Conflict", "https://app.example/problems/conflict"),
            new Problem(null, [], 503, "token-provider-failed", TokenProviderFailedType),
        ];
        foreach (var problem in refused)
        {
            nextProblem.SetValue(null, problem);
            AssertInternalError(
                await CallExpectProblemAsync(
                        client,
                        "api/desk/before",
                        sendChunk: true,
                        sendEnd: true
                    )
                    .ConfigureAwait(false)
            );
            AssertInternalError(
                await CallExpectProblemAsync(
                        client,
                        "api/desk/after",
                        sendChunk: true,
                        sendEnd: true,
                        messagesBefore: 1
                    )
                    .ConfigureAwait(false)
            );
            AssertInternalError(
                await CallExpectProblemAsync(
                        client,
                        "api/desk/upload",
                        sendChunk: true,
                        sendEnd: false
                    )
                    .ConfigureAwait(false)
            );
            AssertInternalError(
                await CallExpectProblemAsync(
                        client,
                        "api/desk/chat",
                        sendChunk: true,
                        sendEnd: false
                    )
                    .ConfigureAwait(false)
            );
        }
    }

    private static async Task<Problem> CallExpectProblemAsync(
        SessionClient client,
        string path,
        bool sendChunk = false,
        bool sendEnd = true,
        int messagesBefore = 0
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        if (sendChunk)
        {
            var chunk = new System.Buffers.ArrayBufferWriter<byte>();
            FrameCodec.Write(
                chunk,
                new SessionFrame(FrameType.Message, "{\"data\":\"x\"}"u8.ToArray())
            );
            await stream
                .WriteAsync(chunk.WrittenMemory, CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }

        // A client stream or a duplex call faults on its first item and is not ended.
        if (sendEnd)
        {
            var end = new System.Buffers.ArrayBufferWriter<byte>();
            FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
            await stream
                .WriteAsync(end.WrittenMemory, CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }

        for (var i = 0; i < messagesBefore; i++)
        {
            var message = await stream
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                message.Span[0] == (byte)FrameType.Message,
                $"{path}: expected a Message frame first"
            );
        }

        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var frameReason = FrameCodec.TryRead(
            raw.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            frameReason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected Problem frame, got {frameReason} / {frame?.Type}"
        );
        var wireReason = ProtocolCodec.ReadProblem(
            client.Codec,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            wireReason == WireReason.None && problem is not null,
            $"problem decode {wireReason}"
        );
        return problem!;
    }

    private static void AssertInternalError(Problem problem)
    {
        Expect.That(problem.Status == 500, $"expected 500, got {problem.Status}");
        Expect.That(
            problem.Title == "internal-error",
            $"expected internal-error, got {problem.Title}"
        );
        Expect.That(
            problem.Type == ProblemCodes.TypePrefix + "internal-error",
            $"expected internal-error type, got {problem.Type}"
        );
        Expect.That(problem.Detail is null, $"expected null detail, got {problem.Detail}");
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
