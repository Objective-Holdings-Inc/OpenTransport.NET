using System;
using System.Collections.Generic;
using System.IO;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

public static partial class AguiJsonCodec
{
    /// <summary>Converts a <see cref="RunAgentInput"/> into its AG-UI 1.1 <see cref="JsonNode"/> representation.</summary>
    /// <param name="input">The run input to convert.</param>
    /// <returns>An immutable <see cref="JsonNode"/> of kind <see cref="JsonKind.Record"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is <see langword="null"/>.</exception>
    public static JsonNode ToJsonNode(RunAgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "threadId", input.ThreadId);
        AddRequiredString(members, "runId", input.RunId);
        AddOptionalString(members, "protocolVersion", input.ProtocolVersion);
        AddOptionalString(members, "parentRunId", input.ParentRunId);
        AddOptionalNode(members, "state", input.State);
        members.Add(new KeyValuePair<string, JsonNode>("messages", MessageListToJsonNode(input.Messages)));

        if (input.Tools is not null)
        {
            members.Add(new KeyValuePair<string, JsonNode>("tools", ToolListToJsonNode(input.Tools)));
        }

        if (input.Context is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>("context", ContextListToJsonNode(input.Context))
            );
        }

        AddOptionalNode(members, "forwardedProps", input.ForwardedProps);
        if (input.Resume is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>("resume", ResumeListToJsonNode(input.Resume))
            );
        }

        return BuildObject(members);
    }

    /// <summary>Decodes a <see cref="RunAgentInput"/> from an immutable <see cref="JsonNode"/>.</summary>
    /// <param name="node">The JSON object node.</param>
    /// <returns>The decoded <see cref="RunAgentInput"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The node is malformed, missing required fields, or contains an unknown message role.</exception>
    public static RunAgentInput DecodeInputFromJsonNode(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (TryDecodeInputFromJsonNode(node, out var input) && input is not null)
        {
            return input;
        }

        throw new InvalidDataException("AG-UI run input contains an unknown message role.");
    }

    /// <summary>Converts an <see cref="AgentCapabilities"/> record into its AG-UI 1.1 <see cref="JsonNode"/> representation.</summary>
    /// <param name="capabilities">The capabilities to convert.</param>
    /// <returns>An immutable <see cref="JsonNode"/> of kind <see cref="JsonKind.Record"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="capabilities"/> is <see langword="null"/>.</exception>
    public static JsonNode ToJsonNode(AgentCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var members = new List<KeyValuePair<string, JsonNode>>();
        if (capabilities.Identity is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "identity",
                    IdentityCapabilitiesToJsonNode(capabilities.Identity)
                )
            );
        }

        if (capabilities.Transport is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "transport",
                    TransportCapabilitiesToJsonNode(capabilities.Transport)
                )
            );
        }

        if (capabilities.Tools is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "tools",
                    ToolsCapabilitiesToJsonNode(capabilities.Tools)
                )
            );
        }

        if (capabilities.Output is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "output",
                    OutputCapabilitiesToJsonNode(capabilities.Output)
                )
            );
        }

        if (capabilities.State is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "state",
                    StateCapabilitiesToJsonNode(capabilities.State)
                )
            );
        }

        if (capabilities.MultiAgent is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "multiAgent",
                    MultiAgentCapabilitiesToJsonNode(capabilities.MultiAgent)
                )
            );
        }

        if (capabilities.Reasoning is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "reasoning",
                    ReasoningCapabilitiesToJsonNode(capabilities.Reasoning)
                )
            );
        }

        if (capabilities.Multimodal is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "multimodal",
                    MultimodalCapabilitiesToJsonNode(capabilities.Multimodal)
                )
            );
        }

        if (capabilities.Execution is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "execution",
                    ExecutionCapabilitiesToJsonNode(capabilities.Execution)
                )
            );
        }

        if (capabilities.HumanInTheLoop is not null)
        {
            members.Add(
                new KeyValuePair<string, JsonNode>(
                    "humanInTheLoop",
                    HumanInTheLoopCapabilitiesToJsonNode(capabilities.HumanInTheLoop)
                )
            );
        }

        AddOptionalRecord(members, "custom", capabilities.Custom);
        return BuildObject(members);
    }

    /// <summary>Decodes an <see cref="AgentCapabilities"/> record from an immutable <see cref="JsonNode"/>.</summary>
    /// <param name="node">The JSON object node.</param>
    /// <returns>The decoded <see cref="AgentCapabilities"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The node is not a JSON object or contains invalid field types.</exception>
    public static AgentCapabilities DecodeCapabilitiesFromJsonNode(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        RequireRecord(node, "capabilities");

        var identityNode = GetOptionalRecord(node, "identity");
        var transportNode = GetOptionalRecord(node, "transport");
        var toolsNode = GetOptionalRecord(node, "tools");
        var outputNode = GetOptionalRecord(node, "output");
        var stateNode = GetOptionalRecord(node, "state");
        var multiAgentNode = GetOptionalRecord(node, "multiAgent");
        var reasoningNode = GetOptionalRecord(node, "reasoning");
        var multimodalNode = GetOptionalRecord(node, "multimodal");
        var executionNode = GetOptionalRecord(node, "execution");
        var hitlNode = GetOptionalRecord(node, "humanInTheLoop");

        return new AgentCapabilities
        {
            Identity = identityNode is null ? null : DecodeIdentityCapabilities(identityNode),
            Transport = transportNode is null ? null : DecodeTransportCapabilities(transportNode),
            Tools = toolsNode is null ? null : DecodeToolsCapabilities(toolsNode),
            Output = outputNode is null ? null : DecodeOutputCapabilities(outputNode),
            State = stateNode is null ? null : DecodeStateCapabilities(stateNode),
            MultiAgent = multiAgentNode is null ? null : DecodeMultiAgentCapabilities(multiAgentNode),
            Reasoning = reasoningNode is null ? null : DecodeReasoningCapabilities(reasoningNode),
            Multimodal = multimodalNode is null ? null : DecodeMultimodalCapabilities(multimodalNode),
            Execution = executionNode is null ? null : DecodeExecutionCapabilities(executionNode),
            HumanInTheLoop = hitlNode is null ? null : DecodeHumanInTheLoopCapabilities(hitlNode),
            Custom = GetOptionalRecord(node, "custom"),
        };
    }

    /// <summary>Converts a <see cref="ContentPart"/> into its AG-UI 1.1 <see cref="JsonNode"/> representation.</summary>
    /// <param name="part">The content part to convert.</param>
    /// <returns>An immutable <see cref="JsonNode"/> of kind <see cref="JsonKind.Record"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="part"/> is <see langword="null"/>.</exception>
    public static JsonNode ToJsonNode(ContentPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "type", part.Type);
        AddOptionalString(members, "id", part.Id);
        AddOptionalNode(members, "metadata", part.Metadata);

        switch (part)
        {
            case TextPart text:
                AddRequiredString(members, "text", text.Text);
                break;
            case ImagePart image:
                members.Add(new KeyValuePair<string, JsonNode>("source", ToJsonNode(image.Source)));
                break;
            case AudioPart audio:
                members.Add(new KeyValuePair<string, JsonNode>("source", ToJsonNode(audio.Source)));
                break;
            case VideoPart video:
                members.Add(new KeyValuePair<string, JsonNode>("source", ToJsonNode(video.Source)));
                break;
            case DocumentPart doc:
                members.Add(new KeyValuePair<string, JsonNode>("source", ToJsonNode(doc.Source)));
                break;
            default:
                throw new InvalidDataException($"Unsupported ContentPart '{part.GetType().Name}'.");
        }

        return BuildObject(members);
    }

    /// <summary>Decodes a <see cref="ContentPart"/> from an immutable <see cref="JsonNode"/>.</summary>
    /// <param name="node">The JSON object node.</param>
    /// <returns>The decoded <see cref="ContentPart"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The node is malformed or carries an unknown content part type.</exception>
    public static ContentPart DecodeContentPartFromJsonNode(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        RequireRecord(node, "contentPart");
        var type = GetRequiredString(node, "type");
        var id = GetOptionalString(node, "id");
        var metadata = GetOptionalNode(node, "metadata");

        return type switch
        {
            "text" => new TextPart
            {
                Id = id,
                Metadata = metadata,
                Text = GetRequiredString(node, "text"),
            },
            "image" => new ImagePart
            {
                Id = id,
                Metadata = metadata,
                Source = DecodePartSourceFromJsonNode(GetRequiredRecord(node, "source")),
            },
            "audio" => new AudioPart
            {
                Id = id,
                Metadata = metadata,
                Source = DecodePartSourceFromJsonNode(GetRequiredRecord(node, "source")),
            },
            "video" => new VideoPart
            {
                Id = id,
                Metadata = metadata,
                Source = DecodePartSourceFromJsonNode(GetRequiredRecord(node, "source")),
            },
            "document" => new DocumentPart
            {
                Id = id,
                Metadata = metadata,
                Source = DecodePartSourceFromJsonNode(GetRequiredRecord(node, "source")),
            },
            _ => throw new InvalidDataException($"Unknown AG-UI content part type '{type}'."),
        };
    }

    /// <summary>Converts a <see cref="PartSource"/> into its AG-UI 1.1 <see cref="JsonNode"/> representation.</summary>
    /// <param name="source">The part source to convert.</param>
    /// <returns>An immutable <see cref="JsonNode"/> of kind <see cref="JsonKind.Record"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    public static JsonNode ToJsonNode(PartSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "type", source.Type);

        switch (source)
        {
            case DataSource data:
                AddRequiredString(members, "value", data.Value);
                AddRequiredString(members, "mimeType", data.MimeType);
                break;
            case UrlSource url:
                AddRequiredString(members, "value", url.Value);
                AddOptionalString(members, "mimeType", url.MimeType);
                break;
            case FileSource file:
                AddRequiredString(members, "value", file.Value);
                AddOptionalString(members, "provider", file.Provider);
                AddOptionalString(members, "mimeType", file.MimeType);
                break;
            default:
                throw new InvalidDataException($"Unsupported PartSource '{source.GetType().Name}'.");
        }

        return BuildObject(members);
    }

    /// <summary>Decodes a <see cref="PartSource"/> from an immutable <see cref="JsonNode"/>.</summary>
    /// <param name="node">The JSON object node.</param>
    /// <returns>The decoded <see cref="PartSource"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The node is malformed or carries an unknown part source type.</exception>
    public static PartSource DecodePartSourceFromJsonNode(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        RequireRecord(node, "source");
        var type = GetRequiredString(node, "type");

        return type switch
        {
            "data" => new DataSource
            {
                Value = GetRequiredString(node, "value"),
                MimeType = GetRequiredString(node, "mimeType"),
            },
            "url" => new UrlSource
            {
                Value = GetRequiredString(node, "value"),
                MimeType = GetOptionalString(node, "mimeType"),
            },
            "file" => new FileSource
            {
                Value = GetRequiredString(node, "value"),
                Provider = GetOptionalString(node, "provider"),
                MimeType = GetOptionalString(node, "mimeType"),
            },
            _ => throw new InvalidDataException($"Unknown AG-UI part source type '{type}'."),
        };
    }

    private static bool TryDecodeInputFromJsonNode(JsonNode node, out RunAgentInput? input)
    {
        RequireRecord(node, "input");
        if (!TryDecodeMessageList(GetRequiredNode(node, "messages"), out var messages))
        {
            input = null;
            return false;
        }

        input = new RunAgentInput
        {
            ThreadId = GetRequiredString(node, "threadId"),
            RunId = GetRequiredString(node, "runId"),
            ProtocolVersion = GetOptionalString(node, "protocolVersion"),
            ParentRunId = GetOptionalString(node, "parentRunId"),
            State = GetOptionalNode(node, "state"),
            Messages = messages!,
            Tools = DecodeOptionalToolList(node, "tools"),
            Context = DecodeOptionalContextList(node),
            ForwardedProps = GetOptionalNode(node, "forwardedProps"),
            Resume = DecodeOptionalResumeList(node),
        };
        return true;
    }

    private static JsonNode MessageListToJsonNode(IReadOnlyList<AguiMessage> messages)
    {
        if (messages is null)
        {
            throw new InvalidDataException("AG-UI messages list cannot be null.");
        }

        var items = new JsonNode[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            items[i] = MessageToJsonNode(messages[i]);
        }

        return JsonNode.FromArray(items);
    }

    private static JsonNode MessageToJsonNode(AguiMessage message)
    {
        if (message is null)
        {
            throw new InvalidDataException("AG-UI message cannot be null.");
        }

        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "id", message.Id);
        AddRequiredString(members, "role", message.Role);
        AddOptionalString(members, "subagentRunId", message.SubagentRunId);
        AddOptionalRecord(members, "metadata", message.Metadata);

        switch (message)
        {
            case DeveloperMessage m:
                AddRequiredString(members, "content", m.Content);
                AddOptionalString(members, "name", m.Name);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            case SystemMessage m:
                AddRequiredString(members, "content", m.Content);
                AddOptionalString(members, "name", m.Name);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            case AssistantMessage m:
                AddOptionalString(members, "content", m.Content);
                if (m.ToolCalls is not null)
                {
                    members.Add(
                        new KeyValuePair<string, JsonNode>(
                            "toolCalls",
                            ToolCallListToJsonNode(m.ToolCalls)
                        )
                    );
                }

                AddOptionalString(members, "name", m.Name);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            case UserMessage m:
                members.Add(new KeyValuePair<string, JsonNode>("content", m.Content ?? JsonNode.Null));
                AddOptionalString(members, "name", m.Name);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            case ToolMessage m:
                members.Add(new KeyValuePair<string, JsonNode>("content", m.Content ?? JsonNode.Null));
                AddRequiredString(members, "toolCallId", m.ToolCallId);
                AddOptionalString(members, "error", m.Error);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            case ActivityMessage m:
                AddRequiredString(members, "activityType", m.ActivityType);
                AddRequiredRecord(members, "content", m.Content);
                break;
            case ReasoningMessage m:
                AddRequiredString(members, "content", m.Content);
                AddOptionalString(members, "encryptedValue", m.EncryptedValue);
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported AG-UI message '{message.GetType().Name}'."
                );
        }

        return BuildObject(members);
    }

    private static bool TryDecodeMessageList(JsonNode node, out AguiMessage[]? messages)
    {
        if (node.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'messages' must be an array.");
        }

        var items = node.Items;
        var list = new AguiMessage[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            if (!TryDecodeMessage(items[i], out var message) || message is null)
            {
                messages = null;
                return false;
            }

            list[i] = message;
        }

        messages = list;
        return true;
    }

    private static bool TryDecodeMessage(JsonNode node, out AguiMessage? message)
    {
        RequireRecord(node, "message");
        var id = GetRequiredString(node, "id");
        var role = GetRequiredString(node, "role");
        var subagentRunId = GetOptionalString(node, "subagentRunId");
        var metadata = GetOptionalRecord(node, "metadata");

        switch (role)
        {
            case "developer":
                message = new DeveloperMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetRequiredString(node, "content"),
                    Name = GetOptionalString(node, "name"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            case "system":
                message = new SystemMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetRequiredString(node, "content"),
                    Name = GetOptionalString(node, "name"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            case "assistant":
                message = new AssistantMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetOptionalString(node, "content"),
                    ToolCalls = DecodeOptionalToolCallList(node),
                    Name = GetOptionalString(node, "name"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            case "user":
                message = new UserMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetRequiredNode(node, "content"),
                    Name = GetOptionalString(node, "name"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            case "tool":
                message = new ToolMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetRequiredNode(node, "content"),
                    ToolCallId = GetRequiredString(node, "toolCallId"),
                    Error = GetOptionalString(node, "error"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            case "activity":
                message = new ActivityMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    ActivityType = GetRequiredString(node, "activityType"),
                    Content = GetRequiredRecord(node, "content"),
                };
                return true;
            case "reasoning":
                message = new ReasoningMessage
                {
                    Id = id,
                    SubagentRunId = subagentRunId,
                    Metadata = metadata,
                    Content = GetRequiredString(node, "content"),
                    EncryptedValue = GetOptionalString(node, "encryptedValue"),
                };
                return true;
            default:
                message = null;
                return false;
        }
    }

    private static JsonNode ToolCallListToJsonNode(IReadOnlyList<ToolCall> toolCalls)
    {
        var items = new JsonNode[toolCalls.Count];
        for (var i = 0; i < toolCalls.Count; i++)
        {
            var tc = toolCalls[i];
            if (tc is null || tc.Function is null)
            {
                throw new InvalidDataException("AG-UI toolCall and function are required.");
            }

            var fnMembers = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(fnMembers, "name", tc.Function.Name);
            AddRequiredString(fnMembers, "arguments", tc.Function.Arguments);

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(members, "id", tc.Id);
            AddRequiredString(members, "type", tc.Type);
            members.Add(new KeyValuePair<string, JsonNode>("function", BuildObject(fnMembers)));
            AddOptionalString(members, "encryptedValue", tc.EncryptedValue);
            AddOptionalRecord(members, "metadata", tc.Metadata);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static ToolCall[]? DecodeOptionalToolCallList(JsonNode record)
    {
        if (
            !TryGetMember(record, "toolCalls", out var value)
            || value is null
            || value.Kind == JsonKind.Null
        )
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'toolCalls' must be an array.");
        }

        var items = value.Items;
        var list = new ToolCall[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var tc = items[i];
            RequireRecord(tc, "toolCall");
            var fn = GetRequiredRecord(tc, "function");
            list[i] = new ToolCall
            {
                Id = GetRequiredString(tc, "id"),
                Type = GetOptionalString(tc, "type") ?? "function",
                Function = new FunctionCall
                {
                    Name = GetRequiredString(fn, "name"),
                    Arguments = GetRequiredString(fn, "arguments"),
                },
                EncryptedValue = GetOptionalString(tc, "encryptedValue"),
                Metadata = GetOptionalRecord(tc, "metadata"),
            };
        }

        return list;
    }

    private static JsonNode ToolListToJsonNode(IReadOnlyList<Tool> tools)
    {
        var items = new JsonNode[tools.Count];
        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i];
            if (tool is null)
            {
                throw new InvalidDataException("AG-UI tool cannot be null.");
            }

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(members, "name", tool.Name);
            AddRequiredString(members, "description", tool.Description);
            AddOptionalNode(members, "parameters", tool.Parameters);
            AddOptionalRecord(members, "metadata", tool.Metadata);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static Tool[]? DecodeOptionalToolList(JsonNode record, string key)
    {
        if (
            !TryGetMember(record, key, out var value)
            || value is null
            || value.Kind == JsonKind.Null
        )
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be an array.");
        }

        var items = value.Items;
        var list = new Tool[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            RequireRecord(item, "tool");
            list[i] = new Tool
            {
                Name = GetRequiredString(item, "name"),
                Description = GetRequiredString(item, "description"),
                Parameters = GetOptionalNode(item, "parameters"),
                Metadata = GetOptionalRecord(item, "metadata"),
            };
        }

        return list;
    }

    private static JsonNode ContextListToJsonNode(IReadOnlyList<ContextItem> context)
    {
        var items = new JsonNode[context.Count];
        for (var i = 0; i < context.Count; i++)
        {
            var item = context[i];
            if (item is null)
            {
                throw new InvalidDataException("AG-UI context item cannot be null.");
            }

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(members, "description", item.Description);
            AddRequiredString(members, "value", item.Value);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static ContextItem[]? DecodeOptionalContextList(JsonNode record)
    {
        if (
            !TryGetMember(record, "context", out var value)
            || value is null
            || value.Kind == JsonKind.Null
        )
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'context' must be an array.");
        }

        var items = value.Items;
        var list = new ContextItem[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            RequireRecord(item, "contextItem");
            list[i] = new ContextItem
            {
                Description = GetRequiredString(item, "description"),
                Value = GetRequiredString(item, "value"),
            };
        }

        return list;
    }

    private static JsonNode InterruptListToJsonNode(IReadOnlyList<Interrupt> interrupts)
    {
        if (interrupts is null)
        {
            throw new InvalidDataException("AG-UI interrupts list cannot be null.");
        }

        var items = new JsonNode[interrupts.Count];
        for (var i = 0; i < interrupts.Count; i++)
        {
            var item = interrupts[i];
            if (item is null)
            {
                throw new InvalidDataException("AG-UI interrupt cannot be null.");
            }

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(members, "id", item.Id);
            AddRequiredString(members, "reason", item.Reason);
            AddOptionalString(members, "message", item.Message);
            AddOptionalString(members, "toolCallId", item.ToolCallId);
            AddOptionalRecord(members, "responseSchema", item.ResponseSchema);
            AddOptionalString(members, "expiresAt", item.ExpiresAt);
            AddOptionalString(members, "subagentRunId", item.SubagentRunId);
            AddOptionalRecord(members, "metadata", item.Metadata);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static Interrupt[] DecodeInterruptList(JsonNode node)
    {
        if (node.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'interrupts' must be an array.");
        }

        var items = node.Items;
        var list = new Interrupt[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            RequireRecord(item, "interrupt");
            list[i] = new Interrupt
            {
                Id = GetRequiredString(item, "id"),
                Reason = GetRequiredString(item, "reason"),
                Message = GetOptionalString(item, "message"),
                ToolCallId = GetOptionalString(item, "toolCallId"),
                ResponseSchema = GetOptionalRecord(item, "responseSchema"),
                ExpiresAt = GetOptionalString(item, "expiresAt"),
                SubagentRunId = GetOptionalString(item, "subagentRunId"),
                Metadata = GetOptionalRecord(item, "metadata"),
            };
        }

        return list;
    }

    private static JsonNode ResumeListToJsonNode(IReadOnlyList<ResumeEntry> resume)
    {
        var items = new JsonNode[resume.Count];
        for (var i = 0; i < resume.Count; i++)
        {
            var entry = resume[i];
            if (entry is null)
            {
                throw new InvalidDataException("AG-UI resume entry cannot be null.");
            }

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddRequiredString(members, "interruptId", entry.InterruptId);
            AddRequiredString(members, "status", entry.Status);
            AddOptionalNode(members, "payload", entry.Payload);
            AddOptionalRecord(members, "metadata", entry.Metadata);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static ResumeEntry[]? DecodeOptionalResumeList(JsonNode record)
    {
        if (
            !TryGetMember(record, "resume", out var value)
            || value is null
            || value.Kind == JsonKind.Null
        )
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'resume' must be an array.");
        }

        var items = value.Items;
        var list = new ResumeEntry[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            RequireRecord(item, "resumeEntry");
            list[i] = new ResumeEntry
            {
                InterruptId = GetRequiredString(item, "interruptId"),
                Status = GetRequiredString(item, "status"),
                Payload = GetOptionalNode(item, "payload"),
                Metadata = GetOptionalRecord(item, "metadata"),
            };
        }

        return list;
    }

    private static JsonNode UsageListToJsonNode(IReadOnlyList<TokenUsage> usage)
    {
        var items = new JsonNode[usage.Count];
        for (var i = 0; i < usage.Count; i++)
        {
            var entry = usage[i];
            if (entry is null)
            {
                throw new InvalidDataException("AG-UI token usage entry cannot be null.");
            }

            var members = new List<KeyValuePair<string, JsonNode>>();
            AddOptionalString(members, "provider", entry.Provider);
            AddOptionalString(members, "model", entry.Model);
            AddOptionalLong(members, "inputTokens", entry.InputTokens);
            AddOptionalLong(members, "outputTokens", entry.OutputTokens);
            AddOptionalLong(members, "totalTokens", entry.TotalTokens);
            AddOptionalLong(members, "reasoningTokens", entry.ReasoningTokens);
            AddOptionalLong(members, "cachedInputTokens", entry.CachedInputTokens);
            AddOptionalLong(members, "cacheWriteInputTokens", entry.CacheWriteInputTokens);
            items[i] = BuildObject(members);
        }

        return JsonNode.FromArray(items);
    }

    private static TokenUsage[]? DecodeOptionalUsageList(JsonNode record)
    {
        if (
            !TryGetMember(record, "usage", out var value)
            || value is null
            || value.Kind == JsonKind.Null
        )
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI 'usage' must be an array.");
        }

        var items = value.Items;
        var list = new TokenUsage[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            RequireRecord(item, "tokenUsage");
            list[i] = new TokenUsage
            {
                Provider = GetOptionalString(item, "provider"),
                Model = GetOptionalString(item, "model"),
                InputTokens = GetOptionalLong(item, "inputTokens"),
                OutputTokens = GetOptionalLong(item, "outputTokens"),
                TotalTokens = GetOptionalLong(item, "totalTokens"),
                ReasoningTokens = GetOptionalLong(item, "reasoningTokens"),
                CachedInputTokens = GetOptionalLong(item, "cachedInputTokens"),
                CacheWriteInputTokens = GetOptionalLong(item, "cacheWriteInputTokens"),
            };
        }

        return list;
    }

    private static JsonNode IdentityCapabilitiesToJsonNode(IdentityCapabilities identity)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalString(members, "name", identity.Name);
        AddOptionalString(members, "type", identity.Type);
        AddOptionalString(members, "description", identity.Description);
        AddOptionalString(members, "version", identity.Version);
        AddOptionalString(members, "provider", identity.Provider);
        AddOptionalString(members, "documentationUrl", identity.DocumentationUrl);
        AddOptionalRecord(members, "metadata", identity.Metadata);
        return BuildObject(members);
    }

    private static IdentityCapabilities DecodeIdentityCapabilities(JsonNode node) =>
        new()
        {
            Name = GetOptionalString(node, "name"),
            Type = GetOptionalString(node, "type"),
            Description = GetOptionalString(node, "description"),
            Version = GetOptionalString(node, "version"),
            Provider = GetOptionalString(node, "provider"),
            DocumentationUrl = GetOptionalString(node, "documentationUrl"),
            Metadata = GetOptionalRecord(node, "metadata"),
        };

    private static JsonNode TransportCapabilitiesToJsonNode(TransportCapabilities transport)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "streaming", transport.Streaming);
        AddOptionalBool(members, "websocket", transport.Websocket);
        AddOptionalBool(members, "httpBinary", transport.HttpBinary);
        AddOptionalBool(members, "pushNotifications", transport.PushNotifications);
        AddOptionalBool(members, "resumable", transport.Resumable);
        return BuildObject(members);
    }

    private static TransportCapabilities DecodeTransportCapabilities(JsonNode node) =>
        new()
        {
            Streaming = GetOptionalBool(node, "streaming"),
            Websocket = GetOptionalBool(node, "websocket"),
            HttpBinary = GetOptionalBool(node, "httpBinary"),
            PushNotifications = GetOptionalBool(node, "pushNotifications"),
            Resumable = GetOptionalBool(node, "resumable"),
        };

    private static JsonNode ToolsCapabilitiesToJsonNode(ToolsCapabilities tools)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "supported", tools.Supported);
        if (tools.Items is not null)
        {
            members.Add(new KeyValuePair<string, JsonNode>("items", ToolListToJsonNode(tools.Items)));
        }

        AddOptionalBool(members, "parallelCalls", tools.ParallelCalls);
        AddOptionalBool(members, "clientProvided", tools.ClientProvided);
        return BuildObject(members);
    }

    private static ToolsCapabilities DecodeToolsCapabilities(JsonNode node) =>
        new()
        {
            Supported = GetOptionalBool(node, "supported"),
            Items = DecodeOptionalToolList(node, "items"),
            ParallelCalls = GetOptionalBool(node, "parallelCalls"),
            ClientProvided = GetOptionalBool(node, "clientProvided"),
        };

    private static JsonNode OutputCapabilitiesToJsonNode(OutputCapabilities output)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "structuredOutput", output.StructuredOutput);
        AddOptionalStringList(members, "supportedMimeTypes", output.SupportedMimeTypes);
        return BuildObject(members);
    }

    private static OutputCapabilities DecodeOutputCapabilities(JsonNode node) =>
        new()
        {
            StructuredOutput = GetOptionalBool(node, "structuredOutput"),
            SupportedMimeTypes = GetOptionalStringList(node, "supportedMimeTypes"),
        };

    private static JsonNode StateCapabilitiesToJsonNode(StateCapabilities state)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "snapshots", state.Snapshots);
        AddOptionalBool(members, "deltas", state.Deltas);
        AddOptionalBool(members, "memory", state.Memory);
        AddOptionalBool(members, "persistentState", state.PersistentState);
        return BuildObject(members);
    }

    private static StateCapabilities DecodeStateCapabilities(JsonNode node) =>
        new()
        {
            Snapshots = GetOptionalBool(node, "snapshots"),
            Deltas = GetOptionalBool(node, "deltas"),
            Memory = GetOptionalBool(node, "memory"),
            PersistentState = GetOptionalBool(node, "persistentState"),
        };

    private static JsonNode MultiAgentCapabilitiesToJsonNode(MultiAgentCapabilities multiAgent)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "supported", multiAgent.Supported);
        AddOptionalBool(members, "delegation", multiAgent.Delegation);
        AddOptionalBool(members, "handoffs", multiAgent.Handoffs);
        if (multiAgent.Subagents is not null)
        {
            var items = new JsonNode[multiAgent.Subagents.Count];
            for (var i = 0; i < multiAgent.Subagents.Count; i++)
            {
                var sub = multiAgent.Subagents[i];
                if (sub is null)
                {
                    throw new InvalidDataException("AG-UI subagent info cannot be null.");
                }

                var subMembers = new List<KeyValuePair<string, JsonNode>>();
                AddRequiredString(subMembers, "name", sub.Name);
                AddOptionalString(subMembers, "description", sub.Description);
                items[i] = BuildObject(subMembers);
            }

            members.Add(new KeyValuePair<string, JsonNode>("subagents", JsonNode.FromArray(items)));
        }

        return BuildObject(members);
    }

    private static MultiAgentCapabilities DecodeMultiAgentCapabilities(JsonNode node)
    {
        SubagentInfo[]? subagents = null;
        if (
            TryGetMember(node, "subagents", out var subNode)
            && subNode is not null
            && subNode.Kind != JsonKind.Null
        )
        {
            if (subNode.Kind != JsonKind.Array)
            {
                throw new InvalidDataException("AG-UI 'subagents' must be an array.");
            }

            var items = subNode.Items;
            subagents = new SubagentInfo[items.Length];
            for (var i = 0; i < items.Length; i++)
            {
                RequireRecord(items[i], "subagentInfo");
                subagents[i] = new SubagentInfo
                {
                    Name = GetRequiredString(items[i], "name"),
                    Description = GetOptionalString(items[i], "description"),
                };
            }
        }

        return new MultiAgentCapabilities
        {
            Supported = GetOptionalBool(node, "supported"),
            Delegation = GetOptionalBool(node, "delegation"),
            Handoffs = GetOptionalBool(node, "handoffs"),
            Subagents = subagents,
        };
    }

    private static JsonNode ReasoningCapabilitiesToJsonNode(ReasoningCapabilities reasoning)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "supported", reasoning.Supported);
        AddOptionalBool(members, "streaming", reasoning.Streaming);
        AddOptionalBool(members, "encrypted", reasoning.Encrypted);
        return BuildObject(members);
    }

    private static ReasoningCapabilities DecodeReasoningCapabilities(JsonNode node) =>
        new()
        {
            Supported = GetOptionalBool(node, "supported"),
            Streaming = GetOptionalBool(node, "streaming"),
            Encrypted = GetOptionalBool(node, "encrypted"),
        };

    private static JsonNode MultimodalCapabilitiesToJsonNode(MultimodalCapabilities multimodal)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        if (multimodal.Input is not null)
        {
            var inputMembers = new List<KeyValuePair<string, JsonNode>>();
            AddOptionalBool(inputMembers, "image", multimodal.Input.Image);
            AddOptionalBool(inputMembers, "audio", multimodal.Input.Audio);
            AddOptionalBool(inputMembers, "video", multimodal.Input.Video);
            AddOptionalBool(inputMembers, "pdf", multimodal.Input.Pdf);
            AddOptionalBool(inputMembers, "file", multimodal.Input.File);
            members.Add(new KeyValuePair<string, JsonNode>("input", BuildObject(inputMembers)));
        }

        if (multimodal.Output is not null)
        {
            var outputMembers = new List<KeyValuePair<string, JsonNode>>();
            AddOptionalBool(outputMembers, "image", multimodal.Output.Image);
            AddOptionalBool(outputMembers, "audio", multimodal.Output.Audio);
            members.Add(new KeyValuePair<string, JsonNode>("output", BuildObject(outputMembers)));
        }

        return BuildObject(members);
    }

    private static MultimodalCapabilities DecodeMultimodalCapabilities(JsonNode node)
    {
        var inputNode = GetOptionalRecord(node, "input");
        var outputNode = GetOptionalRecord(node, "output");
        return new MultimodalCapabilities
        {
            Input = inputNode is null
                ? null
                : new MultimodalInputCapabilities
                {
                    Image = GetOptionalBool(inputNode, "image"),
                    Audio = GetOptionalBool(inputNode, "audio"),
                    Video = GetOptionalBool(inputNode, "video"),
                    Pdf = GetOptionalBool(inputNode, "pdf"),
                    File = GetOptionalBool(inputNode, "file"),
                },
            Output = outputNode is null
                ? null
                : new MultimodalOutputCapabilities
                {
                    Image = GetOptionalBool(outputNode, "image"),
                    Audio = GetOptionalBool(outputNode, "audio"),
                },
        };
    }

    private static JsonNode ExecutionCapabilitiesToJsonNode(ExecutionCapabilities execution)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "codeExecution", execution.CodeExecution);
        AddOptionalBool(members, "sandboxed", execution.Sandboxed);
        AddOptionalLong(members, "maxIterations", execution.MaxIterations);
        AddOptionalLong(members, "maxExecutionTime", execution.MaxExecutionTime);
        return BuildObject(members);
    }

    private static ExecutionCapabilities DecodeExecutionCapabilities(JsonNode node) =>
        new()
        {
            CodeExecution = GetOptionalBool(node, "codeExecution"),
            Sandboxed = GetOptionalBool(node, "sandboxed"),
            MaxIterations = GetOptionalLong(node, "maxIterations"),
            MaxExecutionTime = GetOptionalLong(node, "maxExecutionTime"),
        };

    private static JsonNode HumanInTheLoopCapabilitiesToJsonNode(HumanInTheLoopCapabilities hitl)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddOptionalBool(members, "supported", hitl.Supported);
        AddOptionalBool(members, "approvals", hitl.Approvals);
        AddOptionalBool(members, "interventions", hitl.Interventions);
        AddOptionalBool(members, "feedback", hitl.Feedback);
        AddOptionalBool(members, "interrupts", hitl.Interrupts);
        AddOptionalBool(members, "approveWithEdits", hitl.ApproveWithEdits);
        return BuildObject(members);
    }

    private static HumanInTheLoopCapabilities DecodeHumanInTheLoopCapabilities(JsonNode node) =>
        new()
        {
            Supported = GetOptionalBool(node, "supported"),
            Approvals = GetOptionalBool(node, "approvals"),
            Interventions = GetOptionalBool(node, "interventions"),
            Feedback = GetOptionalBool(node, "feedback"),
            Interrupts = GetOptionalBool(node, "interrupts"),
            ApproveWithEdits = GetOptionalBool(node, "approveWithEdits"),
        };
}
