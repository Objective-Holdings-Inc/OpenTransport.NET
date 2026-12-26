using System.Collections.Generic;
using System.Runtime.Serialization;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

/// <summary>Input payload for starting or resuming an AG-UI 1.1 agent run.</summary>
[DataContract]
public sealed record RunAgentInput
{
    /// <summary>Conversation thread identifier.</summary>
    [DataMember]
    public required string ThreadId { get; init; }

    /// <summary>Unique identifier for this run.</summary>
    [DataMember]
    public required string RunId { get; init; }

    /// <summary>Optional AG-UI protocol version string.</summary>
    [DataMember]
    public string? ProtocolVersion { get; init; }

    /// <summary>Optional parent run identifier when branching or continuing a prior run.</summary>
    [DataMember]
    public string? ParentRunId { get; init; }

    /// <summary>Optional initial shared state value.</summary>
    [DataMember]
    public JsonNode? State { get; init; }

    /// <summary>Conversation history supplied to the run.</summary>
    [DataMember]
    public required IReadOnlyList<AguiMessage> Messages { get; init; }

    /// <summary>Optional client-supplied tool definitions.</summary>
    [DataMember]
    public IReadOnlyList<Tool>? Tools { get; init; }

    /// <summary>Optional contextual key/value entries.</summary>
    [DataMember]
    public IReadOnlyList<ContextItem>? Context { get; init; }

    /// <summary>Optional opaque forwarded properties.</summary>
    [DataMember]
    public JsonNode? ForwardedProps { get; init; }

    /// <summary>Optional resume entries answering prior interrupts.</summary>
    [DataMember]
    public IReadOnlyList<ResumeEntry>? Resume { get; init; }
}

/// <summary>Base discriminated union for AG-UI 1.1 conversation messages.</summary>
[DataContract]
[KnownType(typeof(DeveloperMessage))]
[KnownType(typeof(SystemMessage))]
[KnownType(typeof(AssistantMessage))]
[KnownType(typeof(UserMessage))]
[KnownType(typeof(ToolMessage))]
[KnownType(typeof(ActivityMessage))]
[KnownType(typeof(ReasoningMessage))]
public abstract record AguiMessage
{
    /// <summary>Unique message identifier.</summary>
    [DataMember]
    public required string Id { get; init; }

    /// <summary>Wire role discriminator for this message.</summary>
    [IgnoreDataMember]
    public abstract string Role { get; }

