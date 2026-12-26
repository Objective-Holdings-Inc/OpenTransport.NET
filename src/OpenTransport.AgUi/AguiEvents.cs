using System.Collections.Generic;
using System.Runtime.Serialization;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

/// <summary>Base discriminated union for all 31 AG-UI 1.1 draft stream events.</summary>
[DataContract]
[KnownType(typeof(TextMessageStartEvent))]
[KnownType(typeof(TextMessageContentEvent))]
[KnownType(typeof(TextMessageEndEvent))]
[KnownType(typeof(TextMessageChunkEvent))]
[KnownType(typeof(ToolCallStartEvent))]
[KnownType(typeof(ToolCallArgsEvent))]
[KnownType(typeof(ToolCallEndEvent))]
[KnownType(typeof(ToolCallChunkEvent))]
[KnownType(typeof(ToolCallResultEvent))]
[KnownType(typeof(StateSnapshotEvent))]
[KnownType(typeof(StateDeltaEvent))]
[KnownType(typeof(MessagesSnapshotEvent))]
[KnownType(typeof(ActivitySnapshotEvent))]
[KnownType(typeof(ActivityDeltaEvent))]
[KnownType(typeof(RawEvent))]
[KnownType(typeof(CustomEvent))]
[KnownType(typeof(RunStartedEvent))]
[KnownType(typeof(RunFinishedEvent))]
[KnownType(typeof(RunErrorEvent))]
[KnownType(typeof(StepStartedEvent))]
[KnownType(typeof(StepFinishedEvent))]
[KnownType(typeof(ReasoningStartEvent))]
[KnownType(typeof(ReasoningMessageStartEvent))]
[KnownType(typeof(ReasoningMessageContentEvent))]
[KnownType(typeof(ReasoningMessageEndEvent))]
[KnownType(typeof(ReasoningMessageChunkEvent))]
[KnownType(typeof(ReasoningEndEvent))]
[KnownType(typeof(ReasoningEncryptedValueEvent))]
[KnownType(typeof(SubagentStartedEvent))]
[KnownType(typeof(SubagentFinishedEvent))]
[KnownType(typeof(SubagentErrorEvent))]
public abstract record AguiEvent
{
    /// <summary>Wire event type discriminator from <see cref="AguiEventTypes"/>.</summary>
    [IgnoreDataMember]
    public abstract string Type { get; }

    /// <summary>Optional Unix epoch timestamp in milliseconds.</summary>
    [DataMember]
    public long? Timestamp { get; init; }

    /// <summary>Optional raw provider event payload.</summary>
    [DataMember]
    public JsonNode? RawEvent { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Intermediate base for AG-UI events that may be attributed to a subagent run.</summary>
[DataContract]
public abstract record AttributableAguiEvent : AguiEvent
{
    /// <summary>Optional subagent run identifier that emitted this event.</summary>
    [DataMember]
    public string? SubagentRunId { get; init; }
}

/// <summary>Signals the start of a streamed text message (<c>TEXT_MESSAGE_START</c>).</summary>
[DataContract]
public sealed record TextMessageStartEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TEXT_MESSAGE_START;

    /// <summary>Identifier of the text message being started.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Optional message role.</summary>
    [DataMember]
    public string? Role { get; init; }

    /// <summary>Optional author name.</summary>
    [DataMember]
    public string? Name { get; init; }
}

/// <summary>Appends a text delta to an active text message (<c>TEXT_MESSAGE_CONTENT</c>).</summary>
[DataContract]
public sealed record TextMessageContentEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TEXT_MESSAGE_CONTENT;

    /// <summary>Identifier of the target text message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Incremental text chunk.</summary>
    [DataMember]
    public required string Delta { get; init; }
}

/// <summary>Signals the completion of a streamed text message (<c>TEXT_MESSAGE_END</c>).</summary>
[DataContract]
public sealed record TextMessageEndEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TEXT_MESSAGE_END;

    /// <summary>Identifier of the completed text message.</summary>
    [DataMember]
    public required string MessageId { get; init; }
}

