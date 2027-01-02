# AG-UI 1.0 over OpenTransport sessions

`OpenTransport.AGUI` adapts the official [AG-UI .NET SDK](https://github.com/ag-ui-protocol/ag-ui)
(`AGUI.Abstractions` `1.0.1`, `AGUI.Client` `1.0.1`, MIT licence) to an OpenTransport session-only hub
`server-stream` operation whose request and response items use the strict `json` kind.

The language-neutral mapping and shared vector file live in the `OpenTransport` specification
repository at the pinned commit (`docs/agui-mapping.md`, `vectors/agui-wire-vectors.json`).

## Server

Declare a session-only `server-stream` operation inside a hub and list `400` in `Problems`:

```csharp
[OpenTransportHub(typeof(AssistantService), "agent", "agent")]
public sealed class AgentHub
{
    [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session, Problems = [400])]
    public IAsyncEnumerable<JsonNode> RunAsync(JsonNode input, CancellationToken cancellationToken) =>
        AGUISession.RunAsync(input, RunAgentAsync, cancellationToken);

    private IAsyncEnumerable<BaseEvent> RunAgentAsync(
        RunAgentInput input,
        CancellationToken cancellationToken
    ) => ...;
}
```

- Invalid `RunAgentInput` values (not an object, missing or wrong-typed `threadId`, `runId` or
  `messages`, or `null` `state` / `forwardedProps`, and schema-invalid nested values) throw
  `ProblemException(ProblemCodes.InvalidData)` (`PROBLEM` 400) before the handler starts.
- Handler exceptions propagate without synthesizing `RUN_FINISHED`. Unencodable events surface as
  `WireEncodeException` (forced 500; never a declared 400).
- Cancelling the run cancels the token passed to the handler.

## Client

Wrap the generated client method in `AGUISessionTransport` and pass it to `AGUIChatClient`:

```csharp
IChatClient chat = new AGUIChatClient(new AGUIChatClientOptions
{
    Transport = new AGUISessionTransport((input, ct) => client.Agent.RunAsync(input, ct)),
});
```

- Works on both WebTransport and WebSocket sessions and holds no operation key.
- Unknown event types throw `AGUIUnknownEventTypeException` inside `AGUIJson.ReadBaseEvent`;
  `AGUISessionTransport.SendAsync` traces a constant warning at most once per call and skips them
  (matching the SDK protobuf reader's habit of logging without the peer-chosen name). The warning
  never includes the server's type string.
- Events with a missing or non-string `type` are not skipped: they propagate as `JsonException` /
  `FormatException` and never synthesize `RUN_FINISHED`. Events the AG-UI .NET SDK accepts with
  empty required string members (for example `TEXT_MESSAGE_CONTENT` without `delta`) are also
  accepted here — see known gap 3 below.
- An unencodable `RunAgentInput` surfaces as `InvalidOperationException` whose message is the
  `WireReason` code (matching a generated client's encode refusal) before the send delegate runs.
- `PROBLEM` frames, transport loss and truncated streams never synthesize `RUN_FINISHED`.
- When the peer stream ends without a terminal `RUN_FINISHED` or `RUN_ERROR`, `SendAsync` and
  `AGUIChatClient` complete normally. The application must check for a terminal event before
  treating the run as succeeded (AG-UI custom-transport rule). Buffered tool calls and a missing
  `FinishReason` on the chat response are ordinary outcomes of that case, not adapter errors.
- Exceptions raised while reading peer events may carry server-chosen text (for example an unknown
  message role). Treat that text as untrusted: encode it before it goes to a log or to a screen, as
  with `RemoteProblemException`.

## Direct conversion

`AGUIJson` converts `RunAgentInput` and `BaseEvent` values to and from `OpenTransport.Serialization.JsonNode`
using `AGUIJsonSerializerContext.Default` with no configuration options. Integral floating-point numbers
such as `1.0` normalize to `int64` integers (`1`). Non-finite numbers, whole numbers outside `int64`,
duplicate object keys, unpaired surrogates and nesting deeper than 64 levels are refused with
`FormatException`. `AGUISession` maps those encode failures on the server path to
`WireEncodeException` (forced 500). `AGUISessionTransport` maps the same failures on the client
input path to `InvalidOperationException` with the `WireReason` code.

## Limits

- **4 MiB per message.** Longer inputs are refused with `PROBLEM` 413. Send media by URL or provider
  file handle rather than inline data.
- **Session-only hub operation.** Outside a hub, a `server-stream` operation must also list `rest`
  (OT-CAT-061), and OpenTransport's REST stream is not Server-Sent Events. Host an SSE endpoint
  separately if standard AG-UI over HTTP is required.
- **No live audio stream.** Voice uses a separate duplex operation alongside the AG-UI run.
- **No resumption.** Re-running starts a new run (`OT-SES-960`).

## Known AG-UI .NET SDK client gaps (owner decision G3)

The adapter leaves three known upstream `AGUI.Client` / `AGUI.Abstractions` `1.0.1` gaps to the SDK
and pins them in `tests/OpenTransport.AGUI.Tests/AGUISessionTransportTests.cs`:

1. `TEXT_MESSAGE_CHUNK` and `TOOL_CALL_CHUNK` are not assembled into messages by
   `EventStreamConverter`; they pass through as `ChatResponseUpdate.RawRepresentation` with empty
   `Contents`.
2. Unknown properties on known events are ignored by `System.Text.Json` without a strip-and-warn
   stage.
3. Required string members on event models are not marked `[JsonRequired]` and default to `""`, so
   payloads such as `{"type":"TEXT_MESSAGE_CONTENT"}` or a `RUN_STARTED` without `threadId` are
   accepted as events with empty ids. Explicit JSON `null` for those members is also accepted
   because the JSON context does not enforce nullability. AG-UI's own invalid-event fixtures exercise
   the same acceptance.
