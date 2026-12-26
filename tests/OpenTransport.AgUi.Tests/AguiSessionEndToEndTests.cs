using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.AgUi.Tests;

[OpenTransportService("agui", "v1", "agui/session", Roles = ["User"])]
internal sealed class AguiTestService { }

[OpenTransportHub(typeof(AguiTestService), "agent", "agent")]
internal sealed class AguiTestHub : AguiRunSession
{
    public AguiTestHub(AguiRunRegistry registry)
        : base(registry) { }

    public override AgentCapabilities Capabilities { get; } =
        new()
        {
            Identity = new IdentityCapabilities
            {
                Name = "test-agent",
                Version = AguiProtocol.Version,
            },
            Transport = new TransportCapabilities { Streaming = true },
            State = new StateCapabilities { Snapshots = true, Deltas = true },
        };

    [OpenTransportOperation(
        "Run",
        "run",
        Transports = OpenTransportTransports.Session,
        Problems = [400]
    )]
    public IAsyncEnumerable<AguiEvent> RunOpAsync(
        RunAgentInput input,
        CallContext context,
        CancellationToken cancellationToken
    ) => RunAsync(input, context, cancellationToken);

    [OpenTransportOperation(
        "GetCapabilities",
        "capabilities",
        Transports = OpenTransportTransports.Session
    )]
    public ValueTask<AgentCapabilities> GetCapabilitiesOpAsync(
        CancellationToken cancellationToken
    ) => GetCapabilitiesAsync(cancellationToken);

    [OpenTransportOperation(
        "CancelRun",
        "cancel",
        Transports = OpenTransportTransports.Session,
        Problems = [400]
    )]
    public ValueTask<AguiAck> CancelRunOpAsync(
        CancelRunRequest request,
        CallContext context,
        CancellationToken cancellationToken
    ) => CancelRunAsync(request, context, cancellationToken);

    protected override async IAsyncEnumerable<AguiEvent> ExecuteRunAsync(
        RunAgentInput input,
        CallContext? context,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        _ = context;
        if (string.Equals(input.RunId, "run-cancellable", StringComparison.Ordinal))
        {
            yield return new StepStartedEvent { StepName = "waiting" };
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            yield break;
        }

        yield return new TextMessageStartEvent { MessageId = "m-1", Role = "assistant" };
        yield return new TextMessageContentEvent { MessageId = "m-1", Delta = "hello" };
        yield return new TextMessageEndEvent { MessageId = "m-1" };
        yield return new RunFinishedEvent
        {
            ThreadId = input.ThreadId,
            RunId = input.RunId,
            Outcome = new RunFinishedSuccessOutcome(),
        };
    }
}