/// <summary>Shorthand text message chunk event (<c>TEXT_MESSAGE_CHUNK</c>).</summary>
[DataContract]
public sealed record TextMessageChunkEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TEXT_MESSAGE_CHUNK;

    /// <summary>Optional message identifier.</summary>
    [DataMember]
    public string? MessageId { get; init; }

    /// <summary>Optional message role.</summary>
    [DataMember]
    public string? Role { get; init; }

    /// <summary>Optional text delta.</summary>
    [DataMember]
    public string? Delta { get; init; }

    /// <summary>Optional author name.</summary>
    [DataMember]
    public string? Name { get; init; }
}

/// <summary>Signals the start of a streamed tool call (<c>TOOL_CALL_START</c>).</summary>
[DataContract]
public sealed record ToolCallStartEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TOOL_CALL_START;

    /// <summary>Unique identifier of the tool call.</summary>
    [DataMember]
    public required string ToolCallId { get; init; }

    /// <summary>Name of the tool being invoked.</summary>
    [DataMember]
    public required string ToolCallName { get; init; }

    /// <summary>Optional parent assistant message identifier.</summary>
    [DataMember]
    public string? ParentMessageId { get; init; }
}

/// <summary>Appends an argument JSON fragment to an active tool call (<c>TOOL_CALL_ARGS</c>).</summary>
[DataContract]
public sealed record ToolCallArgsEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TOOL_CALL_ARGS;

    /// <summary>Identifier of the target tool call.</summary>
    [DataMember]
    public required string ToolCallId { get; init; }

    /// <summary>Incremental JSON argument fragment.</summary>
    [DataMember]
    public required string Delta { get; init; }
}

/// <summary>Signals the completion of a streamed tool call (<c>TOOL_CALL_END</c>).</summary>
[DataContract]
public sealed record ToolCallEndEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TOOL_CALL_END;

    /// <summary>Identifier of the completed tool call.</summary>
    [DataMember]
    public required string ToolCallId { get; init; }
}

/// <summary>Shorthand tool call chunk event (<c>TOOL_CALL_CHUNK</c>).</summary>
[DataContract]
public sealed record ToolCallChunkEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TOOL_CALL_CHUNK;

    /// <summary>Optional tool call identifier.</summary>
    [DataMember]
    public string? ToolCallId { get; init; }

    /// <summary>Optional tool name.</summary>
    [DataMember]
    public string? ToolCallName { get; init; }

    /// <summary>Optional parent message identifier.</summary>
    [DataMember]
    public string? ParentMessageId { get; init; }

    /// <summary>Optional argument fragment delta.</summary>
    [DataMember]
    public string? Delta { get; init; }
}

/// <summary>Delivers the result of a tool call (<c>TOOL_CALL_RESULT</c>).</summary>
[DataContract]
public sealed record ToolCallResultEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.TOOL_CALL_RESULT;

    /// <summary>Identifier of the tool result message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Identifier of the tool call that produced this result.</summary>
    [DataMember]
    public required string ToolCallId { get; init; }

    /// <summary>Tool result content value.</summary>
    [DataMember]
    public required JsonNode Content { get; init; }

    /// <summary>Optional message role.</summary>
    [DataMember]
    public string? Role { get; init; }
}

/// <summary>Replaces the shared agent state with a full snapshot (<c>STATE_SNAPSHOT</c>).</summary>
[DataContract]
public sealed record StateSnapshotEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.STATE_SNAPSHOT;

    /// <summary>Complete state snapshot value.</summary>
    [DataMember]
    public required JsonNode Snapshot { get; init; }
}

/// <summary>Applies an RFC 6902 JSON Patch delta to the shared agent state (<c>STATE_DELTA</c>).</summary>
[DataContract]
public sealed record StateDeltaEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.STATE_DELTA;

    /// <summary>Ordered RFC 6902 patch operations.</summary>
    [DataMember]
    public required IReadOnlyList<JsonPatchOperation> Delta { get; init; }
}

/// <summary>Replaces the conversation message history with a snapshot (<c>MESSAGES_SNAPSHOT</c>).</summary>
[DataContract]
public sealed record MessagesSnapshotEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.MESSAGES_SNAPSHOT;

    /// <summary>Full list of conversation messages.</summary>
    [DataMember]
    public required IReadOnlyList<AguiMessage> Messages { get; init; }
}

