using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using OpenTransport.Serialization;

namespace OpenTransport.AgUi;

/// <summary>
/// AOT-clean, zero-reflection AG-UI 1.1 JSON wire codec built on <see cref="Utf8JsonReader"/>,
/// <see cref="Utf8JsonWriter"/>, and immutable <see cref="JsonNode"/> trees.
/// </summary>
public static partial class AguiJsonCodec
{
    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        MaxDepth = AguiProtocol.MAX_DEPTH,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    /// <summary>Encodes an <see cref="AguiEvent"/> to its AG-UI 1.1 JSON representation.</summary>
    /// <param name="evt">The event to encode.</param>
    /// <returns>The encoded JSON string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="evt"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The event contains an invalid object-typed field or exceeds depth limits.</exception>
    public static string EncodeEvent(AguiEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        return WriteJson(ToJsonNode(evt));
    }

    /// <summary>
    /// Attempts to decode a single <see cref="AguiEvent"/> from AG-UI 1.1 JSON.
    /// Unknown event <c>type</c>, unknown message <c>role</c>, or unknown outcome <c>type</c>
    /// returns <see langword="false"/> with <paramref name="evt"/> set to <see langword="null"/>;
    /// malformed JSON, unknown patch <c>op</c>, missing required fields, or invalid field types throw <see cref="InvalidDataException"/>.
    /// </summary>
    /// <param name="json">The JSON payload.</param>
    /// <param name="evt">The decoded event when this method returns <see langword="true"/>; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the event was recognized and decoded; <see langword="false"/> for an unknown discriminator.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The JSON is malformed, exceeds depth limits, or violates AG-UI field requirements.</exception>
    public static bool TryDecodeEvent(string json, out AguiEvent? evt)
    {
        ArgumentNullException.ThrowIfNull(json);
        var node = ReadJson(json);
        return TryFromJsonNode(node, out evt);
    }

    /// <summary>Decodes a single <see cref="AguiEvent"/> from AG-UI 1.1 JSON, throwing on unknown event types.</summary>
    /// <param name="json">The JSON payload.</param>
    /// <returns>The decoded <see cref="AguiEvent"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed, exceeds depth limits, or carries an unknown discriminator.</exception>
    public static AguiEvent DecodeEvent(string json)
    {
        if (TryDecodeEvent(json, out var evt) && evt is not null)
        {
            return evt;
        }

        throw new InvalidDataException("Unknown AG-UI event discriminator.");
    }

    /// <summary>Decodes either a single AG-UI event object or a JSON array of AG-UI events, skipping unknown event types.</summary>
    /// <param name="json">A JSON object or JSON array payload.</param>
    /// <returns>The decoded events in order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The JSON is malformed, exceeds depth limits, or is neither an object nor an array.</exception>
    public static IReadOnlyList<AguiEvent> DecodeEvents(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var node = ReadJson(json);
        if (node.Kind == JsonKind.Record)
        {
            return TryFromJsonNode(node, out var single) && single is not null ? [single] : [];
        }

        if (node.Kind != JsonKind.Array)
        {
            throw new InvalidDataException("AG-UI events payload must be a JSON object or array.");
        }

        var items = node.Items;
        var events = new List<AguiEvent>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            if (TryFromJsonNode(items[i], out var evt) && evt is not null)
            {
                events.Add(evt);
            }
        }

