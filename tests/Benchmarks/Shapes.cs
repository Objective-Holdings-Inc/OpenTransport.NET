// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Serialization.Tests.HandWritten;

namespace OpenTransport.Benchmarks;

/// <summary>Twenty members: ten <c>int32</c>, four nullable <c>int32</c>, six strings, in the position order of their names.</summary>
internal sealed class Twenty
{
    internal int[] Ints { get; } = new int[10];

    internal int?[] Nullables { get; } = new int?[4];

    internal string[] Strings { get; } = new string[6];

    internal static Twenty Sample()
    {
        var value = new Twenty();
        for (var i = 0; i < 10; i++)
        {
            value.Ints[i] = (i * 1000003) - 4_000_000;
        }

        value.Nullables[0] = 5;
        value.Nullables[2] = -70000;
        for (var i = 0; i < 6; i++)
        {
            value.Strings[i] = $"value {i}";
        }

        return value;
    }
}

internal static class TwentyCodec
{
    internal static readonly ObjectShape Shape = new(
        "i0",
        "i1",
        "i2",
        "i3",
        "i4",
        "i5",
        "i6",
        "i7",
        "i8",
        "i9",
        "n0",
        "n1",
        "n2",
        "n3",
        "s0",
        "s1",
        "s2",
        "s3",
        "s4",
        "s5"
    );

    internal static WireReason Write(ref MessagePackWriter writer, Twenty value)
    {
        var reason = writer.WriteObjectBegin(Shape);
        if (reason != WireReason.None)
        {
            return reason;
        }

        for (var i = 0; i < 10; i++)
        {
            writer.WriteInt32(value.Ints[i]);
        }

        for (var i = 0; i < 4; i++)
        {
            if (value.Nullables[i] is { } number)
            {
                writer.WriteInt32(number);
            }
            else
            {
                writer.WriteNull();
            }
        }

        for (var i = 0; i < 6 && reason == WireReason.None; i++)
        {
            reason = writer.WriteString(value.Strings[i]);
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal static WireReason Read(ref MessagePackReader reader, out Twenty? value)
    {
        value = null;
        var result = new Twenty();
        var reason = reader.ReadObjectBegin(Shape);
        for (var i = 0; i < 10 && reason == WireReason.None; i++)
        {
            reason = reader.ReadInt32(out result.Ints[i]);
        }

        for (var i = 0; i < 4 && reason == WireReason.None; i++)
        {
            reason = reader.ReadNullable(out var isNull);
            if (reason == WireReason.None && !isNull)
            {
                reason = reader.ReadInt32(out var number);
                result.Nullables[i] = number;
            }
        }

        for (var i = 0; i < 6 && reason == WireReason.None; i++)
        {
            reason = reader.ReadString(out var text);
            result.Strings[i] = text.ToString();
        }

        if (reason == WireReason.None)
        {
            reader.EndContainer();
            value = result;
        }

        return reason;
    }

    internal static WireReason Write(ref JsonWriter writer, Twenty value)
    {
        var reason = writer.WriteObjectStart();
        if (reason != WireReason.None)
        {
            return reason;
        }

        for (var i = 0; i < 10; i++)
        {
            writer.WriteMemberName(Shape, i);
            JsonScalars.WriteInt32(ref writer, value.Ints[i]);
        }

        for (var i = 0; i < 4; i++)
        {
            writer.WriteMemberName(Shape, 10 + i);
            JsonScalars.WriteNullableInt32(ref writer, value.Nullables[i]);
        }

        for (var i = 0; i < 6 && reason == WireReason.None; i++)
        {
            writer.WriteMemberName(Shape, 14 + i);
            reason = writer.WriteString(value.Strings[i]);
        }

        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal static WireReason Read(ref JsonReader reader, out Twenty? value)
    {
        value = null;
        var result = new Twenty();
        var reason = reader.ReadObjectBegin();
        for (var i = 0; i < 10 && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(Shape, i);
            if (reason == WireReason.None)
            {
                reason = JsonScalars.ReadInt32(ref reader, out var number);
                result.Ints[i] = number;
            }
        }

        for (var i = 0; i < 4 && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(Shape, 10 + i);
            if (reason == WireReason.None)
            {
                reason = JsonScalars.ReadNullableInt32(ref reader, out var number);
                result.Nullables[i] = number;
            }
        }

        for (var i = 0; i < 6 && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(Shape, 14 + i);
            if (reason == WireReason.None)
            {
                reason = JsonScalars.ReadString(ref reader, out var text);
                result.Strings[i] = text;
            }
        }

        reason = reason == WireReason.None ? reader.ReadObjectEnd(Shape) : reason;
        if (reason == WireReason.None)
        {
            value = result;
        }

        return reason;
    }
}

/// <summary>A tree of about a hundred nodes: ten records of nine members each, the members of every kind.</summary>
internal static class TreeBuilder
{
    internal static JsonNode Build()
    {
        var rows = new List<JsonNode>();
        for (var row = 0; row < 10; row++)
        {
            var members = new List<KeyValuePair<string, JsonNode>>
            {
                new("a", JsonNode.FromInteger(row * 1_000_003L)),
                new("b", JsonNode.FromString($"row {row}")),
                new("c", JsonNode.FromBoolean(row % 2 == 0)),
                new("d", JsonNode.Null),
                new("e", JsonNode.FromNumber(row + 0.5)),
                new(
                    "f",
                    JsonNode.FromArray([
                        JsonNode.FromInteger(1),
                        JsonNode.FromInteger(2),
                        JsonNode.FromInteger(3),
                    ])
                ),
                new("g", JsonNode.FromString("a longer string value with some text in it")),
                new("h", JsonNode.FromNumber(-row - 0.25)),
                new("i", JsonNode.FromInteger(-row)),
            };
            _ = JsonNode.TryFromObject(members.ToArray(), out var node);
            rows.Add(node!);
        }

        return JsonNode.FromArray(rows.ToArray());
    }

    internal static int Count(JsonNode node)
    {
        var count = 1;
        switch (node.Kind)
        {
            case JsonKind.Array:
                foreach (var item in node.Items)
                {
                    count += Count(item);
                }

                break;
            case JsonKind.Record:
                foreach (var member in node.Members)
                {
                    count += Count(member.Value);
                }

                break;
            default:
                break;
        }

        return count;
    }
}