/// <summary>Publishes a structured activity snapshot (<c>ACTIVITY_SNAPSHOT</c>).</summary>
[DataContract]
public sealed record ActivitySnapshotEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.ACTIVITY_SNAPSHOT;

    /// <summary>Identifier of the activity message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Application-defined activity type name.</summary>
    [DataMember]
    public required string ActivityType { get; init; }

    /// <summary>Activity state object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public required JsonNode Content { get; init; }

    /// <summary>Whether to replace an existing activity snapshot with the same <see cref="MessageId"/>.</summary>
    [DataMember]
    public bool? Replace { get; init; }
}

/// <summary>Applies an RFC 6902 JSON Patch delta to an activity snapshot (<c>ACTIVITY_DELTA</c>).</summary>
[DataContract]
public sealed record ActivityDeltaEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.ACTIVITY_DELTA;

    /// <summary>Identifier of the target activity message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Application-defined activity type name.</summary>
    [DataMember]
    public required string ActivityType { get; init; }

    /// <summary>Ordered RFC 6902 patch operations.</summary>
    [DataMember]
    public required IReadOnlyList<JsonPatchOperation> Patch { get; init; }
}

/// <summary>Forwards an untranslated provider event (<c>RAW</c>).</summary>
[DataContract]
public sealed record RawEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.RAW;

    /// <summary>Raw event payload value.</summary>
    [DataMember]
    public required JsonNode Event { get; init; }

    /// <summary>Optional source identifier.</summary>
    [DataMember]
    public string? Source { get; init; }
}

/// <summary>Carries an application-defined extension event (<c>CUSTOM</c>).</summary>
[DataContract]
public sealed record CustomEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.CUSTOM;

    /// <summary>Custom event name.</summary>
    [DataMember]
    public required string Name { get; init; }

    /// <summary>Custom event payload value.</summary>
    [DataMember]
    public required JsonNode Value { get; init; }
}

/// <summary>Signals the start of an agent run (<c>RUN_STARTED</c>).</summary>
[DataContract]
public sealed record RunStartedEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.RUN_STARTED;

    /// <summary>Conversation thread identifier.</summary>
    [DataMember]
    public required string ThreadId { get; init; }

    /// <summary>Unique run identifier.</summary>
    [DataMember]
    public required string RunId { get; init; }

    /// <summary>Optional AG-UI protocol version string.</summary>
    [DataMember]
    public string? ProtocolVersion { get; init; }

    /// <summary>Optional parent run identifier.</summary>
    [DataMember]
    public string? ParentRunId { get; init; }

    /// <summary>Optional run input echoed by the server.</summary>
    [DataMember]
    public RunAgentInput? Input { get; init; }
}

/// <summary>Signals the completion of an agent run (<c>RUN_FINISHED</c>).</summary>
[DataContract]
public sealed record RunFinishedEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.RUN_FINISHED;

    /// <summary>Conversation thread identifier.</summary>
    [DataMember]
    public required string ThreadId { get; init; }

    /// <summary>Unique run identifier.</summary>
    [DataMember]
    public required string RunId { get; init; }

    /// <summary>Optional final run result value.</summary>
    [DataMember]
    public JsonNode? Result { get; init; }

    /// <summary>Optional structured run outcome.</summary>
    [DataMember]
    public RunFinishedOutcome? Outcome { get; init; }

    /// <summary>Optional token usage records for the run.</summary>
    [DataMember]
    public IReadOnlyList<TokenUsage>? Usage { get; init; }
}

/// <summary>Signals that an agent run terminated with an error (<c>RUN_ERROR</c>).</summary>
[DataContract]
public sealed record RunErrorEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.RUN_ERROR;

    /// <summary>Human-readable error description.</summary>
    [DataMember]
    public required string Message { get; init; }

    /// <summary>Optional machine-readable error code.</summary>
    [DataMember]
    public string? Code { get; init; }

    /// <summary>Optional token usage records incurred before the error.</summary>
    [DataMember]
    public IReadOnlyList<TokenUsage>? Usage { get; init; }
}

