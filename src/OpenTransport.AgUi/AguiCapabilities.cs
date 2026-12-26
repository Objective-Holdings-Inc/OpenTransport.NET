using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Serialization;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

/// <summary>Advertised capabilities of an AG-UI 1.1 agent.</summary>
[DataContract]
public sealed record AgentCapabilities
{
    /// <summary>Agent identity metadata.</summary>
    [DataMember]
    public IdentityCapabilities? Identity { get; init; }

    /// <summary>Supported transport capabilities.</summary>
    [DataMember]
    public TransportCapabilities? Transport { get; init; }

    /// <summary>Tool calling capabilities.</summary>
    [DataMember]
    public ToolsCapabilities? Tools { get; init; }

    /// <summary>Output formatting capabilities.</summary>
    [DataMember]
    public OutputCapabilities? Output { get; init; }

    /// <summary>State management capabilities.</summary>
    [DataMember]
    public StateCapabilities? State { get; init; }

    /// <summary>Multi-agent delegation and handoff capabilities.</summary>
    [DataMember]
    public MultiAgentCapabilities? MultiAgent { get; init; }

    /// <summary>Reasoning stream capabilities.</summary>
    [DataMember]
    public ReasoningCapabilities? Reasoning { get; init; }

    /// <summary>Multimodal input and output capabilities.</summary>
    [DataMember]
    public MultimodalCapabilities? Multimodal { get; init; }

    /// <summary>Code execution and runtime limit capabilities.</summary>
    [DataMember]
    public ExecutionCapabilities? Execution { get; init; }

    /// <summary>Human-in-the-loop interaction capabilities.</summary>
    [DataMember]
    public HumanInTheLoopCapabilities? HumanInTheLoop { get; init; }

    /// <summary>Extension capabilities object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Custom { get; init; }
}

/// <summary>Agent identity and documentation metadata.</summary>
[DataContract]
public sealed record IdentityCapabilities
{
    /// <summary>Human-readable agent name.</summary>
    [DataMember]
    public string? Name { get; init; }

    /// <summary>Agent kind or classification.</summary>
    [DataMember]
    public string? Type { get; init; }

    /// <summary>Summary of what the agent does.</summary>
    [DataMember]
    public string? Description { get; init; }

    /// <summary>Agent implementation version.</summary>
    [DataMember]
    public string? Version { get; init; }

    /// <summary>Provider or vendor identifier.</summary>
    [DataMember]
    public string? Provider { get; init; }

    /// <summary>Documentation URL string.</summary>
    [SuppressMessage(
        "Design",
        "CA1056:URI-like properties should not be strings",
        Justification = "AG-UI 1.1 wire field 'documentationUrl' is a JSON string."
    )]
    [DataMember]
    public string? DocumentationUrl { get; init; }

    /// <summary>Additional identity metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Transport-level features supported by the agent.</summary>
[DataContract]
public sealed record TransportCapabilities
{
    /// <summary>Whether incremental event streaming is supported.</summary>
    [DataMember]
    public bool? Streaming { get; init; }

    /// <summary>Whether WebSocket transport is supported.</summary>
    [DataMember]
    public bool? Websocket { get; init; }

    /// <summary>Whether binary HTTP framing is supported.</summary>
    [DataMember]
    public bool? HttpBinary { get; init; }

    /// <summary>Whether asynchronous push notifications are supported.</summary>
    [DataMember]
    public bool? PushNotifications { get; init; }

    /// <summary>Whether runs can be resumed after disconnection.</summary>
    [DataMember]
    public bool? Resumable { get; init; }
}

/// <summary>Tool invocation capabilities advertised by the agent.</summary>
[DataContract]
public sealed record ToolsCapabilities
{
    /// <summary>Whether tool calling is supported.</summary>
    [DataMember]
    public bool? Supported { get; init; }

    /// <summary>Static tool definitions advertised by the agent.</summary>
    [DataMember]
    public IReadOnlyList<Tool>? Items { get; init; }

    /// <summary>Whether multiple tool calls can be issued in parallel.</summary>
    [DataMember]
    public bool? ParallelCalls { get; init; }

    /// <summary>Whether the client may supply tool definitions per run.</summary>
    [DataMember]
    public bool? ClientProvided { get; init; }
}

/// <summary>Output format capabilities advertised by the agent.</summary>
[DataContract]
public sealed record OutputCapabilities
{
    /// <summary>Whether schema-constrained structured output is supported.</summary>
    [DataMember]
    public bool? StructuredOutput { get; init; }

    /// <summary>MIME types the agent can produce.</summary>
    [DataMember]
    public IReadOnlyList<string>? SupportedMimeTypes { get; init; }
}

/// <summary>State synchronization capabilities advertised by the agent.</summary>
[DataContract]
public sealed record StateCapabilities
{
    /// <summary>Whether full state snapshots are emitted.</summary>
    [DataMember]
    public bool? Snapshots { get; init; }

    /// <summary>Whether RFC 6902 state deltas are emitted.</summary>
    [DataMember]
    public bool? Deltas { get; init; }

