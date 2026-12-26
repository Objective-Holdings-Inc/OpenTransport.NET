using System;
using System.Collections.Generic;
using System.IO;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

public static partial class AguiJsonCodec
{
    /// <summary>Converts an <see cref="AguiEvent"/> into its AG-UI 1.1 <see cref="JsonNode"/> representation.</summary>
    /// <param name="evt">The event to convert.</param>
    /// <returns>An immutable <see cref="JsonNode"/> of kind <see cref="JsonKind.Record"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="evt"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The event is an unsupported subtype or has an invalid object-typed field.</exception>
    public static JsonNode ToJsonNode(AguiEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "type", evt.Type);
        AddOptionalLong(members, "timestamp", evt.Timestamp);
        AddOptionalNode(members, "rawEvent", evt.RawEvent);
        AddOptionalRecord(members, "metadata", evt.Metadata);

        if (evt is AttributableAguiEvent attributable)
        {
            AddOptionalString(members, "subagentRunId", attributable.SubagentRunId);
        }

        switch (evt)
        {
            case TextMessageStartEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddOptionalString(members, "role", e.Role);
                AddOptionalString(members, "name", e.Name);
                break;
            case TextMessageContentEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "delta", e.Delta);
                break;
            case TextMessageEndEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                break;
            case TextMessageChunkEvent e:
                AddOptionalString(members, "messageId", e.MessageId);
                AddOptionalString(members, "role", e.Role);
                AddOptionalString(members, "delta", e.Delta);
                AddOptionalString(members, "name", e.Name);
                break;
            case ToolCallStartEvent e:
                AddRequiredString(members, "toolCallId", e.ToolCallId);
                AddRequiredString(members, "toolCallName", e.ToolCallName);
                AddOptionalString(members, "parentMessageId", e.ParentMessageId);
                break;
            case ToolCallArgsEvent e:
                AddRequiredString(members, "toolCallId", e.ToolCallId);
                AddRequiredString(members, "delta", e.Delta);
                break;
            case ToolCallEndEvent e:
                AddRequiredString(members, "toolCallId", e.ToolCallId);
                break;
            case ToolCallChunkEvent e:
                AddOptionalString(members, "toolCallId", e.ToolCallId);
                AddOptionalString(members, "toolCallName", e.ToolCallName);
                AddOptionalString(members, "parentMessageId", e.ParentMessageId);
                AddOptionalString(members, "delta", e.Delta);
                break;
            case ToolCallResultEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "toolCallId", e.ToolCallId);
                members.Add(new KeyValuePair<string, JsonNode>("content", e.Content ?? JsonNode.Null));
                AddOptionalString(members, "role", e.Role);
                break;
            case StateSnapshotEvent e:
                members.Add(new KeyValuePair<string, JsonNode>("snapshot", e.Snapshot ?? JsonNode.Null));
                break;
            case StateDeltaEvent e:
                members.Add(new KeyValuePair<string, JsonNode>("delta", PatchListToJsonNode(e.Delta)));
                break;
            case MessagesSnapshotEvent e:
                members.Add(new KeyValuePair<string, JsonNode>("messages", MessageListToJsonNode(e.Messages)));
                break;
            case ActivitySnapshotEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "activityType", e.ActivityType);
                AddRequiredRecord(members, "content", e.Content);
                AddOptionalBool(members, "replace", e.Replace);
                break;
            case ActivityDeltaEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "activityType", e.ActivityType);
                members.Add(new KeyValuePair<string, JsonNode>("patch", PatchListToJsonNode(e.Patch)));
                break;
            case RawEvent e:
                members.Add(new KeyValuePair<string, JsonNode>("event", e.Event ?? JsonNode.Null));
                AddOptionalString(members, "source", e.Source);
                break;
            case CustomEvent e:
                AddRequiredString(members, "name", e.Name);
                members.Add(new KeyValuePair<string, JsonNode>("value", e.Value ?? JsonNode.Null));
                break;
            case RunStartedEvent e:
                AddRequiredString(members, "threadId", e.ThreadId);
                AddRequiredString(members, "runId", e.RunId);
                AddOptionalString(members, "protocolVersion", e.ProtocolVersion);
                AddOptionalString(members, "parentRunId", e.ParentRunId);
                if (e.Input is not null)
                {
                    members.Add(new KeyValuePair<string, JsonNode>("input", ToJsonNode(e.Input)));
                }

                break;
            case RunFinishedEvent e:
                AddRequiredString(members, "threadId", e.ThreadId);
                AddRequiredString(members, "runId", e.RunId);
                AddOptionalNode(members, "result", e.Result);
                if (e.Outcome is not null)
                {
                    members.Add(new KeyValuePair<string, JsonNode>("outcome", RunOutcomeToJsonNode(e.Outcome)));
                }

                if (e.Usage is not null)
                {
                    members.Add(new KeyValuePair<string, JsonNode>("usage", UsageListToJsonNode(e.Usage)));
                }

                break;
            case RunErrorEvent e:
                AddRequiredString(members, "message", e.Message);
                AddOptionalString(members, "code", e.Code);
                if (e.Usage is not null)
                {
                    members.Add(new KeyValuePair<string, JsonNode>("usage", UsageListToJsonNode(e.Usage)));
                }

                break;
            case StepStartedEvent e:
                AddRequiredString(members, "stepName", e.StepName);
                break;
            case StepFinishedEvent e:
                AddRequiredString(members, "stepName", e.StepName);
                break;
            case ReasoningStartEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                break;
            case ReasoningMessageStartEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "role", e.Role);
                break;
            case ReasoningMessageContentEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                AddRequiredString(members, "delta", e.Delta);
                break;
            case ReasoningMessageEndEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                break;
            case ReasoningMessageChunkEvent e:
                AddOptionalString(members, "messageId", e.MessageId);
                AddOptionalString(members, "delta", e.Delta);
                break;
            case ReasoningEndEvent e:
                AddRequiredString(members, "messageId", e.MessageId);
                break;
            case ReasoningEncryptedValueEvent e:
                AddRequiredString(members, "subtype", e.Subtype);
                AddRequiredString(members, "entityId", e.EntityId);
                AddRequiredString(members, "encryptedValue", e.EncryptedValue);
                break;
            case SubagentStartedEvent e:
                AddRequiredString(members, "subagentRunId", e.SubagentRunId);
                AddRequiredString(members, "name", e.Name);
                AddOptionalString(members, "description", e.Description);
                AddOptionalString(members, "parentSubagentRunId", e.ParentSubagentRunId);
                AddOptionalString(members, "parentToolCallId", e.ParentToolCallId);
                AddOptionalString(members, "parentMessageId", e.ParentMessageId);
                break;
            case SubagentFinishedEvent e:
                AddRequiredString(members, "subagentRunId", e.SubagentRunId);
                AddOptionalNode(members, "result", e.Result);
                if (e.Outcome is not null)
                {
                    members.Add(
                        new KeyValuePair<string, JsonNode>(
                            "outcome",
                            SubagentOutcomeToJsonNode(e.Outcome)
                        )
                    );
                }

                break;
            case SubagentErrorEvent e:
                AddRequiredString(members, "subagentRunId", e.SubagentRunId);
                AddRequiredString(members, "message", e.Message);
                AddOptionalString(members, "code", e.Code);
                break;
            default:
                throw new InvalidDataException($"Unsupported AG-UI event type '{evt.GetType().Name}'.");
        }

        return BuildObject(members);
    }

    /// <summary>
    /// Attempts to decode an <see cref="AguiEvent"/> from an immutable <see cref="JsonNode"/>.
    /// Returns <see langword="false"/> for an unknown event <c>type</c>, unknown message <c>role</c>,
    /// or unknown outcome <c>type</c>; throws <see cref="InvalidDataException"/> for malformed fields or unknown patch <c>op</c>.
    /// </summary>
    /// <param name="node">The JSON object node representing an AG-UI event.</param>
    /// <param name="evt">The decoded event when this method returns <see langword="true"/>; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when recognized and decoded; <see langword="false"/> for an unknown discriminator.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The node is not a JSON object or violates AG-UI field constraints.</exception>
    public static bool TryFromJsonNode(JsonNode node, out AguiEvent? evt)
    {
        ArgumentNullException.ThrowIfNull(node);
        RequireRecord(node, "event");

        var type = GetRequiredString(node, "type");
        var timestamp = GetOptionalLong(node, "timestamp");
        var rawEvent = GetOptionalNode(node, "rawEvent");
        var metadata = GetOptionalRecord(node, "metadata");

        switch (type)
        {
            case AguiEventTypes.TEXT_MESSAGE_START:
                evt = new TextMessageStartEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    Role = GetOptionalString(node, "role"),
                    Name = GetOptionalString(node, "name"),
                };
                return true;
            case AguiEventTypes.TEXT_MESSAGE_CONTENT:
                evt = new TextMessageContentEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    Delta = GetRequiredString(node, "delta"),
                };
                return true;
            case AguiEventTypes.TEXT_MESSAGE_END:
                evt = new TextMessageEndEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                };
                return true;
            case AguiEventTypes.TEXT_MESSAGE_CHUNK:
                evt = new TextMessageChunkEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetOptionalString(node, "messageId"),
                    Role = GetOptionalString(node, "role"),
                    Delta = GetOptionalString(node, "delta"),
                    Name = GetOptionalString(node, "name"),
                };
                return true;
            case AguiEventTypes.TOOL_CALL_START:
                evt = new ToolCallStartEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    ToolCallId = GetRequiredString(node, "toolCallId"),
                    ToolCallName = GetRequiredString(node, "toolCallName"),
                    ParentMessageId = GetOptionalString(node, "parentMessageId"),
                };
                return true;
            case AguiEventTypes.TOOL_CALL_ARGS:
                evt = new ToolCallArgsEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    ToolCallId = GetRequiredString(node, "toolCallId"),
                    Delta = GetRequiredString(node, "delta"),
                };
                return true;
            case AguiEventTypes.TOOL_CALL_END:
                evt = new ToolCallEndEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    ToolCallId = GetRequiredString(node, "toolCallId"),
                };
                return true;
            case AguiEventTypes.TOOL_CALL_CHUNK:
                evt = new ToolCallChunkEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    ToolCallId = GetOptionalString(node, "toolCallId"),
                    ToolCallName = GetOptionalString(node, "toolCallName"),
                    ParentMessageId = GetOptionalString(node, "parentMessageId"),
                    Delta = GetOptionalString(node, "delta"),
                };
                return true;
            case AguiEventTypes.TOOL_CALL_RESULT:
                evt = new ToolCallResultEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    ToolCallId = GetRequiredString(node, "toolCallId"),
                    Content = GetRequiredNode(node, "content"),
                    Role = GetOptionalString(node, "role"),
                };
                return true;
            case AguiEventTypes.STATE_SNAPSHOT:
                evt = new StateSnapshotEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    Snapshot = GetRequiredNode(node, "snapshot"),
                };
                return true;
            case AguiEventTypes.STATE_DELTA:
                evt = new StateDeltaEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    Delta = DecodePatchList(GetRequiredNode(node, "delta"), "delta"),
                };
                return true;
            case AguiEventTypes.MESSAGES_SNAPSHOT:
                if (!TryDecodeMessageList(GetRequiredNode(node, "messages"), out var messages))
                {
                    evt = null;
                    return false;
                }

                evt = new MessagesSnapshotEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    Messages = messages!,
                };
                return true;
            case AguiEventTypes.ACTIVITY_SNAPSHOT:
                evt = new ActivitySnapshotEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    ActivityType = GetRequiredString(node, "activityType"),
                    Content = GetRequiredRecord(node, "content"),
                    Replace = GetOptionalBool(node, "replace"),
                };
                return true;
            case AguiEventTypes.ACTIVITY_DELTA:
                evt = new ActivityDeltaEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    ActivityType = GetRequiredString(node, "activityType"),
                    Patch = DecodePatchList(GetRequiredNode(node, "patch"), "patch"),
                };
                return true;
            case AguiEventTypes.RAW:
                evt = new RawEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    Event = GetRequiredNode(node, "event"),
                    Source = GetOptionalString(node, "source"),
                };
                return true;
            case AguiEventTypes.CUSTOM:
                evt = new CustomEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    Name = GetRequiredString(node, "name"),
                    Value = GetRequiredNode(node, "value"),
                };
                return true;
            case AguiEventTypes.RUN_STARTED:
            {
                var inputNode = GetOptionalRecord(node, "input");
                RunAgentInput? runInput = null;
                if (inputNode is not null)
                {
                    if (!TryDecodeInputFromJsonNode(inputNode, out runInput))
                    {
                        evt = null;
                        return false;
                    }
                }

                evt = new RunStartedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    ThreadId = GetRequiredString(node, "threadId"),
                    RunId = GetRequiredString(node, "runId"),
                    ProtocolVersion = GetOptionalString(node, "protocolVersion"),
                    ParentRunId = GetOptionalString(node, "parentRunId"),
                    Input = runInput,
                };
                return true;
            }
            case AguiEventTypes.RUN_FINISHED:
            {
                RunFinishedOutcome? outcome = null;
                var outcomeNode = GetOptionalRecord(node, "outcome");
                if (outcomeNode is not null)
                {
                    if (!TryDecodeRunOutcome(outcomeNode, out outcome))
                    {
                        evt = null;
                        return false;
                    }
                }

                evt = new RunFinishedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    ThreadId = GetRequiredString(node, "threadId"),
                    RunId = GetRequiredString(node, "runId"),
                    Result = GetOptionalNode(node, "result"),
                    Outcome = outcome,
                    Usage = DecodeOptionalUsageList(node),
                };
                return true;
            }
            case AguiEventTypes.RUN_ERROR:
                evt = new RunErrorEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    Message = GetRequiredString(node, "message"),
                    Code = GetOptionalString(node, "code"),
                    Usage = DecodeOptionalUsageList(node),
                };
                return true;
            case AguiEventTypes.STEP_STARTED:
                evt = new StepStartedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    StepName = GetRequiredString(node, "stepName"),
                };
                return true;
            case AguiEventTypes.STEP_FINISHED:
                evt = new StepFinishedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    StepName = GetRequiredString(node, "stepName"),
                };
                return true;
            case AguiEventTypes.REASONING_START:
                evt = new ReasoningStartEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                };
                return true;
            case AguiEventTypes.REASONING_MESSAGE_START:
                evt = new ReasoningMessageStartEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    Role = GetOptionalString(node, "role") ?? "reasoning",
                };
                return true;
            case AguiEventTypes.REASONING_MESSAGE_CONTENT:
                evt = new ReasoningMessageContentEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                    Delta = GetRequiredString(node, "delta"),
                };
                return true;
            case AguiEventTypes.REASONING_MESSAGE_END:
                evt = new ReasoningMessageEndEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                };
                return true;
            case AguiEventTypes.REASONING_MESSAGE_CHUNK:
                evt = new ReasoningMessageChunkEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetOptionalString(node, "messageId"),
                    Delta = GetOptionalString(node, "delta"),
                };
                return true;
            case AguiEventTypes.REASONING_END:
                evt = new ReasoningEndEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    MessageId = GetRequiredString(node, "messageId"),
                };
                return true;
            case AguiEventTypes.REASONING_ENCRYPTED_VALUE:
                evt = new ReasoningEncryptedValueEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetOptionalString(node, "subagentRunId"),
                    Subtype = GetRequiredString(node, "subtype"),
                    EntityId = GetRequiredString(node, "entityId"),
                    EncryptedValue = GetRequiredString(node, "encryptedValue"),
                };
                return true;
            case AguiEventTypes.SUBAGENT_STARTED:
                evt = new SubagentStartedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetRequiredString(node, "subagentRunId"),
                    Name = GetRequiredString(node, "name"),
                    Description = GetOptionalString(node, "description"),
                    ParentSubagentRunId = GetOptionalString(node, "parentSubagentRunId"),
                    ParentToolCallId = GetOptionalString(node, "parentToolCallId"),
                    ParentMessageId = GetOptionalString(node, "parentMessageId"),
                };
                return true;
            case AguiEventTypes.SUBAGENT_FINISHED:
            {
                SubagentFinishedOutcome? outcome = null;
                var outcomeNode = GetOptionalRecord(node, "outcome");
                if (outcomeNode is not null)
                {
                    if (!TryDecodeSubagentOutcome(outcomeNode, out outcome))
                    {
                        evt = null;
                        return false;
                    }
                }

                evt = new SubagentFinishedEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetRequiredString(node, "subagentRunId"),
                    Result = GetOptionalNode(node, "result"),
                    Outcome = outcome,
                };
                return true;
            }
            case AguiEventTypes.SUBAGENT_ERROR:
                evt = new SubagentErrorEvent
                {
                    Timestamp = timestamp,
                    RawEvent = rawEvent,
                    Metadata = metadata,
                    SubagentRunId = GetRequiredString(node, "subagentRunId"),
                    Message = GetRequiredString(node, "message"),
                    Code = GetOptionalString(node, "code"),
                };
                return true;
            default:
                evt = null;
                return false;
        }
    }

    private static JsonNode PatchListToJsonNode(IReadOnlyList<JsonPatchOperation> operations)
    {
        if (operations is null)
        {
            throw new InvalidDataException("AG-UI patch operation list cannot be null.");
        }

        var items = new JsonNode[operations.Count];
        for (var i = 0; i < operations.Count; i++)
        {
            items[i] = PatchOperationToJsonNode(operations[i]);
        }

        return JsonNode.FromArray(items);
    }

    private static JsonNode PatchOperationToJsonNode(JsonPatchOperation operation)
    {
        if (operation is null)
        {
            throw new InvalidDataException("AG-UI patch operation cannot be null.");
        }

        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "op", operation.Op);
        AddRequiredString(members, "path", operation.Path);

        switch (operation)
        {
            case AddOperation add:
                members.Add(new KeyValuePair<string, JsonNode>("value", add.Value ?? JsonNode.Null));
                break;
            case RemoveOperation:
                break;
            case ReplaceOperation replace:
                members.Add(
                    new KeyValuePair<string, JsonNode>("value", replace.Value ?? JsonNode.Null)
                );
                break;
            case MoveOperation move:
                AddRequiredString(members, "from", move.From);
                break;
            case CopyOperation copy:
                AddRequiredString(members, "from", copy.From);
                break;
            case TestOperation test:
                members.Add(new KeyValuePair<string, JsonNode>("value", test.Value ?? JsonNode.Null));
                break;
            default:
                throw new InvalidDataException($"Unknown JSON Patch op '{operation.Op}'.");
        }

        return BuildObject(members);
    }

    private static JsonPatchOperation[] DecodePatchList(JsonNode node, string fieldName)
    {
        if (node.Kind != JsonKind.Array)
        {
            throw new InvalidDataException($"AG-UI '{fieldName}' must be an array.");
        }

        var items = node.Items;
        var operations = new JsonPatchOperation[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            operations[i] = DecodePatchOperation(items[i]);
        }

        return operations;
    }

    private static JsonPatchOperation DecodePatchOperation(JsonNode node)
    {
        RequireRecord(node, "patchOperation");
        var op = GetRequiredString(node, "op");
        var path = GetRequiredString(node, "path");

        return op switch
        {
            "add" => new AddOperation { Path = path, Value = GetRequiredNode(node, "value") },
            "remove" => new RemoveOperation { Path = path },
            "replace" => new ReplaceOperation { Path = path, Value = GetRequiredNode(node, "value") },
            "move" => new MoveOperation { Path = path, From = GetRequiredString(node, "from") },
            "copy" => new CopyOperation { Path = path, From = GetRequiredString(node, "from") },
            "test" => new TestOperation { Path = path, Value = GetRequiredNode(node, "value") },
            _ => throw new InvalidDataException($"Unknown JSON Patch op '{op}'."),
        };
    }

    private static JsonNode RunOutcomeToJsonNode(RunFinishedOutcome outcome)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "type", outcome.Type);
        switch (outcome)
        {
            case RunFinishedSuccessOutcome success:
                AddOptionalStringList(members, "pendingToolCallIds", success.PendingToolCallIds);
                break;
            case RunFinishedInterruptOutcome interrupt:
                members.Add(
                    new KeyValuePair<string, JsonNode>(
                        "interrupts",
                        InterruptListToJsonNode(interrupt.Interrupts)
                    )
                );
                break;
            case RunFinishedCancelledOutcome:
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported RunFinishedOutcome '{outcome.GetType().Name}'."
                );
        }

        return BuildObject(members);
    }

    private static bool TryDecodeRunOutcome(JsonNode node, out RunFinishedOutcome? outcome)
    {
        RequireRecord(node, "outcome");
        var type = GetRequiredString(node, "type");
        switch (type)
        {
            case "success":
                outcome = new RunFinishedSuccessOutcome
                {
                    PendingToolCallIds = GetOptionalStringList(node, "pendingToolCallIds"),
                };
                return true;
            case "interrupt":
                outcome = new RunFinishedInterruptOutcome
                {
                    Interrupts = DecodeInterruptList(GetRequiredNode(node, "interrupts")),
                };
                return true;
            case "cancelled":
                outcome = new RunFinishedCancelledOutcome();
                return true;
            default:
                outcome = null;
                return false;
        }
    }

    private static JsonNode SubagentOutcomeToJsonNode(SubagentFinishedOutcome outcome)
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        AddRequiredString(members, "type", outcome.Type);
        switch (outcome)
        {
            case SubagentFinishedSuccessOutcome:
                break;
            case SubagentFinishedSuspendedOutcome suspended:
                AddOptionalStringList(members, "interruptIds", suspended.InterruptIds);
                break;
            default:
                throw new InvalidDataException(
                    $"Unsupported SubagentFinishedOutcome '{outcome.GetType().Name}'."
                );
        }

        return BuildObject(members);
    }

    private static bool TryDecodeSubagentOutcome(
        JsonNode node,
        out SubagentFinishedOutcome? outcome
    )
    {
        RequireRecord(node, "outcome");
        var type = GetRequiredString(node, "type");
        switch (type)
        {
            case "success":
                outcome = new SubagentFinishedSuccessOutcome();
                return true;
            case "suspended":
                outcome = new SubagentFinishedSuspendedOutcome
                {
                    InterruptIds = GetOptionalStringList(node, "interruptIds"),
                };
                return true;
            default:
                outcome = null;
                return false;
        }
    }
}