/// <summary>Signals the start of a named execution step (<c>STEP_STARTED</c>).</summary>
[DataContract]
public sealed record StepStartedEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.STEP_STARTED;

    /// <summary>Name of the execution step.</summary>
    [DataMember]
    public required string StepName { get; init; }
}

/// <summary>Signals the completion of a named execution step (<c>STEP_FINISHED</c>).</summary>
[DataContract]
public sealed record StepFinishedEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.STEP_FINISHED;

    /// <summary>Name of the execution step.</summary>
    [DataMember]
    public required string StepName { get; init; }
}

/// <summary>Signals the start of a reasoning phase (<c>REASONING_START</c>).</summary>
[DataContract]
public sealed record ReasoningStartEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_START;

    /// <summary>Identifier of the reasoning message.</summary>
    [DataMember]
    public required string MessageId { get; init; }
}

/// <summary>Signals the start of a streamed reasoning message (<c>REASONING_MESSAGE_START</c>).</summary>
[DataContract]
public sealed record ReasoningMessageStartEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_MESSAGE_START;

    /// <summary>Identifier of the reasoning message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Message role, defaulting to <c>"reasoning"</c>.</summary>
    [DataMember]
    public string Role { get; init; } = "reasoning";
}

/// <summary>Appends a text delta to an active reasoning message (<c>REASONING_MESSAGE_CONTENT</c>).</summary>
[DataContract]
public sealed record ReasoningMessageContentEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_MESSAGE_CONTENT;

    /// <summary>Identifier of the target reasoning message.</summary>
    [DataMember]
    public required string MessageId { get; init; }

    /// <summary>Incremental reasoning text delta.</summary>
    [DataMember]
    public required string Delta { get; init; }
}

/// <summary>Signals the completion of a streamed reasoning message (<c>REASONING_MESSAGE_END</c>).</summary>
[DataContract]
public sealed record ReasoningMessageEndEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_MESSAGE_END;

    /// <summary>Identifier of the completed reasoning message.</summary>
    [DataMember]
    public required string MessageId { get; init; }
}

/// <summary>Shorthand reasoning message chunk event (<c>REASONING_MESSAGE_CHUNK</c>).</summary>
[DataContract]
public sealed record ReasoningMessageChunkEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_MESSAGE_CHUNK;

    /// <summary>Optional reasoning message identifier.</summary>
    [DataMember]
    public string? MessageId { get; init; }

    /// <summary>Optional reasoning text delta.</summary>
    [DataMember]
    public string? Delta { get; init; }
}

/// <summary>Signals the end of a reasoning phase (<c>REASONING_END</c>).</summary>
[DataContract]
public sealed record ReasoningEndEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_END;

    /// <summary>Identifier of the reasoning message.</summary>
    [DataMember]
    public required string MessageId { get; init; }
}

/// <summary>Carries an encrypted reasoning payload (<c>REASONING_ENCRYPTED_VALUE</c>).</summary>
[DataContract]
public sealed record ReasoningEncryptedValueEvent : AttributableAguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.REASONING_ENCRYPTED_VALUE;

    /// <summary>Entity subtype such as <c>"message"</c> or <c>"tool-call"</c>.</summary>
    [DataMember]
    public required string Subtype { get; init; }

    /// <summary>Identifier of the entity carrying the encrypted reasoning value.</summary>
    [DataMember]
    public required string EntityId { get; init; }

    /// <summary>Opaque encrypted value string.</summary>
    [DataMember]
    public required string EncryptedValue { get; init; }
}

/// <summary>Signals the start of a subagent run (<c>SUBAGENT_STARTED</c>).</summary>
[DataContract]
public sealed record SubagentStartedEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.SUBAGENT_STARTED;

    /// <summary>Unique identifier for the subagent run.</summary>
    [DataMember]
    public required string SubagentRunId { get; init; }

    /// <summary>Name of the subagent.</summary>
    [DataMember]
    public required string Name { get; init; }

    /// <summary>Optional description of the subagent task.</summary>
    [DataMember]
    public string? Description { get; init; }

    /// <summary>Optional parent subagent run identifier.</summary>
    [DataMember]
    public string? ParentSubagentRunId { get; init; }

    /// <summary>Optional tool call identifier that launched the subagent.</summary>
    [DataMember]
    public string? ParentToolCallId { get; init; }

    /// <summary>Optional message identifier that launched the subagent.</summary>
    [DataMember]
    public string? ParentMessageId { get; init; }
}

