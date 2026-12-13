// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>The value of an object slot: its members by position, as the layout of the catalog orders them.</summary>
internal sealed class ObjectValue(object[] values)
{
    internal object[] Values { get; } = values;
}

/// <summary>The value of a union slot: the index of its case and the members of that case.</summary>
internal sealed class UnionValue(int caseIndex, ObjectValue members)
{
    internal int CaseIndex { get; } = caseIndex;

    internal ObjectValue Members { get; } = members;
}

/// <summary>
/// An object type of the fixture seen through the library: the members, in the position order the catalog derives
/// by the rank rule, are written and read with <see cref="JsonWriter.WriteMemberName"/> and
/// <see cref="JsonReader.ReadMemberName"/> on JSON and as the items of an array on MessagePack, each with the
/// element of its type. This is the interpreter of the
/// test project, driven by the catalog; it stands in for the code the generator of a later slice writes, and it
/// holds no member list of its own. On MessagePack the shape opens an array of one item per member
/// (<see cref="MessagePackReader.ReadObjectBegin"/>) and the members follow in position order.
/// </summary>
internal sealed class ObjectElement : ElementCodec
{
    private readonly string[] _names;
    private readonly ElementCodec[] _members;

    internal ObjectElement(string[] names, ElementCodec[] members)
    {
        _names = names;
        _members = members;
        Shape = new ObjectShape(names);
    }

    internal ObjectShape Shape { get; }

    internal override object ParseValue(JsonElement value) =>
        ParseEntries([.. value.GetProperty("members").EnumerateArray()]);

