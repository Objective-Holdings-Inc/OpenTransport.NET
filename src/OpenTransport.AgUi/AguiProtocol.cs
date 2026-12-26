using System.Collections.Generic;
using System.Runtime.Serialization;

namespace OpenTransport.AgUi;

/// <summary>Protocol constants for the AG-UI 1.1 draft wire contract.</summary>
public static class AguiProtocol
{
    /// <summary>The AG-UI protocol version carried in-band on run inputs and <c>RUN_STARTED</c> events.</summary>
    public const string Version = "1.1";

    /// <summary>The JSON Schema identifier for the AG-UI 1.1 draft schema.</summary>
    public const string SchemaId = "https://ag-ui.com/spec/draft/schema.json";

    /// <summary>The documentation URL for the AG-UI 1.1 draft schema.</summary>
    public const string SchemaUrl = "https://docs.ag-ui.com/spec/draft/schema.json";

    /// <summary>Maximum container nesting depth enforced by AG-UI codecs and patch operations, matching <c>WireLimits</c>.</summary>
    internal const int MAX_DEPTH = 64;
}

/// <summary>All 31 AG-UI 1.1 draft event type discriminators.</summary>
public static class AguiEventTypes
{
    /// <summary>Discriminator for <see cref="TextMessageStartEvent"/>.</summary>
    public const string TEXT_MESSAGE_START = "TEXT_MESSAGE_START";

    /// <summary>Discriminator for <see cref="TextMessageContentEvent"/>.</summary>
    public const string TEXT_MESSAGE_CONTENT = "TEXT_MESSAGE_CONTENT";

    /// <summary>Discriminator for <see cref="TextMessageEndEvent"/>.</summary>
    public const string TEXT_MESSAGE_END = "TEXT_MESSAGE_END";

    /// <summary>Discriminator for <see cref="TextMessageChunkEvent"/>.</summary>
    public const string TEXT_MESSAGE_CHUNK = "TEXT_MESSAGE_CHUNK";

    /// <summary>Discriminator for <see cref="ToolCallStartEvent"/>.</summary>
    public const string TOOL_CALL_START = "TOOL_CALL_START";

    /// <summary>Discriminator for <see cref="ToolCallArgsEvent"/>.</summary>
    public const string TOOL_CALL_ARGS = "TOOL_CALL_ARGS";

    /// <summary>Discriminator for <see cref="ToolCallEndEvent"/>.</summary>
    public const string TOOL_CALL_END = "TOOL_CALL_END";

    /// <summary>Discriminator for <see cref="ToolCallChunkEvent"/>.</summary>
    public const string TOOL_CALL_CHUNK = "TOOL_CALL_CHUNK";

    /// <summary>Discriminator for <see cref="ToolCallResultEvent"/>.</summary>
    public const string TOOL_CALL_RESULT = "TOOL_CALL_RESULT";

    /// <summary>Discriminator for <see cref="StateSnapshotEvent"/>.</summary>
    public const string STATE_SNAPSHOT = "STATE_SNAPSHOT";

    /// <summary>Discriminator for <see cref="StateDeltaEvent"/>.</summary>
    public const string STATE_DELTA = "STATE_DELTA";

    /// <summary>Discriminator for <see cref="MessagesSnapshotEvent"/>.</summary>
    public const string MESSAGES_SNAPSHOT = "MESSAGES_SNAPSHOT";

    /// <summary>Discriminator for <see cref="ActivitySnapshotEvent"/>.</summary>
    public const string ACTIVITY_SNAPSHOT = "ACTIVITY_SNAPSHOT";

    /// <summary>Discriminator for <see cref="ActivityDeltaEvent"/>.</summary>
    public const string ACTIVITY_DELTA = "ACTIVITY_DELTA";

    /// <summary>Discriminator for <see cref="RawEvent"/>.</summary>
    public const string RAW = "RAW";

    /// <summary>Discriminator for <see cref="CustomEvent"/>.</summary>
    public const string CUSTOM = "CUSTOM";

    /// <summary>Discriminator for <see cref="RunStartedEvent"/>.</summary>
    public const string RUN_STARTED = "RUN_STARTED";

    /// <summary>Discriminator for <see cref="RunFinishedEvent"/>.</summary>
    public const string RUN_FINISHED = "RUN_FINISHED";