/// <summary>Signals the completion of a subagent run (<c>SUBAGENT_FINISHED</c>).</summary>
[DataContract]
public sealed record SubagentFinishedEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.SUBAGENT_FINISHED;

    /// <summary>Unique identifier of the finished subagent run.</summary>
    [DataMember]
    public required string SubagentRunId { get; init; }

    /// <summary>Optional subagent result value.</summary>
    [DataMember]
    public JsonNode? Result { get; init; }

    /// <summary>Optional structured subagent outcome.</summary>
    [DataMember]
    public SubagentFinishedOutcome? Outcome { get; init; }
}

/// <summary>Signals that a subagent run terminated with an error (<c>SUBAGENT_ERROR</c>).</summary>
[DataContract]
public sealed record SubagentErrorEvent : AguiEvent
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => AguiEventTypes.SUBAGENT_ERROR;

    /// <summary>Unique identifier of the failed subagent run.</summary>
    [DataMember]
    public required string SubagentRunId { get; init; }

    /// <summary>Human-readable error description.</summary>
    [DataMember]
    public required string Message { get; init; }

    /// <summary>Optional machine-readable error code.</summary>
    [DataMember]
    public string? Code { get; init; }
}

/// <summary>Base discriminated union for <see cref="RunFinishedEvent.Outcome"/>.</summary>
[DataContract]
[KnownType(typeof(RunFinishedSuccessOutcome))]
[KnownType(typeof(RunFinishedInterruptOutcome))]
[KnownType(typeof(RunFinishedCancelledOutcome))]
public abstract record RunFinishedOutcome
{
    /// <summary>Wire outcome type discriminator.</summary>
    [IgnoreDataMember]
    public abstract string Type { get; }
}

/// <summary>Successful run completion outcome (<c>type: "success"</c>).</summary>
[DataContract]
public sealed record RunFinishedSuccessOutcome : RunFinishedOutcome
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "success";

    /// <summary>Optional identifiers of tool calls awaiting client execution.</summary>
    [DataMember]
    public IReadOnlyList<string>? PendingToolCallIds { get; init; }
}

/// <summary>Interrupted run outcome awaiting human-in-the-loop resolution (<c>type: "interrupt"</c>).</summary>
[DataContract]
public sealed record RunFinishedInterruptOutcome : RunFinishedOutcome
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "interrupt";

    /// <summary>Interrupts that paused the run.</summary>
    [DataMember]
    public required IReadOnlyList<Interrupt> Interrupts { get; init; }
}

/// <summary>Cancelled run outcome (<c>type: "cancelled"</c>).</summary>
[DataContract]
public sealed record RunFinishedCancelledOutcome : RunFinishedOutcome
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "cancelled";
}

/// <summary>Base discriminated union for <see cref="SubagentFinishedEvent.Outcome"/>.</summary>
[DataContract]
[KnownType(typeof(SubagentFinishedSuccessOutcome))]
[KnownType(typeof(SubagentFinishedSuspendedOutcome))]
public abstract record SubagentFinishedOutcome
{
    /// <summary>Wire outcome type discriminator.</summary>
    [IgnoreDataMember]
    public abstract string Type { get; }
}

/// <summary>Successful subagent completion outcome (<c>type: "success"</c>).</summary>
[DataContract]
public sealed record SubagentFinishedSuccessOutcome : SubagentFinishedOutcome
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "success";
}

/// <summary>Suspended subagent outcome awaiting interrupts (<c>type: "suspended"</c>).</summary>
[DataContract]
public sealed record SubagentFinishedSuspendedOutcome : SubagentFinishedOutcome
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "suspended";

    /// <summary>Optional identifiers of interrupts suspending the subagent.</summary>
    [DataMember]
    public IReadOnlyList<string>? InterruptIds { get; init; }
}