        return events;
    }

    /// <summary>Encodes a <see cref="RunAgentInput"/> to its AG-UI 1.1 JSON representation.</summary>
    /// <param name="input">The run input to encode.</param>
    /// <returns>The encoded JSON string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is <see langword="null"/>.</exception>
    public static string EncodeInput(RunAgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return WriteJson(ToJsonNode(input));
    }

    /// <summary>Decodes a <see cref="RunAgentInput"/> from AG-UI 1.1 JSON.</summary>
    /// <param name="json">The JSON payload.</param>
    /// <returns>The decoded <see cref="RunAgentInput"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed or missing required fields.</exception>
    public static RunAgentInput DecodeInput(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return DecodeInputFromJsonNode(ReadJson(json));
    }

    /// <summary>Encodes an <see cref="AgentCapabilities"/> record to its AG-UI 1.1 JSON representation.</summary>
    /// <param name="capabilities">The capabilities to encode.</param>
    /// <returns>The encoded JSON string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="capabilities"/> is <see langword="null"/>.</exception>
    public static string EncodeCapabilities(AgentCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return WriteJson(ToJsonNode(capabilities));
    }

    /// <summary>Decodes an <see cref="AgentCapabilities"/> record from AG-UI 1.1 JSON.</summary>
    /// <param name="json">The JSON payload.</param>
    /// <returns>The decoded <see cref="AgentCapabilities"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed or contains invalid field types.</exception>
    public static AgentCapabilities DecodeCapabilities(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return DecodeCapabilitiesFromJsonNode(ReadJson(json));
    }

    /// <summary>Encodes a <see cref="ContentPart"/> to its AG-UI 1.1 JSON representation.</summary>
    /// <param name="part">The content part to encode.</param>
    /// <returns>The encoded JSON string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="part"/> is <see langword="null"/>.</exception>
    public static string EncodeContentPart(ContentPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return WriteJson(ToJsonNode(part));
    }

    /// <summary>Decodes a <see cref="ContentPart"/> from AG-UI 1.1 JSON.</summary>
    /// <param name="json">The JSON payload.</param>
    /// <returns>The decoded <see cref="ContentPart"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed or has an unknown content part type.</exception>
    public static ContentPart DecodeContentPart(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return DecodeContentPartFromJsonNode(ReadJson(json));
    }

    /// <summary>Encodes a <see cref="PartSource"/> to its AG-UI 1.1 JSON representation.</summary>
    /// <param name="source">The part source to encode.</param>
    /// <returns>The encoded JSON string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    public static string EncodePartSource(PartSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return WriteJson(ToJsonNode(source));
    }

    /// <summary>Decodes a <see cref="PartSource"/> from AG-UI 1.1 JSON.</summary>
    /// <param name="json">The JSON payload.</param>
    /// <returns>The decoded <see cref="PartSource"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed or has an unknown part source type.</exception>
    public static PartSource DecodePartSource(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return DecodePartSourceFromJsonNode(ReadJson(json));
    }

    internal static JsonNode ReadJson(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            var reader = new Utf8JsonReader(bytes, ReaderOptions);
            if (!reader.Read())
            {
                throw new InvalidDataException("Empty AG-UI JSON payload.");
            }

            var node = ReadNode(ref reader, 0);
            if (reader.Read())
            {
                throw new InvalidDataException("Unexpected trailing tokens in AG-UI JSON payload.");
            }

            return node;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed AG-UI JSON payload.", ex);
        }
    }

    internal static string WriteJson(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteNode(writer, node, 0);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JsonNode ReadNode(ref Utf8JsonReader reader, int depth)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return JsonNode.Null;
            case JsonTokenType.True:
                return JsonNode.FromBoolean(true);
            case JsonTokenType.False:
                return JsonNode.FromBoolean(false);
            case JsonTokenType.String:
                return JsonNode.FromString(reader.GetString() ?? string.Empty);
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var integer))
                {
                    return JsonNode.FromInteger(integer);
                }

                if (reader.TryGetDouble(out var number) && double.IsFinite(number))
                {
                    return JsonNode.FromNumber(number);
                }

                throw new InvalidDataException("AG-UI JSON number is out of range or non-finite.");
            case JsonTokenType.StartArray:
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"AG-UI JSON exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                var items = new List<JsonNode>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    items.Add(ReadNode(ref reader, nextDepth));
                }

                return JsonNode.FromArray(items.ToArray());
            }
            case JsonTokenType.StartObject:
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"AG-UI JSON exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                var members = new List<KeyValuePair<string, JsonNode>>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new InvalidDataException("Expected JSON property name.");
                    }

                    var key = reader.GetString() ?? string.Empty;
                    if (!reader.Read())
                    {
                        throw new InvalidDataException("Unexpected end of JSON object.");
                    }

                    members.Add(new KeyValuePair<string, JsonNode>(key, ReadNode(ref reader, nextDepth)));
                }

                return BuildObject(members);
            }
            default:
                throw new InvalidDataException($"Unexpected JSON token '{reader.TokenType}'.");
        }
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode node, int depth)
    {
        switch (node.Kind)
        {
            case JsonKind.Null:
                writer.WriteNullValue();
                break;
            case JsonKind.Boolean:
                writer.WriteBooleanValue(node.AsBoolean);
                break;
            case JsonKind.WholeNumber:
                writer.WriteNumberValue(node.AsInteger);
                break;
            case JsonKind.Number:
                var number = node.AsNumber;
                if (!double.IsFinite(number))
                {
                    throw new InvalidDataException("AG-UI JSON cannot encode non-finite numbers.");
                }

                writer.WriteNumberValue(number);
                break;
            case JsonKind.Text:
                writer.WriteStringValue(node.AsString);
                break;
            case JsonKind.Array:
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"AG-UI JSON exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                writer.WriteStartArray();
                var items = node.Items;
                for (var i = 0; i < items.Length; i++)
                {
                    WriteNode(writer, items[i], nextDepth);
                }

                writer.WriteEndArray();
                break;
            }
            case JsonKind.Record:
            {
                var nextDepth = depth + 1;
                if (nextDepth > AguiProtocol.MAX_DEPTH)
                {
                    throw new InvalidDataException(
                        $"AG-UI JSON exceeds maximum depth of {AguiProtocol.MAX_DEPTH}."
                    );
                }

                writer.WriteStartObject();
                var members = node.Members;
                for (var i = 0; i < members.Length; i++)
                {
                    writer.WritePropertyName(members[i].Key);
                    WriteNode(writer, members[i].Value, nextDepth);
                }

                writer.WriteEndObject();
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported JsonKind '{node.Kind}'.");
        }
    }

    private static JsonNode BuildObject(List<KeyValuePair<string, JsonNode>> members)
    {
        var reason = JsonNode.TryFromObject(members.ToArray(), out var node);
        if (reason != WireReason.None || node is null)
        {
            throw new InvalidDataException($"Invalid AG-UI JSON object ({reason}).");
        }

        return node;
    }

    private static void RequireRecord(JsonNode node, string fieldName)
    {
        if (node.Kind != JsonKind.Record)
        {
            throw new InvalidDataException($"AG-UI '{fieldName}' must be a JSON object.");
        }
    }

    private static void AddRequiredString(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        string value
    )
    {
        if (value is null)
        {
            throw new InvalidDataException($"AG-UI required field '{key}' cannot be null.");
        }

        members.Add(new KeyValuePair<string, JsonNode>(key, JsonNode.FromString(value)));
    }

    private static void AddOptionalString(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        string? value
    )
    {
        if (value is not null)
        {
            members.Add(new KeyValuePair<string, JsonNode>(key, JsonNode.FromString(value)));
        }
    }

    private static void AddOptionalLong(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        long? value
    )
    {
        if (value.HasValue)
        {
            members.Add(new KeyValuePair<string, JsonNode>(key, JsonNode.FromInteger(value.Value)));
        }
    }

    private static void AddOptionalBool(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        bool? value
    )
    {
        if (value.HasValue)
        {
            members.Add(new KeyValuePair<string, JsonNode>(key, JsonNode.FromBoolean(value.Value)));
        }
    }

    private static void AddOptionalNode(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        JsonNode? value
    )
    {
        if (value is not null)
        {
            members.Add(new KeyValuePair<string, JsonNode>(key, value));
        }
    }

    private static void AddOptionalRecord(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        JsonNode? value
    )
    {
        if (value is not null)
        {
            RequireRecord(value, key);
            members.Add(new KeyValuePair<string, JsonNode>(key, value));
        }
    }

    private static void AddRequiredRecord(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        JsonNode value
    )
    {
        if (value is null)
        {
            throw new InvalidDataException($"AG-UI required field '{key}' cannot be null.");
        }

        RequireRecord(value, key);
        members.Add(new KeyValuePair<string, JsonNode>(key, value));
    }

    private static void AddOptionalStringList(
        List<KeyValuePair<string, JsonNode>> members,
        string key,
        IReadOnlyList<string>? values
    )
    {
        if (values is null)
        {
            return;
        }

        var items = new JsonNode[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            items[i] = JsonNode.FromString(values[i]);
        }

        members.Add(new KeyValuePair<string, JsonNode>(key, JsonNode.FromArray(items)));
    }

    private static bool TryGetMember(JsonNode record, string key, out JsonNode? value)
    {
        var members = record.Members;
        for (var i = 0; i < members.Length; i++)
        {
            if (string.Equals(members[i].Key, key, StringComparison.Ordinal))
            {
                value = members[i].Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string GetRequiredString(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null)
        {
            throw new InvalidDataException($"AG-UI payload missing required '{key}'.");
        }

        if (value.Kind != JsonKind.Text)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be a string.");
        }

        return value.AsString;
    }

    private static string? GetOptionalString(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        if (value.Kind != JsonKind.Text)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be a string.");
        }

        return value.AsString;
    }

    private static long? GetOptionalLong(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        if (value.Kind != JsonKind.WholeNumber)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be an integer.");
        }

        return value.AsInteger;
    }

    private static bool? GetOptionalBool(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        if (value.Kind != JsonKind.Boolean)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be a boolean.");
        }

        return value.AsBoolean;
    }

    private static JsonNode GetRequiredNode(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null)
        {
            throw new InvalidDataException($"AG-UI payload missing required '{key}'.");
        }

        return value;
    }

    private static JsonNode? GetOptionalNode(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        return value;
    }

    private static JsonNode GetRequiredRecord(JsonNode record, string key)
    {
        var value = GetRequiredNode(record, key);
        RequireRecord(value, key);
        return value;
    }

    private static JsonNode? GetOptionalRecord(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        RequireRecord(value, key);
        return value;
    }

    private static IReadOnlyList<string>? GetOptionalStringList(JsonNode record, string key)
    {
        if (!TryGetMember(record, key, out var value) || value is null || value.Kind == JsonKind.Null)
        {
            return null;
        }

        if (value.Kind != JsonKind.Array)
        {
            throw new InvalidDataException($"AG-UI '{key}' must be an array of strings.");
        }

        var items = value.Items;
        var list = new string[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Kind != JsonKind.Text)
            {
                throw new InvalidDataException($"AG-UI '{key}' items must be strings.");
            }

            list[i] = items[i].AsString;
        }

        return list;
    }
}
