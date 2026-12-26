using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Unit tests for the unified handler problem filter (<see cref="ProblemCodes.FilterHandlerProblem"/>)
/// and the exact section 6.2 protocol problem allowlist (<see cref="ProblemCodes.IsProtocolTableProblem"/>).
/// </summary>
internal sealed class ProblemFilterTests
{
    private const string TokenProviderFailedType =
        "https://opentransport.dev/problems/token-provider-failed";

    private const string ConnectionLostType = "https://opentransport.dev/problems/connection-lost";

    private static OperationDescriptor Op(params int[] problems) =>
        new("v1/items/get", CallShape.Unary, [], ["member"], problems: problems);

    [Test]
    public void FilterHandlerProblem_NullMapsToInternalError()
    {
        var result = ProblemCodes.FilterHandlerProblem(Op(404, 500), null);
        AssertInternalError(result);
    }

    [Test]
    public void FilterHandlerProblem_ListedApplicationProblemPassesUnchanged()
    {
        var problem = new Problem(
            "not here",
            [],
            404,
            "No such item",
            "https://app.example/problems/no-such-item"
        );
        var result = ProblemCodes.FilterHandlerProblem(Op(404), problem);
        Expect.That(ReferenceEquals(result, problem), "expected listed problem unchanged");
    }

    [Test]
    public void FilterHandlerProblem_UnlistedStatusMapsToInternalError()
    {
        var problem = new Problem(
            null,
            [],
            409,
            "Conflict",
            "https://app.example/problems/conflict"
        );
        var result = ProblemCodes.FilterHandlerProblem(Op(404), problem);
        AssertInternalError(result);
    }

    [Test]
    public void FilterHandlerProblem_UnlistedProtocolTableAndForgedTypesMapToInternalError()
    {
        AssertInternalError(
            ProblemCodes.FilterHandlerProblem(Op(409), ProblemCodes.RecordNotFound)
        );
        AssertInternalError(ProblemCodes.FilterHandlerProblem(Op(404), ProblemCodes.Forbidden));
        AssertInternalError(
            ProblemCodes.FilterHandlerProblem(
                Op(404),
                new Problem(
                    null,
                    [],
                    409,
                    "anything",
                    ProblemCodes.TypePrefix + "anything"
                )
            )
        );
    }

    [Test]
    [Arguments(TokenProviderFailedType, 503, "token-provider-failed")]
    [Arguments(ConnectionLostType, 503, "connection-lost")]
    [Arguments(TokenProviderFailedType, 404, "custom-title")]
    [Arguments(ConnectionLostType, 404, "custom-title")]
    public void FilterHandlerProblem_ReservedLocalTypesMapToInternalErrorEvenWhenStatusListed(
        string type,
        int status,
        string title
    )
    {
        var problem = new Problem(null, [], status, title, type);
        var result = ProblemCodes.FilterHandlerProblem(Op(404, 503), problem);
        AssertInternalError(result);
    }

    [Test]
    public void FilterHandlerProblem_StatusOutsideOtSes401MapsToInternalErrorEvenWhenListed()
    {
        var problem = new Problem(null, [], 418, "teapot", "https://app.example/problems/teapot");
        var result = ProblemCodes.FilterHandlerProblem(Op(404, 418), problem);
        AssertInternalError(result);
    }

    [Test]
    public void IsProtocolTableProblem_MatchesExactSection62EntriesOnly()
    {
        Expect.That(
            ProblemCodes.IsProtocolTableProblem(ProblemCodes.Create(400, "invalid-data", "range")),
            "400 invalid-data"
        );
        Expect.That(
            ProblemCodes.IsProtocolTableProblem(
                ProblemCodes.Create(422, "validation", errors: [new ProblemError("bad", "/x")])
            ),
            "422 validation"
        );
        Expect.That(
            ProblemCodes.IsProtocolTableProblem(ProblemCodes.InternalError),
            "500 internal-error"
        );
        Expect.That(!ProblemCodes.IsProtocolTableProblem(null), "null");
        Expect.That(
            !ProblemCodes.IsProtocolTableProblem(
                new Problem(null, [], 409, "anything", ProblemCodes.TypePrefix + "anything")
            ),
            "forged protocol prefix"
        );
        Expect.That(
            !ProblemCodes.IsProtocolTableProblem(
                new Problem(null, [], 409, "invalid-data", ProblemCodes.TypePrefix + "invalid-data")
            ),
            "mismatched status for table code"
        );
        Expect.That(
            !ProblemCodes.IsProtocolTableProblem(
                new Problem(null, [], 400, "other-title", ProblemCodes.TypePrefix + "invalid-data")
            ),
            "mismatched title for table code"
        );
        Expect.That(
            !ProblemCodes.IsProtocolTableProblem(
                new Problem(null, [], 503, "token-provider-failed", TokenProviderFailedType)
            ),
            "OT-SES-412 token-provider-failed"
        );
        Expect.That(
            !ProblemCodes.IsProtocolTableProblem(
                new Problem(null, [], 503, "connection-lost", ConnectionLostType)
            ),
            "OT-SES-412 connection-lost"
        );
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

    [Test]
    public async Task RecordHubFault_FiltersUndeclaredStatusToInternalError()
    {
        var undeclared = await RunRecordFaultAsync(
            [404],
            new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
        );
        AssertInternalError(undeclared);

        var declared = await RunRecordFaultAsync(
            [409],
            new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
        );
        Expect.That(declared.Status == 409, $"expected 409, got {declared.Status}");
        Expect.That(declared.Title == "conflict", $"expected conflict, got {declared.Title}");
    }

    private static async Task<Problem> RunRecordFaultAsync(int[] declaredProblems, Problem fault)
    {
        var catalog = new FaultRecordCatalog(declaredProblems);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new FixtureValidator(),
            catalog,
            handler: null,
            recordHubs: [new FaultRecordHub(fault)]
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        server.Start();
        await client.HandshakeAsync(CancellationToken.None);
        var stream = await client.OpenCallAsync(
            new Open(
                FaultRecordCatalog.Key,
                [new OpenParameter("id", SlotValue.NullValue.Instance)]
            ),
            CancellationToken.None
        );
        _ = await stream.ReadAsync(CancellationToken.None);
        var patch = new ArrayBufferWriter<byte>();
        FrameCodec.Write(patch, new SessionFrame(FrameType.Message, "{}"u8.ToArray()));
        await stream.WriteAsync(patch.WrittenMemory, CancellationToken.None);
        var response = await stream.ReadAsync(CancellationToken.None);
        var reason = FrameCodec.TryRead(
            response.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var decode = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(decode == WireReason.None && problem is not null, $"decode {decode}");
        return problem!;
    }

    private sealed class FaultRecordCatalog(int[] declaredProblems) : IOperationCatalog
    {
        internal const string Key = "v1/records/open/{id}";
        private readonly OperationDescriptor _op = new(
            Key,
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.NullableUuid)],
            ["member"],
            "v1/records",
            recordHub: true,
            problems: declaredProblems
        );

        public string Version => "1.0.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            if (key == Key)
            {
                operation = _op;
                return true;
            }

            operation = null;
            return false;
        }
    }

    private sealed class FaultRecordHub(Problem fault) : IRecordHub
    {
        public string OperationKey => FaultRecordCatalog.Key;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) =>
            new(
                RecordOpenResult.Opened(
                    id ?? Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50"),
                    "{}"u8.ToArray()
                )
            );

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordApplyResult.Fault(fault));

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }
}
