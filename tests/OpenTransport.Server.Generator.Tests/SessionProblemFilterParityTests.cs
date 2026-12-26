using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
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
    public async Task GeneratedSessionDispatcherFiltersHandlerProblemsIdenticallyToRest()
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
                public static Problem? NextProblem { get; set; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Get", "get", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Session, Problems = [404, 503])]
            public sealed class GetEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken)
                {
                    _ = cancellationToken;
                    throw new ProblemException(FaultControl.NextProblem!);
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "ConflictOnly", "conflict", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Session, Problems = [409])]
            public sealed class ConflictOnlyEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken)
                {
                    _ = cancellationToken;
                    throw new ProblemException(FaultControl.NextProblem!);
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source, includeDi: false);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains(
                "ProblemCodes.FilterHandlerProblem(operation.Operation, problem)",
                StringComparison.Ordinal
            ),
            "generated session dispatcher must delegate to ProblemCodes.FilterHandlerProblem"
        );

        var assembly = run.Load();
        var faultControl = assembly.GetType("Demo.FaultControl")!;
        var nextProblem = faultControl.GetProperty("NextProblem")!;
        var getType = assembly.GetType("Demo.GetEndpoint")!;
        var conflictType = assembly.GetType("Demo.ConflictOnlyEndpoint")!;

        var getFactory = CreateFactory(getType);
        var conflictFactory = CreateFactory(conflictType);
        var bindingsType = assembly.GetType("Demo.DemoBindings")!;
        var bindMethod = bindingsType.GetMethod("Bind", BindingFlags.Public | BindingFlags.Static)!;
        var parameters = bindMethod.GetParameters();
        var args = new object[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var argType = parameters[i].ParameterType.GetGenericArguments()[0];
            args[i] = argType == getType ? getFactory : conflictFactory;
        }

        var bound = bindMethod.Invoke(null, args)!;
        var catalog = (IOperationCatalog)bound.GetType().GetField("Item1")!.GetValue(bound)!;
        var handler = (IOperationHandler)bound.GetType().GetField("Item2")!.GetValue(bound)!;
        var records =
            (IReadOnlyList<IRecordHub>)bound.GetType().GetField("Item3")!.GetValue(bound)!;

        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handler,
            records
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
    }

    private static Delegate CreateFactory(Type endpointType) =>
        Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(endpointType),
            typeof(SessionProblemFilterParityTests)
                .GetMethod(nameof(CreateInstance), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(endpointType)
        );

    private static T CreateInstance<T>()
        where T : new() => new();

    private static async Task<Problem> CallExpectProblemAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var end = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        await stream
            .WriteAsync(end.WrittenMemory, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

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