    /// <summary>The members of a vector value, <c>{"name": …, "value": …}</c> each, in wire order.</summary>
    internal ObjectValue ParseEntries(JsonElement[] entries)
    {
        var names = entries.Select(e => e.GetProperty("name").GetString()!);
        if (!names.SequenceEqual(_names))
        {
            throw new InvalidOperationException(
                $"the vector lists the members {string.Join(",", names)}, the layout is {string.Join(",", _names)}"
            );
        }

        return new ObjectValue([
            .. entries.Select(
                (e, i) =>
                {
                    var member = e.GetProperty("value");
                    return member.TryGetProperty("null", out _)
                        ? NullValue.Instance
                        : _members[i].ParseValue(member);
                }
            ),
        ]);
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var reason = writer.WriteObjectBegin(Shape);
        if (reason == WireReason.None)
        {
            reason = WriteMembers(ref writer, (ObjectValue)value);
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadObjectBegin(Shape);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = ReadMembers(ref reader, out var read);
        if (reason == WireReason.None)
        {
            value = read;
        }

        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var reason = writer.WriteObjectStart();
        if (reason == WireReason.None)
        {
            reason = WriteMembers(ref writer, (ObjectValue)value);
        }

        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadObjectBegin();
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = ReadMembers(ref reader, out var read);
        if (reason == WireReason.None)
        {
            value = read;
        }

        return reason;
    }

    internal override bool Same(object left, object right) =>
        left is ObjectValue a
        && right is ObjectValue b
        && a.Values.Length == b.Values.Length
        && a.Values.Select((v, i) => _members[i].Same(v, b.Values[i])).All(same => same);

    internal override object RandomValue(Prng prng) =>
        new ObjectValue([.. _members.Select(m => m.RandomValue(prng))]);

    /// <summary>The members of an object (or a union case) on MessagePack, in position order, after its array was opened; the caller closes the array.</summary>
    internal WireReason WriteMembers(ref MessagePackWriter writer, ObjectValue value)
    {
        for (var i = 0; i < _members.Length; i++)
        {
            var member = value.Values[i];
            if (member is NullValue && _members[i] is not NullableElement)
            {
                return WireReason.NullNotAllowed;
            }

            var reason = _members[i].Write(ref writer, member);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        return WireReason.None;
    }

    /// <summary>The members of an object (or a union case) on MessagePack, then the end of its array: what the generated code does after <see cref="MessagePackReader.ReadObjectBegin"/>.</summary>
    internal WireReason ReadMembers(ref MessagePackReader reader, out ObjectValue? value)
    {
        value = null;
        var values = new object[_members.Length];
        for (var i = 0; i < _members.Length; i++)
        {
            var reason = _members[i].Read(ref reader, out var member);
            if (reason != WireReason.None)
            {
                return reason;
            }

            values[i] = member!;
        }

        reader.EndContainer();
        value = new ObjectValue(values);
        return WireReason.None;
    }

    /// <summary>The members, then the closing brace: what the generated code of a type does after it opened the object (or the union).</summary>
    internal WireReason WriteMembers(ref JsonWriter writer, ObjectValue value)
    {
        for (var i = 0; i < _members.Length; i++)
        {
            var member = value.Values[i];
            if (member is NullValue && _members[i] is not NullableElement)
            {
                return WireReason.NullNotAllowed;
            }

            writer.WriteMemberName(Shape, i);
            var reason = _members[i].Write(ref writer, member);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        return WireReason.None;
    }

    internal WireReason ReadMembers(ref JsonReader reader, out ObjectValue? value)
    {
        value = null;
        var values = new object[_members.Length];
        for (var i = 0; i < _members.Length; i++)
        {
            var reason = reader.ReadMemberName(Shape, i);
            if (reason == WireReason.None)
            {
                reason = _members[i].Read(ref reader, out var member);
                values[i] = member!;
            }

            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        var end = reader.ReadObjectEnd(Shape);
        if (end == WireReason.None)
        {
            value = new ObjectValue(values);
        }

        return end;
    }
}

/// <summary>A union type of the fixture seen through the library: <c>$type</c> first, then the members of the case; on MessagePack the tag first, then the members.</summary>
internal sealed class UnionElement : ElementCodec
{
    private readonly string[] _ids;
    private readonly ObjectElement[] _cases;
    private readonly UnionShape _shape;
    private readonly ObjectShape[] _caseShapes;

    internal UnionElement(string[] ids, ObjectElement[] cases)
    {
        _ids = ids;
        _cases = cases;
        _shape = new UnionShape(ids);
        _caseShapes = [.. cases.Select(c => c.Shape)];
    }

    internal override object ParseValue(JsonElement value)
    {
        var entries = value.GetProperty("members").EnumerateArray().ToArray();
        if (entries[0].GetProperty("name").GetString() != "$type")
        {
            throw new InvalidOperationException("the vector of a union does not start with $type");
        }

        var id = entries[0].GetProperty("value").GetProperty("text").GetString()!;
        var index = Array.IndexOf(_ids, id);
        if (index < 0)
        {
            throw new InvalidOperationException($"the vector names the case {id}");
        }

        return new UnionValue(index, _cases[index].ParseEntries([.. entries.Skip(1)]));
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var union = (UnionValue)value;
        var reason = writer.WriteUnionBegin(_shape, union.CaseIndex, _caseShapes[union.CaseIndex]);
        if (reason == WireReason.None)
        {
            reason = _cases[union.CaseIndex].WriteMembers(ref writer, union.Members);
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadUnionBegin(_shape, _caseShapes, out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = _cases[index].ReadMembers(ref reader, out var members);
        if (reason == WireReason.None)
        {
            value = new UnionValue(index, members!);
        }

        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var union = (UnionValue)value;
        var reason = writer.WriteUnionBegin(_shape, union.CaseIndex);
        if (reason == WireReason.None)
        {
            reason = _cases[union.CaseIndex].WriteMembers(ref writer, union.Members);
        }

        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadUnionBegin(_shape, out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = _cases[index].ReadMembers(ref reader, out var members);
        if (reason == WireReason.None)
        {
            value = new UnionValue(index, members!);
        }

        return reason;
    }

    internal override object RandomValue(Prng prng)
    {
        var index = prng.Next(_cases.Length);
        return new UnionValue(index, (ObjectValue)_cases[index].RandomValue(prng));
    }

    internal override bool Same(object left, object right) =>
        left is UnionValue a
        && right is UnionValue b
        && a.CaseIndex == b.CaseIndex
        && _cases[a.CaseIndex].Same(a.Members, b.Members);
}

/// <summary>
/// The <c>json</c> kind on both wires: the tree of the library.
/// </summary>
internal sealed class JsonTreeElement : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        value.TryGetProperty("nested", out _) ? ParseNested(Nesting.Read(value)) : Parse(value);

    internal override object ParseNested(Nesting nesting)
    {
        JsonNode? inner = nesting.Leaf is { } leaf ? Parse(leaf) : null;
        for (var level = nesting.Levels - 1; level >= 0; level--)
        {
            if (nesting.Container(level) == "map")
            {
                var members = inner is null
                    ? Array.Empty<KeyValuePair<string, JsonNode>>()
                    : [new KeyValuePair<string, JsonNode>("a", inner)];
                _ = JsonNode.TryFromObject(members, out inner);
            }
            else
            {
                inner = JsonNode.FromArray(inner is null ? [] : [inner]);
            }
        }

        return inner!;
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value) =>
        writer.WriteJsonValue((JsonNode)value);

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        var reason = reader.ReadJsonValue(out var node);
        value = node;
        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value) =>
        writer.WriteJsonValue((JsonNode)value);

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        var reason = reader.ReadJsonValue(out var node);
        value = node;
        return reason;
    }

    internal override bool Same(object left, object right) =>
        Equal((JsonNode)left, (JsonNode)right);

    internal override object RandomValue(Prng prng) => RandomNode(prng, 0);

    /// <summary>A tree of at most five levels: every kind of value, numbers of every size, strings that lean on the characters with a rule of their own.</summary>
    private static JsonNode RandomNode(Prng prng, int depth)
    {
        switch (prng.Next(depth >= 4 ? 5 : 7))
        {
            case 0:
                return JsonNode.Null;
            case 1:
                return JsonNode.FromBoolean(prng.Next(2) == 1);
            case 2:
                return JsonNode.FromInteger(
                    prng.Next(8) == 0
                        ? (prng.Next(2) == 0 ? long.MinValue : long.MaxValue)
                        : (long)prng.NextUInt64() >> prng.Next(64)
                );
            case 3:
                return JsonNode.FromNumber(RandomNumber(prng));
            case 4:
                return JsonNode.FromString(
                    (string)WireKindCodecs.Scalar("string")!.RandomValue(prng)
                );
            case 5:
                return JsonNode.FromArray([
                    .. Enumerable.Range(0, prng.Next(5)).Select(_ => RandomNode(prng, depth + 1)),
                ]);
            default:
                var keys = new HashSet<string>();
                var members = new List<KeyValuePair<string, JsonNode>>();
                for (var i = prng.Next(5); i > 0; i--)
                {
                    var key = (string)WireKindCodecs.Scalar("string")!.RandomValue(prng);
                    if (keys.Add(key))
                    {
                        members.Add(new(key, RandomNode(prng, depth + 1)));
                    }
                }

                _ = JsonNode.TryFromObject(members.ToArray(), out var node);
                return node!;
        }
    }

    /// <summary>A binary64 the writer accepts: finite and not a whole number (OT-WIRE-542).</summary>
    private static double RandomNumber(Prng prng)
    {
        if (prng.Next(2) == 0)
        {
            return ((prng.Next(2_000_000) - 1_000_000) / 1024.0) + (1 / 2048.0);
        }

        while (true)
        {
            var value = BitConverter.UInt64BitsToDouble(prng.NextUInt64());
            if (double.IsFinite(value) && !double.IsInteger(value))
            {
                return value;
            }
        }
    }

    /// <summary>Structural equality of two trees; numbers are equal when their bits are.</summary>
    internal static bool Equal(JsonNode a, JsonNode b)
    {
        if (a.Kind != b.Kind)
        {
            return false;
        }

        switch (a.Kind)
        {
            case JsonKind.Null:
                return true;
            case JsonKind.Boolean:
                return a.AsBoolean == b.AsBoolean;
            case JsonKind.WholeNumber:
                return a.AsInteger == b.AsInteger;
            case JsonKind.Number:
                return BitConverter.DoubleToInt64Bits(a.AsNumber)
                    == BitConverter.DoubleToInt64Bits(b.AsNumber);
            case JsonKind.Text:
                return string.Equals(a.AsString, b.AsString, StringComparison.Ordinal);
            case JsonKind.Array:
                var left = a.Items;
                var right = b.Items;
                if (left.Length != right.Length)
                {
                    return false;
                }

                for (var i = 0; i < left.Length; i++)
                {
                    if (!Equal(left[i], right[i]))
                    {
                        return false;
                    }
                }

                return true;
            default:
                var leftMembers = a.Members;
                var rightMembers = b.Members;
                if (leftMembers.Length != rightMembers.Length)
                {
                    return false;
                }

                for (var i = 0; i < leftMembers.Length; i++)
                {
                    if (
                        !string.Equals(
                            leftMembers[i].Key,
                            rightMembers[i].Key,
                            StringComparison.Ordinal
                        ) || !Equal(leftMembers[i].Value, rightMembers[i].Value)
                    )
                    {
                        return false;
                    }
                }

                return true;
        }
    }

    private static JsonNode Parse(JsonElement value)
    {
        if (value.TryGetProperty("null", out _))
        {
            return JsonNode.Null;
        }

        if (value.TryGetProperty("bool", out var boolean))
        {
            return JsonNode.FromBoolean(boolean.GetBoolean());
        }

        if (value.TryGetProperty("int", out var integer))
        {
            return JsonNode.FromInteger(
                (long)BigInteger.Parse(integer.GetString()!, CultureInfo.InvariantCulture)
            );
        }

        if (value.TryGetProperty("bits", out var bits))
        {
            var text = bits.GetString()!;
            return text.Length == 16
                ? JsonNode.FromNumber(
                    BitConverter.UInt64BitsToDouble(
                        ulong.Parse(
                            text,
                            NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture
                        )
                    )
                )
                : throw new InvalidOperationException(
                    "a json number is the 16 hex digits of a binary64"
                );
        }

        if (value.TryGetProperty("text", out var text64))
        {
            return JsonNode.FromString(text64.GetString()!);
        }

        if (value.TryGetProperty("items", out var items))
        {
            return JsonNode.FromArray([.. items.EnumerateArray().Select(Parse)]);
        }

        var members = value
            .GetProperty("members")
            .EnumerateArray()
            .Select(m => new KeyValuePair<string, JsonNode>(
                m.GetProperty("name").GetString()!,
                Parse(m.GetProperty("value"))
            ))
            .ToArray();
        var reason = JsonNode.TryFromObject(members, out var node);
        return reason == WireReason.None
            ? node!
            : throw new InvalidOperationException(
                $"the vector's json object was refused: {reason.ToCode()}"
            );
    }
}
