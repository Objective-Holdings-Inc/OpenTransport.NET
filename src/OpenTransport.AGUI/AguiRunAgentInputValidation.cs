// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.AGUI;

/// <summary>
/// Validates an OpenTransport <see cref="JsonNode"/> tree against the AG-UI 1.0 <c>RunAgentInput</c>
/// required members and types before the SDK deserializer runs. Unknown fields are tolerated; null
/// where the schema forbids it is not.
/// </summary>
internal static class AguiRunAgentInputValidation
{
    internal static void Validate(JsonNode input)
    {
        if (input.Kind != JsonKind.Record)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        var hasThreadId = false;
        var hasRunId = false;
        var hasMessages = false;

        foreach (var (name, value) in input.Members)
        {
            switch (name)
            {
                case "threadId":
                    RequireString(value);
                    hasThreadId = true;
                    break;

                case "runId":
                    RequireString(value);
                    hasRunId = true;
                    break;

                case "protocolVersion":
                case "parentRunId":
                    RequireString(value);
                    break;

                case "messages":
                    RequireArray(value, ValidateMessage);
                    hasMessages = true;
                    break;

                case "tools":
                    RequireArray(value, ValidateTool);
                    break;

                case "context":
                    RequireArray(value, ValidateContext);
                    break;

                case "resume":
                    RequireArray(value, ValidateResumeEntry);
                    break;

                case "state":
                case "forwardedProps":
                    if (value.Kind == JsonKind.Null)
                    {
                        throw new ProblemException(ProblemCodes.InvalidData);
                    }

                    break;

                default:
                    // Unknown fields are tolerated (AG-UI protocol openness).
                    break;
            }
        }

        if (!hasThreadId || !hasRunId || !hasMessages)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static void ValidateMessage(JsonNode node)
    {
        RequireObject(node);
        var role = RequireStringMember(node, "role");
        RequireStringMember(node, "id");

        switch (role)
        {
            case "user":
                ValidateUserOrToolContent(RequireMember(node, "content"));
                OptionalStringMember(node, "name");
                OptionalStringMember(node, "encryptedValue");
                break;

            case "tool":
                RequireStringMember(node, "toolCallId");
                ValidateUserOrToolContent(RequireMember(node, "content"));
                OptionalStringMember(node, "error");
                OptionalStringMember(node, "encryptedValue");
                break;

            case "assistant":
                OptionalStringMember(node, "content");
                OptionalStringMember(node, "name");
                OptionalStringMember(node, "encryptedValue");
                OptionalArrayMember(node, "toolCalls", ValidateToolCall);
                break;

            case "system":
            case "developer":
                RequireStringMember(node, "content");
                OptionalStringMember(node, "name");
                OptionalStringMember(node, "encryptedValue");
                break;

            case "reasoning":
                RequireStringMember(node, "content");
                OptionalStringMember(node, "encryptedValue");
                break;

            case "activity":
                RequireStringMember(node, "activityType");
                RequireObject(RequireMember(node, "content"));
                break;

            default:
                throw new ProblemException(ProblemCodes.InvalidData);
        }

        OptionalStringMember(node, "subagentRunId");
        OptionalObjectMember(node, "metadata");
    }

    private static void ValidateUserOrToolContent(JsonNode content)
    {
        if (content.Kind == JsonKind.Text)
        {
            return;
        }

        if (content.Kind != JsonKind.Array)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        foreach (var part in content.Items)
        {
            ValidateContentPart(part);
        }
    }

    private static void ValidateContentPart(JsonNode part)
    {
        RequireObject(part);
        var type = RequireStringMember(part, "type");
        OptionalStringMember(part, "id");
        OptionalObjectMember(part, "metadata");

        switch (type)
        {
            case "text":
                RequireStringMember(part, "text");
                break;

            case "image":
            case "audio":
            case "video":
            case "document":
                ValidatePartSource(RequireMember(part, "source"));
                break;

            default:
                throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static void ValidatePartSource(JsonNode source)
    {
        RequireObject(source);
        var type = RequireStringMember(source, "type");
        switch (type)
        {
            case "url":
                RequireStringMember(source, "value");
                OptionalStringMember(source, "mimeType");
                break;

            case "file":
                RequireStringMember(source, "value");
                OptionalStringMember(source, "mimeType");
                OptionalStringMember(source, "provider");
                break;

            case "data":
                RequireStringMember(source, "value");
                RequireStringMember(source, "mimeType");
                break;

            default:
                throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static void ValidateToolCall(JsonNode node)
    {
        RequireObject(node);
        RequireStringMember(node, "id");
        var type = RequireStringMember(node, "type");
        if (!string.Equals(type, "function", StringComparison.Ordinal))
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        var function = RequireMember(node, "function");
        RequireObject(function);
        RequireStringMember(function, "name");
        RequireStringMember(function, "arguments");
        OptionalStringMember(node, "encryptedValue");
        OptionalObjectMember(node, "metadata");
    }

    private static void ValidateTool(JsonNode node)
    {
        RequireObject(node);
        RequireStringMember(node, "name");
        RequireStringMember(node, "description");
        OptionalNonNullMember(node, "parameters");
        OptionalObjectMember(node, "metadata");
    }

    private static void ValidateContext(JsonNode node)
    {
        RequireObject(node);
        RequireStringMember(node, "description");
        RequireStringMember(node, "value");
    }

    private static void ValidateResumeEntry(JsonNode node)
    {
        RequireObject(node);
        RequireStringMember(node, "interruptId");
        var status = RequireStringMember(node, "status");
        if (
            !string.Equals(status, "resolved", StringComparison.Ordinal)
            && !string.Equals(status, "cancelled", StringComparison.Ordinal)
        )
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        OptionalNonNullMember(node, "payload");
        OptionalObjectMember(node, "metadata");
    }

    private static void RequireArray(JsonNode value, Action<JsonNode> item)
    {
        if (value.Kind != JsonKind.Array)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        foreach (var element in value.Items)
        {
            if (element.Kind == JsonKind.Null)
            {
                throw new ProblemException(ProblemCodes.InvalidData);
            }

            item(element);
        }
    }

    private static void OptionalArrayMember(JsonNode obj, string name, Action<JsonNode> item)
    {
        if (!TryGetMember(obj, name, out var value))
        {
            return;
        }

        RequireArray(value, item);
    }

    private static void RequireObject(JsonNode node)
    {
        if (node.Kind != JsonKind.Record)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static void RequireString(JsonNode value)
    {
        if (value.Kind != JsonKind.Text)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static string RequireStringMember(JsonNode obj, string name)
    {
        var value = RequireMember(obj, name);
        RequireString(value);
        return value.AsString;
    }

    private static void OptionalStringMember(JsonNode obj, string name)
    {
        if (!TryGetMember(obj, name, out var value))
        {
            return;
        }

        RequireString(value);
    }

    private static void OptionalObjectMember(JsonNode obj, string name)
    {
        if (!TryGetMember(obj, name, out var value))
        {
            return;
        }

        RequireObject(value);
    }

    private static void OptionalNonNullMember(JsonNode obj, string name)
    {
        if (!TryGetMember(obj, name, out var value))
        {
            return;
        }

        if (value.Kind == JsonKind.Null)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
    }

    private static JsonNode RequireMember(JsonNode obj, string name)
    {
        if (!TryGetMember(obj, name, out var value))
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }

        return value;
    }

    private static bool TryGetMember(JsonNode obj, string name, out JsonNode value)
    {
        foreach (var (memberName, memberValue) in obj.Members)
        {
            if (string.Equals(memberName, name, StringComparison.Ordinal))
            {
                value = memberValue;
                return true;
            }
        }

        value = default!;
        return false;
    }
}
