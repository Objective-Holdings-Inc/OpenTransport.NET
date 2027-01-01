// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AGUI.Abstractions;
using OpenTransport.Serialization;

namespace OpenTransport.AGUI;

/// <summary>
/// Converts AG-UI 1.0 <see cref="RunAgentInput"/> and <see cref="BaseEvent"/> values to and from
/// OpenTransport <see cref="JsonNode"/> trees using the official AG-UI SDK's source-generated JSON
/// definitions with no configuration options.
/// </summary>
public static class AGUIJson
{
    private const int MAX_DEPTH = 64;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = RefuseUnpairedSurrogateJavaScriptEncoder.Instance,
        // Cap at MAX_DEPTH so a JsonElement nested past 64 fails in Utf8JsonWriter immediately
        // (CurrentDepth >= MaxDepth) instead of buffering up to the writer default of 1000.
        MaxDepth = MAX_DEPTH,
    };

    /// <summary>
    /// Converts a <see cref="RunAgentInput"/> into an OpenTransport <see cref="JsonNode"/> tree.
    /// </summary>
    /// <param name="input">The AG-UI run input.</param>
    /// <returns>The strict OpenTransport <see cref="JsonNode"/> representation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">
    /// The serialized payload contains a value that the OpenTransport <c>json</c> kind cannot carry
    /// (for example, a whole number outside <see cref="long"/>, a non-finite number, an unpaired
    /// surrogate, a duplicate object key, or nesting deeper than 64 levels).
    /// </exception>
    public static JsonNode ToJsonNode(RunAgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return SerializeToNode(input, AGUIJsonSerializerContext.Default.RunAgentInput);
    }

    /// <summary>
    /// Converts a <see cref="BaseEvent"/> into an OpenTransport <see cref="JsonNode"/> tree.
    /// </summary>
    /// <param name="evt">The AG-UI event.</param>
    /// <returns>The strict OpenTransport <see cref="JsonNode"/> representation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="evt"/> is <see langword="null"/>.</exception>
    /// <exception cref="AGUIUnknownEventTypeException">
    /// <paramref name="evt"/> is a runtime type the AG-UI SDK does not recognise.
    /// </exception>
    /// <exception cref="FormatException">
    /// The serialized payload contains a value that the OpenTransport <c>json</c> kind cannot carry
    /// (for example, a whole number outside <see cref="long"/>, a non-finite number, an unpaired
    /// surrogate, a duplicate object key, or nesting deeper than 64 levels).
    /// </exception>
    public static JsonNode ToJsonNode(BaseEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        return SerializeToNode(evt, AGUIJsonSerializerContext.Default.BaseEvent);
    }

    /// <summary>
    /// Reads a <see cref="RunAgentInput"/> from an OpenTransport <see cref="JsonNode"/> tree.
    /// </summary>
    /// <param name="node">The OpenTransport <see cref="JsonNode"/> tree.</param>
    /// <returns>The deserialized <see cref="RunAgentInput"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">
    /// <paramref name="node"/> cannot be written as canonical OpenTransport <c>json</c>.
    /// </exception>
    /// <exception cref="JsonException">
    /// The JSON value is not a valid <see cref="RunAgentInput"/>.
    /// </exception>
    public static RunAgentInput ReadRunAgentInput(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return DeserializeFromNode(node, AGUIJsonSerializerContext.Default.RunAgentInput);
    }

    /// <summary>
    /// Reads a <see cref="BaseEvent"/> from an OpenTransport <see cref="JsonNode"/> tree.
    /// </summary>
    /// <param name="node">The OpenTransport <see cref="JsonNode"/> tree.</param>
    /// <returns>The deserialized <see cref="BaseEvent"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">
    /// <paramref name="node"/> cannot be written as canonical OpenTransport <c>json</c>.
    /// </exception>
    /// <exception cref="AGUIUnknownEventTypeException">
    /// The event carries a <c>type</c> discriminator the AG-UI SDK does not recognise.
    /// </exception>
    /// <exception cref="JsonException">
    /// The JSON value is not a valid <see cref="BaseEvent"/>.
    /// </exception>
    public static BaseEvent ReadBaseEvent(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return DeserializeFromNode(node, AGUIJsonSerializerContext.Default.BaseEvent);
    }

    private static JsonNode SerializeToNode<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                JsonSerializer.Serialize(writer, value, typeInfo);
            }
        }
        catch (JsonException ex) when (IsUnpairedSurrogateFailure(ex))
        {
            throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate, ex);
        }
        catch (JsonException ex) when (IsDepthFailure(ex))
        {
            throw new AguiJsonEncodeException(WireReason.Depth, ex);
        }
        catch (InvalidOperationException ex) when (IsUnpairedSurrogateFailure(ex))
        {
            throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate, ex);
        }
        catch (InvalidOperationException ex) when (IsDepthFailure(ex))
        {
            throw new AguiJsonEncodeException(WireReason.Depth, ex);
        }

        return ParseUtf8Json(buffer.WrittenSpan);
    }

    private static T DeserializeFromNode<T>(JsonNode node, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        var reason = writer.WriteJsonValue(node);
        if (reason != WireReason.None)
        {
            throw new AguiJsonEncodeException(reason);
        }

        return JsonSerializer.Deserialize(buffer.WrittenSpan, typeInfo)
            ?? throw new JsonException(
                $"Failed to deserialize {typeof(T).Name} from OpenTransport json."
            );
    }

    internal static JsonNode ParseUtf8Json(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(
            utf8,
            new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = MAX_DEPTH + 1,
            }
        );

        var stack = new Stack<Frame>();
        var depth = 0;
        JsonNode? root = null;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartArray:
                    depth++;
                    if (depth > MAX_DEPTH)
                    {
                        throw new AguiJsonEncodeException(WireReason.Depth);
                    }

                    stack.Push(Frame.ForArray());
                    break;

                case JsonTokenType.StartObject:
                    depth++;
                    if (depth > MAX_DEPTH)
                    {
                        throw new AguiJsonEncodeException(WireReason.Depth);
                    }

                    stack.Push(Frame.ForObject());
                    break;

                case JsonTokenType.EndArray:
                    depth--;
                    var arrayFrame = stack.Pop();
                    Attach(
                        stack,
                        ref root,
                        JsonNode.FromArray(CollectionsMarshal.AsSpan(arrayFrame.Items!))
                    );
                    break;

                case JsonTokenType.EndObject:
                    depth--;
                    var objectFrame = stack.Pop();
                    var reason = JsonNode.TryFromObject(
                        CollectionsMarshal.AsSpan(objectFrame.Members!),
                        out var obj
                    );
                    if (reason != WireReason.None)
                    {
                        throw new AguiJsonEncodeException(reason);
                    }

                    Attach(stack, ref root, obj!);
                    break;

                case JsonTokenType.PropertyName:
                    stack.Peek().PendingKey = ReadString(ref reader);
                    break;

                case JsonTokenType.Null:
                    Attach(stack, ref root, JsonNode.Null);
                    break;

                case JsonTokenType.True:
                    Attach(stack, ref root, JsonNode.FromBoolean(true));
                    break;

                case JsonTokenType.False:
                    Attach(stack, ref root, JsonNode.FromBoolean(false));
                    break;

                case JsonTokenType.String:
                    Attach(stack, ref root, JsonNode.FromString(ReadString(ref reader)));
                    break;

                case JsonTokenType.Number:
                    Attach(stack, ref root, ReadNumber(reader.ValueSpan));
                    break;

                default:
                    throw new AguiJsonEncodeException(WireReason.Syntax);
            }
        }

        return root ?? throw new AguiJsonEncodeException(WireReason.UnderRead);
    }

    private static string ReadString(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString() ?? throw new AguiJsonEncodeException(WireReason.WrongType);
        }
        catch (InvalidOperationException ex)
        {
            throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate, ex);
        }
        catch (JsonException ex) when (IsUnpairedSurrogateFailure(ex))
        {
            throw new AguiJsonEncodeException(WireReason.UnpairedSurrogate, ex);
        }
    }

    private static JsonNode ReadNumber(ReadOnlySpan<byte> token)
    {
        switch (TryParseExactInt64(token, out var integer))
        {
            case ExactIntegerKind.InRange:
                return JsonNode.FromInteger(integer);
            case ExactIntegerKind.OutOfRange:
                throw new AguiJsonEncodeException(WireReason.Range);
            case ExactIntegerKind.NotInteger:
                break;
        }

        if (
            !Utf8Parser.TryParse(token, out double number, out var floatConsumed)
            || floatConsumed != token.Length
        )
        {
            throw new AguiJsonEncodeException(WireReason.Syntax);
        }

        if (!double.IsFinite(number))
        {
            throw new AguiJsonEncodeException(WireReason.NonFinite);
        }

        // A whole value that was not exact in the token (lost in binary64) must not be cast from double.
        if (double.IsInteger(number))
        {
            throw new AguiJsonEncodeException(WireReason.Range);
        }

        return JsonNode.FromNumber(number);
    }

    /// <summary>
    /// Parses a JSON number token as an exact integer without going through <see cref="double"/>.
    /// Tokens such as <c>1.0</c> and <c>9007199254740993.0</c> become integers; non-integers return
    /// <see cref="ExactIntegerKind.NotInteger"/>.
    /// </summary>
    private static ExactIntegerKind TryParseExactInt64(ReadOnlySpan<byte> token, out long value)
    {
        value = 0;
        if (token.IsEmpty)
        {
            return ExactIntegerKind.NotInteger;
        }

        var i = 0;
        var negative = false;
        if (token[i] == (byte)'-')
        {
            negative = true;
            i++;
            if (i >= token.Length)
            {
                return ExactIntegerKind.NotInteger;
            }
        }

        var integerStart = i;
        if (token[i] == (byte)'0')
        {
            i++;
        }
        else if (token[i] is >= (byte)'1' and <= (byte)'9')
        {
            while (i < token.Length && token[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }
        }
        else
        {
            return ExactIntegerKind.NotInteger;
        }

        var integerDigits = token[integerStart..i];
        var fractionDigits = ReadOnlySpan<byte>.Empty;
        if (i < token.Length && token[i] == (byte)'.')
        {
            i++;
            var fractionStart = i;
            while (i < token.Length && token[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }

            if (i == fractionStart)
            {
                return ExactIntegerKind.NotInteger;
            }

            fractionDigits = token[fractionStart..i];
        }

        var intLead = 0;
        while (intLead < integerDigits.Length && integerDigits[intLead] == (byte)'0')
        {
            intLead++;
        }

        var fracTrim = fractionDigits.Length;
        while (fracTrim > 0 && fractionDigits[fracTrim - 1] == (byte)'0')
        {
            fracTrim--;
        }

        var isZero = intLead == integerDigits.Length && fracTrim == 0;
        var exponent = 0;
        if (i < token.Length && token[i] is (byte)'e' or (byte)'E')
        {
            i++;
            var expNegative = false;
            if (i < token.Length && token[i] is (byte)'+' or (byte)'-')
            {
                expNegative = token[i] == (byte)'-';
                i++;
            }

            var expStart = i;
            while (i < token.Length && token[i] is >= (byte)'0' and <= (byte)'9')
            {
                i++;
            }

            if (i == expStart || i != token.Length)
            {
                return ExactIntegerKind.NotInteger;
            }

            // Exponents beyond what int64 can express as a whole number are out of range or not integer.
            foreach (var digit in token[expStart..i])
            {
                exponent = (exponent * 10) + (digit - '0');
                if (exponent > 10_000)
                {
                    if (isZero)
                    {
                        value = 0;
                        return ExactIntegerKind.InRange;
                    }

                    return expNegative ? ExactIntegerKind.NotInteger : ExactIntegerKind.OutOfRange;
                }
            }

            if (expNegative)
            {
                exponent = -exponent;
            }
        }
        else if (i != token.Length)
        {
            return ExactIntegerKind.NotInteger;
        }

        if (isZero)
        {
            value = 0;
            return ExactIntegerKind.InRange;
        }

        ReadOnlySpan<byte> sigInt;
        ReadOnlySpan<byte> sigFrac;
        long pow10;
        if (intLead < integerDigits.Length)
        {
            if (fracTrim > 0)
            {
                sigInt = integerDigits[intLead..];
                sigFrac = fractionDigits[..fracTrim];
                pow10 = (long)exponent - fracTrim;
            }
            else
            {
                var intEnd = integerDigits.Length;
                while (intEnd > intLead && integerDigits[intEnd - 1] == (byte)'0')
                {
                    intEnd--;
                }

                sigInt = integerDigits[intLead..intEnd];
                sigFrac = ReadOnlySpan<byte>.Empty;
                pow10 = (long)exponent + (integerDigits.Length - intEnd);
            }
        }
        else
        {
            var fracLead = 0;
            while (fracLead < fracTrim && fractionDigits[fracLead] == (byte)'0')
            {
                fracLead++;
            }

            sigInt = ReadOnlySpan<byte>.Empty;
            sigFrac = fractionDigits[fracLead..fracTrim];
            pow10 = (long)exponent - fracTrim;
        }

        if (pow10 < 0)
        {
            return ExactIntegerKind.NotInteger;
        }

        // Signed int64 magnitudes have at most 19 decimal digits (9223372036854775808).
        if (sigInt.Length > 19 || sigFrac.Length > 19)
        {
            return ExactIntegerKind.OutOfRange;
        }

        var sigLength = sigInt.Length + sigFrac.Length;
        if (sigLength > 19 || pow10 > 19 - sigLength)
        {
            return ExactIntegerKind.OutOfRange;
        }

        ulong magnitude = 0;
        foreach (var digit in sigInt)
        {
            magnitude = (magnitude * 10) + (ulong)(digit - '0');
        }

        foreach (var digit in sigFrac)
        {
            magnitude = (magnitude * 10) + (ulong)(digit - '0');
        }

        for (var s = 0; s < pow10; s++)
        {
            magnitude *= 10;
        }

        const ulong MAX_NEGATIVE_MAGNITUDE = 9_223_372_036_854_775_808UL;
        if (negative)
        {
            if (magnitude > MAX_NEGATIVE_MAGNITUDE)
            {
                return ExactIntegerKind.OutOfRange;
            }

            value = magnitude == MAX_NEGATIVE_MAGNITUDE ? long.MinValue : -(long)magnitude;
            return ExactIntegerKind.InRange;
        }

        if (magnitude > long.MaxValue)
        {
            return ExactIntegerKind.OutOfRange;
        }

        value = (long)magnitude;
        return ExactIntegerKind.InRange;
    }

    private static void Attach(Stack<Frame> stack, ref JsonNode? root, JsonNode value)
    {
        if (stack.Count == 0)
        {
            root = value;
            return;
        }

        var parent = stack.Peek();
        if (parent.IsObject)
        {
            parent.Members!.Add(new KeyValuePair<string, JsonNode>(parent.PendingKey!, value));
            parent.PendingKey = null;
        }
        else
        {
            parent.Items!.Add(value);
        }
    }

    private static bool IsUnpairedSurrogateFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (
                message.Contains("surrogate", StringComparison.OrdinalIgnoreCase)
                || message.Contains("UTF-16", StringComparison.OrdinalIgnoreCase)
                || message.Contains("UTF16", StringComparison.OrdinalIgnoreCase)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDepthFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (
                message.Contains("maximum allowed depth", StringComparison.OrdinalIgnoreCase)
                || message.Contains("CurrentDepth", StringComparison.Ordinal)
                || message.Contains("MaxDepth", StringComparison.Ordinal)
            )
            {
                return true;
            }
        }

        return false;
    }

    private enum ExactIntegerKind
    {
        InRange,
        OutOfRange,
        NotInteger,
    }

    private sealed class Frame
    {
        private Frame(
            bool isObject,
            List<JsonNode>? items,
            List<KeyValuePair<string, JsonNode>>? members
        )
        {
            IsObject = isObject;
            Items = items;
            Members = members;
        }

        public bool IsObject { get; }

        public List<JsonNode>? Items { get; }

        public List<KeyValuePair<string, JsonNode>>? Members { get; }

        public string? PendingKey { get; set; }

        public static Frame ForArray() => new(false, [], null);

        public static Frame ForObject() => new(true, null, []);
    }
}