    /// <summary>Discriminator for <see cref="RunErrorEvent"/>.</summary>
    public const string RUN_ERROR = "RUN_ERROR";

    /// <summary>Discriminator for <see cref="StepStartedEvent"/>.</summary>
    public const string STEP_STARTED = "STEP_STARTED";

    /// <summary>Discriminator for <see cref="StepFinishedEvent"/>.</summary>
    public const string STEP_FINISHED = "STEP_FINISHED";

    /// <summary>Discriminator for <see cref="ReasoningStartEvent"/>.</summary>
    public const string REASONING_START = "REASONING_START";

    /// <summary>Discriminator for <see cref="ReasoningMessageStartEvent"/>.</summary>
    public const string REASONING_MESSAGE_START = "REASONING_MESSAGE_START";

    /// <summary>Discriminator for <see cref="ReasoningMessageContentEvent"/>.</summary>
    public const string REASONING_MESSAGE_CONTENT = "REASONING_MESSAGE_CONTENT";

    /// <summary>Discriminator for <see cref="ReasoningMessageEndEvent"/>.</summary>
    public const string REASONING_MESSAGE_END = "REASONING_MESSAGE_END";

    /// <summary>Discriminator for <see cref="ReasoningMessageChunkEvent"/>.</summary>
    public const string REASONING_MESSAGE_CHUNK = "REASONING_MESSAGE_CHUNK";

    /// <summary>Discriminator for <see cref="ReasoningEndEvent"/>.</summary>
    public const string REASONING_END = "REASONING_END";

    /// <summary>Discriminator for <see cref="ReasoningEncryptedValueEvent"/>.</summary>
    public const string REASONING_ENCRYPTED_VALUE = "REASONING_ENCRYPTED_VALUE";

    /// <summary>Discriminator for <see cref="SubagentStartedEvent"/>.</summary>
    public const string SUBAGENT_STARTED = "SUBAGENT_STARTED";

    /// <summary>Discriminator for <see cref="SubagentFinishedEvent"/>.</summary>
    public const string SUBAGENT_FINISHED = "SUBAGENT_FINISHED";

    /// <summary>Discriminator for <see cref="SubagentErrorEvent"/>.</summary>
    public const string SUBAGENT_ERROR = "SUBAGENT_ERROR";

    /// <summary>All 31 AG-UI 1.1 draft event type discriminators in specification order.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        TEXT_MESSAGE_START,
        TEXT_MESSAGE_CONTENT,
        TEXT_MESSAGE_END,
        TEXT_MESSAGE_CHUNK,
        TOOL_CALL_START,
        TOOL_CALL_ARGS,
        TOOL_CALL_END,
        TOOL_CALL_CHUNK,
        TOOL_CALL_RESULT,
        STATE_SNAPSHOT,
        STATE_DELTA,
        MESSAGES_SNAPSHOT,
        ACTIVITY_SNAPSHOT,
        ACTIVITY_DELTA,
        RAW,
        CUSTOM,
        RUN_STARTED,
        RUN_FINISHED,
        RUN_ERROR,
        STEP_STARTED,
        STEP_FINISHED,
        REASONING_START,
        REASONING_MESSAGE_START,
        REASONING_MESSAGE_CONTENT,
        REASONING_MESSAGE_END,
        REASONING_MESSAGE_CHUNK,
        REASONING_END,
        REASONING_ENCRYPTED_VALUE,
        SUBAGENT_STARTED,
        SUBAGENT_FINISHED,
        SUBAGENT_ERROR,
    ];
}

/// <summary>Acknowledgement returned by control operations such as run cancellation.</summary>
[DataContract]
public sealed record AguiAck
{
    /// <summary>Whether the requested operation succeeded.</summary>
    [DataMember]
    public bool Ok { get; init; } = true;
}

/// <summary>Empty contract payload for parameterless operations.</summary>
[DataContract]
public sealed record AguiEmpty;

/// <summary>Request payload for cancelling an active AG-UI run.</summary>
[DataContract]
public sealed record CancelRunRequest
{
    /// <summary>Identifier of the run to cancel.</summary>
    [DataMember]
    public required string RunId { get; init; }
}