    /// <summary>Whether cross-turn memory is supported.</summary>
    [DataMember]
    public bool? Memory { get; init; }

    /// <summary>Whether state persists across sessions.</summary>
    [DataMember]
    public bool? PersistentState { get; init; }
}

/// <summary>Multi-agent orchestration capabilities advertised by the agent.</summary>
[DataContract]
public sealed record MultiAgentCapabilities
{
    /// <summary>Whether multi-agent execution is supported.</summary>
    [DataMember]
    public bool? Supported { get; init; }

    /// <summary>Whether delegation to subagents is supported.</summary>
    [DataMember]
    public bool? Delegation { get; init; }

    /// <summary>Whether control handoffs between agents are supported.</summary>
    [DataMember]
    public bool? Handoffs { get; init; }

    /// <summary>Known subagents that may participate in a run.</summary>
    [DataMember]
    public IReadOnlyList<SubagentInfo>? Subagents { get; init; }
}

/// <summary>Descriptor for a subagent advertised under <see cref="MultiAgentCapabilities"/>.</summary>
[DataContract]
public sealed record SubagentInfo
{
    /// <summary>Subagent name.</summary>
    [DataMember]
    public required string Name { get; init; }

    /// <summary>Optional description of the subagent's role.</summary>
    [DataMember]
    public string? Description { get; init; }
}

/// <summary>Reasoning output capabilities advertised by the agent.</summary>
[DataContract]
public sealed record ReasoningCapabilities
{
    /// <summary>Whether reasoning output is supported.</summary>
    [DataMember]
    public bool? Supported { get; init; }

    /// <summary>Whether reasoning tokens are streamed incrementally.</summary>
    [DataMember]
    public bool? Streaming { get; init; }

    /// <summary>Whether encrypted reasoning payloads are supported.</summary>
    [DataMember]
    public bool? Encrypted { get; init; }
}

/// <summary>Multimodal input and output capabilities advertised by the agent.</summary>
[DataContract]
public sealed record MultimodalCapabilities
{
    /// <summary>Supported multimodal input modalities.</summary>
    [DataMember]
    public MultimodalInputCapabilities? Input { get; init; }

    /// <summary>Supported multimodal output modalities.</summary>
    [DataMember]
    public MultimodalOutputCapabilities? Output { get; init; }
}

/// <summary>Supported multimodal input modalities.</summary>
[DataContract]
public sealed record MultimodalInputCapabilities
{
    /// <summary>Whether image inputs are accepted.</summary>
    [DataMember]
    public bool? Image { get; init; }

    /// <summary>Whether audio inputs are accepted.</summary>
    [DataMember]
    public bool? Audio { get; init; }

    /// <summary>Whether video inputs are accepted.</summary>
    [DataMember]
    public bool? Video { get; init; }

    /// <summary>Whether PDF inputs are accepted.</summary>
    [DataMember]
    public bool? Pdf { get; init; }

    /// <summary>Whether generic file inputs are accepted.</summary>
    [DataMember]
    public bool? File { get; init; }
}

/// <summary>Supported multimodal output modalities.</summary>
[DataContract]
public sealed record MultimodalOutputCapabilities
{
    /// <summary>Whether image outputs can be generated.</summary>
    [DataMember]
    public bool? Image { get; init; }

    /// <summary>Whether audio outputs can be generated.</summary>
    [DataMember]
    public bool? Audio { get; init; }
}

/// <summary>Code execution and runtime bound capabilities.</summary>
[DataContract]
public sealed record ExecutionCapabilities
{
    /// <summary>Whether code execution is supported.</summary>
    [DataMember]
    public bool? CodeExecution { get; init; }

    /// <summary>Whether code execution runs inside a sandbox.</summary>
    [DataMember]
    public bool? Sandboxed { get; init; }

    /// <summary>Maximum number of execution iterations allowed per run.</summary>
    [DataMember]
    public long? MaxIterations { get; init; }

    /// <summary>Maximum execution duration in milliseconds.</summary>
    [DataMember]
    public long? MaxExecutionTime { get; init; }
}

/// <summary>Human-in-the-loop interaction capabilities advertised by the agent.</summary>
[DataContract]
public sealed record HumanInTheLoopCapabilities
{
    /// <summary>Whether human-in-the-loop flows are supported.</summary>
    [DataMember]
    public bool? Supported { get; init; }

    /// <summary>Whether explicit approvals are supported.</summary>
    [DataMember]
    public bool? Approvals { get; init; }

    /// <summary>Whether mid-run interventions are supported.</summary>
    [DataMember]
    public bool? Interventions { get; init; }

    /// <summary>Whether human feedback is supported.</summary>
    [DataMember]
    public bool? Feedback { get; init; }

    /// <summary>Whether structured interrupts are supported.</summary>
    [DataMember]
    public bool? Interrupts { get; init; }

    /// <summary>Whether approvals with modified arguments are supported.</summary>
    [DataMember]
    public bool? ApproveWithEdits { get; init; }
}