internal sealed class AguiSessionEndToEndTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class StaticValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            var principal = new SessionPrincipal(token, "test-issuer", ["User"], now);
            return ValueTask.FromResult(CredentialValidation.Accept(principal, now.AddHours(1)));
        }
    }

    [Test]
    [Arguments(SessionCodecKind.Json)]
    [Arguments(SessionCodecKind.MessagePack)]
    public async Task RunCapabilitiesAndCancelWorkOverSessionServerAndClient(SessionCodecKind codec)
    {
        var registry = new AguiRunRegistry();
        var hub = new AguiTestHub(registry);
        var (catalog, handler, records) = AguiBindings.Bind(hub);

        var duplex = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
        await using var server = new SessionServer(
            duplex.Server,
            new SessionOptions(),
            new StaticValidator(),
            catalog,
            handler,
            records
        );
        server.Start();

        await using var client = new SessionClient(
            duplex.Client,
            new SessionClientOptions { CatalogVersion = AguiCatalog.Version },
            (_, _) => ValueTask.FromResult("subject-1")
        );
        await client.HandshakeAsync(CancellationToken.None).AsTask().WaitAsync(Bound);

        // 1. Unary: GetCapabilitiesAsync (no request body)
        var capStream = await client
            .OpenCallAsync(
                new Open(AguiCatalog.Op_Agent_GetCapabilities, []),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Bound);
        await WriteFrameAsync(
            capStream,
            new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty)
        );
        await capStream.FinishAsync(CancellationToken.None);

        var capMessages = await ReadAllMessagesAsync(capStream, codec);
        Expect.That(capMessages.Count == 1, $"expected 1 capability message, got {capMessages.Count}");
        var capReason = ReadCapabilities(codec, capMessages[0].Span, out var capabilities);
        Expect.That(capReason == WireReason.None && capabilities is not null, $"{capReason}");
        Expect.That(
            string.Equals(capabilities!.Identity?.Name, "test-agent", StringComparison.Ordinal),
            "capability identity name mismatch"
        );
        Expect.That(capabilities.Transport?.Streaming == true, "streaming capability mismatch");

        // 2. Server-stream: RunAsync
        var runInput = new RunAgentInput
        {
            ThreadId = "thread-e2e",
            RunId = "run-e2e",
            ProtocolVersion = AguiProtocol.Version,
            Messages = [new UserMessage { Id = "u-1", Content = JsonNode.FromString("ping") }],
        };
        var runStream = await client
            .OpenCallAsync(new Open(AguiCatalog.Op_Agent_Run, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound);
        await WriteFrameAsync(
            runStream,
            new SessionFrame(FrameType.Message, EncodeInput(codec, runInput))
        );
        await WriteFrameAsync(
            runStream,
            new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty)
        );
        await runStream.FinishAsync(CancellationToken.None);

        var eventPayloads = await ReadAllMessagesAsync(runStream, codec);
        Expect.That(eventPayloads.Count == 5, $"expected 5 events, got {eventPayloads.Count}");
        var events = new List<AguiEvent>(eventPayloads.Count);
        foreach (var payload in eventPayloads)
        {
            var reason = ReadEvent(codec, payload.Span, out var evt);
            Expect.That(reason == WireReason.None && evt is not null, $"{reason}");
            events.Add(evt!);
        }

        Expect.That(events[0] is RunStartedEvent, "event 0 is RunStartedEvent");
        Expect.That(events[1] is TextMessageStartEvent, "event 1 is TextMessageStartEvent");
        Expect.That(
            events[2] is TextMessageContentEvent content
                && string.Equals(content.Delta, "hello", StringComparison.Ordinal),
            "event 2 is TextMessageContentEvent"
        );
        Expect.That(events[3] is TextMessageEndEvent, "event 3 is TextMessageEndEvent");
        Expect.That(
            events[4] is RunFinishedEvent finished && finished.Outcome is RunFinishedSuccessOutcome,
            "event 4 is RunFinishedEvent with success outcome"
        );

        // 3. CancelRunAsync against an active cancellable run
        var cancelRunInput = new RunAgentInput
        {
            ThreadId = "thread-e2e",
            RunId = "run-cancellable",
            Messages = [],
        };
        var longStream = await client
            .OpenCallAsync(new Open(AguiCatalog.Op_Agent_Run, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound);
        await WriteFrameAsync(
            longStream,
            new SessionFrame(FrameType.Message, EncodeInput(codec, cancelRunInput))
        );
        await WriteFrameAsync(
            longStream,
            new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty)
        );
        await longStream.FinishAsync(CancellationToken.None);

        // Read leading RunStartedEvent and StepStartedEvent so the run is definitely registered.
        var firstFrame = await ReadOneFrameAsync(longStream);
        Expect.That(firstFrame is { Type: FrameType.Message }, "expected leading RunStartedEvent");
        var secondFrame = await ReadOneFrameAsync(longStream);
        Expect.That(secondFrame is { Type: FrameType.Message }, "expected StepStartedEvent");

        var cancelStream = await client
            .OpenCallAsync(new Open(AguiCatalog.Op_Agent_CancelRun, []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound);
        await WriteFrameAsync(
            cancelStream,
            new SessionFrame(
                FrameType.Message,
                EncodeCancelRequest(codec, new CancelRunRequest { RunId = "run-cancellable" })
            )
        );
        await WriteFrameAsync(
            cancelStream,
            new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty)
        );
        await cancelStream.FinishAsync(CancellationToken.None);

        var ackPayloads = await ReadAllMessagesAsync(cancelStream, codec);
        Expect.That(ackPayloads.Count == 1, $"expected 1 ack, got {ackPayloads.Count}");
        var ackReason = ReadAck(codec, ackPayloads[0].Span, out var ack);
        Expect.That(ackReason == WireReason.None && ack is { Ok: true }, $"cancel ack {ackReason}");

        // The cancelled stream should now complete with END.
        var terminal = await ReadOneFrameAsync(longStream);
        Expect.That(terminal is { Type: FrameType.End }, $"expected END, got {terminal?.Type}");

        await client.CloseAsync(CancellationToken.None).AsTask().WaitAsync(Bound);
    }

    private static ReadOnlyMemory<byte> EncodeInput(SessionCodecKind codec, RunAgentInput input)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason =
            codec == SessionCodecKind.MessagePack
                ? RunAgentInputCodec.MessagePack.Write(input, buffer)
                : RunAgentInputCodec.Json.Write(input, buffer);
        Expect.That(reason == WireReason.None, $"encode RunAgentInput failed: {reason}");
        return buffer.WrittenMemory.ToArray();
    }

    private static ReadOnlyMemory<byte> EncodeCancelRequest(
        SessionCodecKind codec,
        CancelRunRequest request
    )
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason =
            codec == SessionCodecKind.MessagePack
                ? CancelRunRequestCodec.MessagePack.Write(request, buffer)
                : CancelRunRequestCodec.Json.Write(request, buffer);
        Expect.That(reason == WireReason.None, $"encode CancelRunRequest failed: {reason}");
        return buffer.WrittenMemory.ToArray();
    }

    private static WireReason ReadCapabilities(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out AgentCapabilities? value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? AgentCapabilitiesCodec.MessagePack.Read(payload, out value)
            : AgentCapabilitiesCodec.Json.Read(payload, out value);

    private static WireReason ReadEvent(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out AguiEvent? value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? AguiEventCodec.MessagePack.Read(payload, out value)
            : AguiEventCodec.Json.Read(payload, out value);

    private static WireReason ReadAck(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out AguiAck? value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? AguiAckCodec.MessagePack.Read(payload, out value)
            : AguiAckCodec.Json.Read(payload, out value);

    private static ValueTask WriteFrameAsync(IDuplexStream stream, SessionFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(buffer, frame);
        return stream.WriteAsync(buffer.WrittenMemory.ToArray(), CancellationToken.None);
    }

    private static async Task<SessionFrame?> ReadOneFrameAsync(IDuplexStream stream)
    {
        var raw = await stream.ReadAsync(CancellationToken.None).AsTask().WaitAsync(Bound);
        if (raw.IsEmpty)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"frame read failed: {reason}");
        return frame;
    }

    private static async Task<List<ReadOnlyMemory<byte>>> ReadAllMessagesAsync(
        IDuplexStream stream,
        SessionCodecKind codec
    )
    {
        _ = codec;
        var messages = new List<ReadOnlyMemory<byte>>();
        while (true)
        {
            var frame = await ReadOneFrameAsync(stream);
            if (frame is null || frame.Type == FrameType.End)
            {
                break;
            }

            Expect.That(frame.Type == FrameType.Message, $"unexpected frame {frame.Type}");
            messages.Add(frame.Payload);
        }

        return messages;
    }
}