    /// <summary>Optional subagent run identifier that produced this message.</summary>
    [DataMember]
    public string? SubagentRunId { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Developer instruction message (<c>role: "developer"</c>).</summary>
[DataContract]
public sealed record DeveloperMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "developer";

    /// <summary>Text content of the developer message.</summary>
    [DataMember]
    public required string Content { get; init; }

    /// <summary>Optional author name.</summary>
    [DataMember]
    public string? Name { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>System instruction message (<c>role: "system"</c>).</summary>
[DataContract]
public sealed record SystemMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "system";

    /// <summary>Text content of the system message.</summary>
    [DataMember]
    public required string Content { get; init; }

    /// <summary>Optional author name.</summary>
    [DataMember]
    public string? Name { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>Assistant response message (<c>role: "assistant"</c>).</summary>
[DataContract]
public sealed record AssistantMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "assistant";

    /// <summary>Optional text content produced by the assistant.</summary>
    [DataMember]
    public string? Content { get; init; }

    /// <summary>Optional tool calls requested by the assistant.</summary>
    [DataMember]
    public IReadOnlyList<ToolCall>? ToolCalls { get; init; }

    /// <summary>Optional assistant name.</summary>
    [DataMember]
    public string? Name { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>User input message (<c>role: "user"</c>).</summary>
[DataContract]
public sealed record UserMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "user";

    /// <summary>User content, either a JSON string or an array of content parts.</summary>
    [DataMember]
    public required JsonNode Content { get; init; }

    /// <summary>Optional user name.</summary>
    [DataMember]
    public string? Name { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>Tool result message (<c>role: "tool"</c>).</summary>
[DataContract]
public sealed record ToolMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "tool";

    /// <summary>Tool result content (string, structured value, or array of content parts).</summary>
    [DataMember]
    public required JsonNode Content { get; init; }

    /// <summary>Identifier of the tool call this message responds to.</summary>
    [DataMember]
    public required string ToolCallId { get; init; }

    /// <summary>Optional error text when the tool call failed.</summary>
    [DataMember]
    public string? Error { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>Structured activity message (<c>role: "activity"</c>).</summary>
[DataContract]
public sealed record ActivityMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "activity";

    /// <summary>Application-defined activity type name.</summary>
    [DataMember]
    public required string ActivityType { get; init; }

    /// <summary>Activity state object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public required JsonNode Content { get; init; }
}

/// <summary>Reasoning trace message (<c>role: "reasoning"</c>).</summary>
[DataContract]
public sealed record ReasoningMessage : AguiMessage
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Role => "reasoning";

    /// <summary>Reasoning text content.</summary>
    [DataMember]
    public required string Content { get; init; }

    /// <summary>Optional encrypted reasoning payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }
}

/// <summary>Tool invocation requested by an assistant message.</summary>
[DataContract]
public sealed record ToolCall
{
    /// <summary>Unique tool call identifier.</summary>
    [DataMember]
    public required string Id { get; init; }

    /// <summary>Tool call kind, defaulting to <c>"function"</c>.</summary>
    [DataMember]
    public string Type { get; init; } = "function";

    /// <summary>Function name and serialized JSON arguments.</summary>
    [DataMember]
    public required FunctionCall Function { get; init; }

    /// <summary>Optional encrypted value payload.</summary>
    [DataMember]
    public string? EncryptedValue { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Function invocation details inside a <see cref="ToolCall"/>.</summary>
[DataContract]
public sealed record FunctionCall
{
    /// <summary>Name of the function to invoke.</summary>
    [DataMember]
    public required string Name { get; init; }

    /// <summary>JSON-encoded arguments string.</summary>
    [DataMember]
    public required string Arguments { get; init; }
}

/// <summary>Tool definition advertised by a client or agent.</summary>
[DataContract]
public sealed record Tool
{
    /// <summary>Tool name.</summary>
    [DataMember]
    public required string Name { get; init; }

    /// <summary>Human-readable description of the tool.</summary>
    [DataMember]
    public required string Description { get; init; }

    /// <summary>Optional JSON Schema describing the tool parameters.</summary>
    [DataMember]
    public JsonNode? Parameters { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Contextual description/value pair attached to a <see cref="RunAgentInput"/>.</summary>
[DataContract]
public sealed record ContextItem
{
    /// <summary>Description of what the context entry represents.</summary>
    [DataMember]
    public required string Description { get; init; }

    /// <summary>Context value text.</summary>
    [DataMember]
    public required string Value { get; init; }
}

/// <summary>Human-in-the-loop interrupt emitted when a run pauses for input.</summary>
[DataContract]
public sealed record Interrupt
{
    /// <summary>Unique interrupt identifier.</summary>
    [DataMember]
    public required string Id { get; init; }

    /// <summary>Machine-readable reason for the interrupt.</summary>
    [DataMember]
    public required string Reason { get; init; }

    /// <summary>Optional human-readable prompt message.</summary>
    [DataMember]
    public string? Message { get; init; }

    /// <summary>Optional tool call identifier associated with this interrupt.</summary>
    [DataMember]
    public string? ToolCallId { get; init; }

    /// <summary>Optional JSON Schema object (<see cref="JsonKind.Record"/>) describing the expected response.</summary>
    [DataMember]
    public JsonNode? ResponseSchema { get; init; }

    /// <summary>Optional ISO-8601 expiration timestamp string.</summary>
    [DataMember]
    public string? ExpiresAt { get; init; }

    /// <summary>Optional subagent run identifier that raised the interrupt.</summary>
    [DataMember]
    public string? SubagentRunId { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Client response resuming an interrupted run.</summary>
[DataContract]
public sealed record ResumeEntry
{
    /// <summary>Identifier of the <see cref="Interrupt"/> being answered.</summary>
    [DataMember]
    public required string InterruptId { get; init; }

    /// <summary>Resolution status such as <c>"approved"</c> or <c>"rejected"</c>.</summary>
    [DataMember]
    public required string Status { get; init; }

    /// <summary>Optional structured response payload.</summary>
    [DataMember]
    public JsonNode? Payload { get; init; }

    /// <summary>Optional metadata object (<see cref="JsonKind.Record"/>).</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Token accounting metrics reported on run completion or error.</summary>
[DataContract]
public sealed record TokenUsage
{
    /// <summary>Optional model provider name.</summary>
    [DataMember]
    public string? Provider { get; init; }

    /// <summary>Optional model identifier.</summary>
    [DataMember]
    public string? Model { get; init; }

    /// <summary>Optional count of input tokens.</summary>
    [DataMember]
    public long? InputTokens { get; init; }

    /// <summary>Optional count of output tokens.</summary>
    [DataMember]
    public long? OutputTokens { get; init; }

    /// <summary>Optional total token count.</summary>
    [DataMember]
    public long? TotalTokens { get; init; }

    /// <summary>Optional count of reasoning tokens.</summary>
    [DataMember]
    public long? ReasoningTokens { get; init; }

    /// <summary>Optional count of cached input tokens read.</summary>
    [DataMember]
    public long? CachedInputTokens { get; init; }

    /// <summary>Optional count of input tokens written to cache.</summary>
    [DataMember]
    public long? CacheWriteInputTokens { get; init; }
}

/// <summary>Base discriminated union for multimodal message content parts.</summary>
[DataContract]
[KnownType(typeof(TextPart))]
[KnownType(typeof(ImagePart))]
[KnownType(typeof(AudioPart))]
[KnownType(typeof(VideoPart))]
[KnownType(typeof(DocumentPart))]
public abstract record ContentPart
{
    /// <summary>Wire type discriminator for this content part.</summary>
    [IgnoreDataMember]
    public abstract string Type { get; }

    /// <summary>Optional content part identifier.</summary>
    [DataMember]
    public string? Id { get; init; }

    /// <summary>Optional metadata value.</summary>
    [DataMember]
    public JsonNode? Metadata { get; init; }
}

/// <summary>Plain text content part (<c>type: "text"</c>).</summary>
[DataContract]
public sealed record TextPart : ContentPart
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "text";

    /// <summary>Text content.</summary>
    [DataMember]
    public required string Text { get; init; }
}

/// <summary>Image content part (<c>type: "image"</c>).</summary>
[DataContract]
public sealed record ImagePart : ContentPart
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "image";

    /// <summary>Source referencing the image data.</summary>
    [DataMember]
    public required PartSource Source { get; init; }
}

/// <summary>Audio content part (<c>type: "audio"</c>).</summary>
[DataContract]
public sealed record AudioPart : ContentPart
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "audio";

    /// <summary>Source referencing the audio data.</summary>
    [DataMember]
    public required PartSource Source { get; init; }
}

/// <summary>Video content part (<c>type: "video"</c>).</summary>
[DataContract]
public sealed record VideoPart : ContentPart
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "video";

    /// <summary>Source referencing the video data.</summary>
    [DataMember]
    public required PartSource Source { get; init; }
}

/// <summary>Document content part (<c>type: "document"</c>).</summary>
[DataContract]
public sealed record DocumentPart : ContentPart
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "document";

    /// <summary>Source referencing the document data.</summary>
    [DataMember]
    public required PartSource Source { get; init; }
}

/// <summary>Base discriminated union for multimodal content part sources.</summary>
[DataContract]
[KnownType(typeof(DataSource))]
[KnownType(typeof(UrlSource))]
[KnownType(typeof(FileSource))]
public abstract record PartSource
{
    /// <summary>Wire type discriminator for this source.</summary>
    [IgnoreDataMember]
    public abstract string Type { get; }
}

/// <summary>Inline base64 data source (<c>type: "data"</c>).</summary>
[DataContract]
public sealed record DataSource : PartSource
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "data";

    /// <summary>Base64-encoded content bytes.</summary>
    [DataMember]
    public required string Value { get; init; }

    /// <summary>MIME media type of the data.</summary>
    [DataMember]
    public required string MimeType { get; init; }
}

/// <summary>Remote URL source (<c>type: "url"</c>).</summary>
[DataContract]
public sealed record UrlSource : PartSource
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "url";

    /// <summary>URL string pointing to the content.</summary>
    [DataMember]
    public required string Value { get; init; }

    /// <summary>Optional MIME media type hint.</summary>
    [DataMember]
    public string? MimeType { get; init; }
}

/// <summary>Provider-hosted file reference source (<c>type: "file"</c>).</summary>
[DataContract]
public sealed record FileSource : PartSource
{
    /// <inheritdoc />
    [IgnoreDataMember]
    public override string Type => "file";

    /// <summary>Provider file identifier.</summary>
    [DataMember]
    public required string Value { get; init; }

    /// <summary>Optional provider identifier.</summary>
    [DataMember]
    public string? Provider { get; init; }

    /// <summary>Optional MIME media type hint.</summary>
    [DataMember]
    public string? MimeType { get; init; }
}
