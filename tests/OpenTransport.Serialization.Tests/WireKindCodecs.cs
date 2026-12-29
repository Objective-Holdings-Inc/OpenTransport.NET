// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>The value of a nullable slot that holds null (the vector value <c>{"null": true}</c>).</summary>
internal sealed class NullValue
{
    internal static readonly NullValue Instance = new();

    private NullValue() { }
}

/// <summary>
/// The value <c>{"nested": n, "shape": …, "leaf": …}</c> of the depth vectors (<c>vectors/README.md</c>, value
/// encodings): n containers, one item per level, the innermost holding the leaf when there is one and nothing
/// otherwise. The shape names the container of each level, outermost first, and repeats: <c>list</c>, <c>map</c>
/// (one member named <c>a</c> per level), <c>list-map</c> or <c>map-list</c>.
/// </summary>
internal sealed record Nesting(int Levels, string[] Shape, JsonElement? Leaf)
{
    internal static Nesting Read(JsonElement value)
    {
        var shape = value.TryGetProperty("shape", out var s) ? s.GetString()! : "list";
        return new Nesting(
            value.GetProperty("nested").GetInt32(),
            shape.Split('-'),
            value.TryGetProperty("leaf", out var leaf) ? leaf : null
        );
    }

    /// <summary>The container of a level, 0 for the outermost.</summary>
    internal string Container(int level) => Shape[level % Shape.Length];

    /// <summary>The same nesting seen from the level below: one level less, the shape rotated by one.</summary>
    internal Nesting Inner() =>
        this with
        {
            Levels = Levels - 1,
            Shape = [.. Shape.Skip(1), Shape[0]],
        };
}

/// <summary>The value a <c>json</c> slot holds in the depth vectors: a chain of containers, one item per level, the innermost empty.</summary>
internal sealed class JsonChain(string[] containers)
{
    internal string[] Containers { get; } = containers;
}

internal delegate WireReason MsgPackReadElement<T>(ref MessagePackReader reader, out T value);

internal delegate WireReason MsgPackWriteElement<T>(ref MessagePackWriter writer, T value);

internal delegate WireReason JsonReadElement<T>(ref JsonReader reader, out T value);

internal delegate WireReason JsonWriteElement<T>(ref JsonWriter writer, T value);

/// <summary>
/// A kind or slot that can sit inside a list, a map or a nullable: it reads and writes one value from an open
/// reader or writer. These classes are what generated code does for each slot, written out by hand for the
/// vector runner and the property tests.
/// </summary>
internal abstract class ElementCodec
{
    internal abstract object ParseValue(JsonElement value);

    internal abstract WireReason Write(ref MessagePackWriter writer, object value);

    internal abstract WireReason Write(ref JsonWriter writer, object value);

    internal abstract WireReason Read(ref MessagePackReader reader, out object? value);

    internal abstract WireReason Read(ref JsonReader reader, out object? value);

    internal abstract bool Same(object left, object right);

    internal virtual object RandomValue(Prng prng) =>
        throw new NotSupportedException("no random value for this slot");

    /// <summary>The value of this slot when it is the container the depth vectors nest: <see cref="Nesting.Levels"/> levels, this one the outermost.</summary>
    internal virtual object ParseNested(Nesting nesting) =>
        throw new InvalidOperationException("this slot is not a container");

    /// <summary>The vector names the container of this level; a slot of another kind is a vector the runner cannot run, not one to bend.</summary>
    protected static void RequireContainer(Nesting nesting, string expected)
    {
        if (nesting.Container(0) != expected)
        {
            throw new InvalidOperationException(
                $"the vector nests a {nesting.Container(0)} where the slot holds a {expected}"
            );
        }
    }
}

internal sealed class ScalarElement<T>(
    Func<JsonElement, T> parse,
    MsgPackWriteElement<T> msgPackWrite,
    MsgPackReadElement<T> msgPackRead,
    JsonWriteElement<T> jsonWrite,
    JsonReadElement<T> jsonRead,
    Func<T, T, bool> same,
    Func<Prng, T>? random = null
) : ElementCodec
    where T : notnull
{
    internal override object ParseValue(JsonElement value) => parse(value);

    internal override WireReason Write(ref MessagePackWriter writer, object value) =>
        msgPackWrite(ref writer, (T)value);

    internal override WireReason Write(ref JsonWriter writer, object value) =>
        jsonWrite(ref writer, (T)value);

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        var reason = msgPackRead(ref reader, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        var reason = jsonRead(ref reader, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override bool Same(object left, object right) => same((T)left, (T)right);

    internal override object RandomValue(Prng prng) =>
        random is null ? base.RandomValue(prng) : random(prng);
}

internal sealed class ListElement(ElementCodec inner) : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        value.TryGetProperty("nested", out _)
            ? ParseNested(Nesting.Read(value))
            : value.GetProperty("items").EnumerateArray().Select(inner.ParseValue).ToArray();

    internal override object ParseNested(Nesting nesting)
    {
        RequireContainer(nesting, "list");
        if (nesting.Levels == 1)
        {
            return nesting.Leaf is { } leaf
                ? new[] { inner.ParseValue(leaf) }
                : Array.Empty<object>();
        }

        return new[] { inner.ParseNested(nesting.Inner()) };
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var items = (object[])value;
        var reason = writer.WriteArrayHeader(items.Length);
        foreach (var item in items)
        {
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = inner.Write(ref writer, item);
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var reason = writer.WriteArrayStart();
        foreach (var item in (object[])value)
        {
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = inner.Write(ref writer, item);
        }

        if (reason == WireReason.None)
        {
            writer.WriteArrayEnd();
        }

        return reason;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadArrayHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var items = new object[count];
        for (var i = 0; i < count; i++)
        {
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            items[i] = item!;
        }

        reader.EndContainer();
        value = items;
        return WireReason.None;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadArrayStart(out var hasItems);
        var items = new List<object>();
        while (reason == WireReason.None && hasItems)
        {
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            items.Add(item!);
            reason = reader.ReadArrayNext(out hasItems);
        }

        if (reason == WireReason.None)
        {
            value = items.ToArray();
        }

        return reason;
    }

    internal override bool Same(object left, object right)
    {
        var a = (object[])left;
        var b = (object[])right;
        return a.Length == b.Length && a.Zip(b).All(pair => inner.Same(pair.First, pair.Second));
    }

    internal override object RandomValue(Prng prng) =>
        Enumerable.Range(0, prng.Next(6)).Select(_ => inner.RandomValue(prng)).ToArray();
}

internal sealed class MapElement(ElementCodec inner) : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        value.TryGetProperty("nested", out _)
            ? ParseNested(Nesting.Read(value))
            : value
                .GetProperty("members")
                .EnumerateArray()
                .Select(m => new KeyValuePair<string, object>(
                    m.GetProperty("name").GetString()!,
                    inner.ParseValue(m.GetProperty("value"))
                ))
                .ToArray();

    internal override object ParseNested(Nesting nesting)
    {
        RequireContainer(nesting, "map");
        if (nesting.Levels == 1 && nesting.Leaf is null)
        {
            return Array.Empty<KeyValuePair<string, object>>();
        }

        return new[]
        {
            new KeyValuePair<string, object>(
                "a",
                nesting.Levels == 1
                    ? inner.ParseValue(nesting.Leaf!.Value)
                    : inner.ParseNested(nesting.Inner())
            ),
        };
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var entries = (KeyValuePair<string, object>[])value;
        var reason = writer.WriteMapHeader(entries.Length);
        var previous = string.Empty;
        for (var i = 0; i < entries.Length && reason == WireReason.None; i++)
        {
            reason = writer.WriteMapKey(i, previous, entries[i].Key);
            if (reason == WireReason.None)
            {
                reason = inner.Write(ref writer, entries[i].Value);
            }

            previous = entries[i].Key;
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var entries = (KeyValuePair<string, object>[])value;
        var reason = writer.WriteObjectStart();
        var previous = string.Empty;
        for (var i = 0; i < entries.Length && reason == WireReason.None; i++)
        {
            reason = writer.WriteMapKey(i, previous, entries[i].Key);
            if (reason == WireReason.None)
            {
                reason = inner.Write(ref writer, entries[i].Value);
            }

            previous = entries[i].Key;
        }

        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadMapHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var entries = new KeyValuePair<string, object>[count];
        WireString previous = default;
        WireString key = default;
        for (var i = 0; i < count; i++)
        {
            reason = reader.ReadMapKey(i, previous, out key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            previous = key;
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            entries[i] = new KeyValuePair<string, object>(key.ToString(), item!);
        }

        reader.EndContainer();
        value = entries;
        return WireReason.None;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadObjectStart(out var hasEntries);
        var entries = new List<KeyValuePair<string, object>>();
        WireString previous = default;
        WireString key = default;
        for (var i = 0; reason == WireReason.None && hasEntries; i++)
        {
            reason = reader.ReadMapKey(i, previous, out key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            previous = key;
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            entries.Add(new KeyValuePair<string, object>(key.ToString(), item!));
            reason = reader.ReadObjectNext(out hasEntries);
        }

        if (reason == WireReason.None)
        {
            value = entries.ToArray();
        }

        return reason;
    }

    internal override bool Same(object left, object right)
    {
        var a = (KeyValuePair<string, object>[])left;
        var b = (KeyValuePair<string, object>[])right;
        return a.Length == b.Length
            && a.Zip(b)
                .All(pair =>
                    pair.First.Key == pair.Second.Key
                    && inner.Same(pair.First.Value, pair.Second.Value)
                );
    }

    internal override object RandomValue(Prng prng)
    {
        var keys = new SortedSet<string>(
            Enumerable
                .Range(0, prng.Next(6))
                .Select(_ => (string)WireKindCodecs.Scalar("string")!.RandomValue(prng)),
            Comparer<string>.Create(MapKeyOrderCompare)
        );
        return keys.Select(k => new KeyValuePair<string, object>(k, inner.RandomValue(prng)))
            .ToArray();
    }

    private static int MapKeyOrderCompare(string left, string right) =>
        MapKeyOrder.Compare(left, right);
}

/// <summary>A <c>map&lt;uuid,V&gt;</c> slot (OT-WIRE-513): the keys are <see cref="Guid"/> values, written as <c>fixext 16</c> and as canonical text, in ascending order of their 16 bytes.</summary>
internal sealed class UuidMapElement(ElementCodec inner) : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        value
            .GetProperty("members")
            .EnumerateArray()
            .Select(m => new KeyValuePair<Guid, object>(
                Guid.ParseExact(m.GetProperty("name").GetString()!, "D"),
                inner.ParseValue(m.GetProperty("value"))
            ))
            .ToArray();

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var entries = (KeyValuePair<Guid, object>[])value;
        var reason = writer.WriteMapHeader(entries.Length);
        var previous = Guid.Empty;
        for (var i = 0; i < entries.Length && reason == WireReason.None; i++)
        {
            reason = writer.WriteMapUuidKey(i, previous, entries[i].Key);
            if (reason == WireReason.None)
            {
                reason = inner.Write(ref writer, entries[i].Value);
            }

            previous = entries[i].Key;
        }

        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var entries = (KeyValuePair<Guid, object>[])value;
        var reason = writer.WriteObjectStart();
        var previous = Guid.Empty;
        for (var i = 0; i < entries.Length && reason == WireReason.None; i++)
        {
            reason = writer.WriteMapUuidKey(i, previous, entries[i].Key);
            if (reason == WireReason.None)
            {
                reason = inner.Write(ref writer, entries[i].Value);
            }

            previous = entries[i].Key;
        }

        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadMapHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var entries = new KeyValuePair<Guid, object>[count];
        var previous = Guid.Empty;
        for (var i = 0; i < count; i++)
        {
            reason = reader.ReadMapUuidKey(i, previous, out var key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            previous = key;
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            entries[i] = new KeyValuePair<Guid, object>(key, item!);
        }

        reader.EndContainer();
        value = entries;
        return WireReason.None;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadObjectStart(out var hasEntries);
        var entries = new List<KeyValuePair<Guid, object>>();
        var previous = Guid.Empty;
        for (var i = 0; reason == WireReason.None && hasEntries; i++)
        {
            reason = reader.ReadMapUuidKey(i, previous, out var key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            previous = key;
            reason = inner.Read(ref reader, out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            entries.Add(new KeyValuePair<Guid, object>(key, item!));
            reason = reader.ReadObjectNext(out hasEntries);
        }

        if (reason == WireReason.None)
        {
            value = entries.ToArray();
        }

        return reason;
    }

    internal override bool Same(object left, object right)
    {
        var a = (KeyValuePair<Guid, object>[])left;
        var b = (KeyValuePair<Guid, object>[])right;
        return a.Length == b.Length
            && a.Zip(b)
                .All(pair =>
                    pair.First.Key == pair.Second.Key
                    && inner.Same(pair.First.Value, pair.Second.Value)
                );
    }

    internal override object RandomValue(Prng prng)
    {
        var keys = new SortedSet<Guid>(
            Enumerable
                .Range(0, prng.Next(6))
                .Select(_ => (Guid)WireKindCodecs.Scalar("uuid")!.RandomValue(prng)),
            Comparer<Guid>.Create(WireUuid.Compare)
        );
        return keys.Select(k => new KeyValuePair<Guid, object>(k, inner.RandomValue(prng)))
            .ToArray();
    }
}

internal sealed class NullableElement(ElementCodec inner) : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        value.TryGetProperty("null", out _) ? NullValue.Instance : inner.ParseValue(value);

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        if (value is NullValue)
        {
            writer.WriteNull();
            return WireReason.None;
        }

        return inner.Write(ref writer, value);
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        if (value is NullValue)
        {
            writer.WriteNull();
            return WireReason.None;
        }

        return inner.Write(ref writer, value);
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadNullable(out var isNull);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (isNull)
        {
            value = NullValue.Instance;
            return WireReason.None;
        }

        return inner.Read(ref reader, out value);
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var reason = reader.ReadNullable(out var isNull);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (isNull)
        {
            value = NullValue.Instance;
            return WireReason.None;
        }

        return inner.Read(ref reader, out value);
    }

    internal override bool Same(object left, object right) =>
        left is NullValue ? right is NullValue : right is not NullValue && inner.Same(left, right);

    internal override object RandomValue(Prng prng) =>
        prng.Next(3) == 0 ? NullValue.Instance : inner.RandomValue(prng);
}

/// <summary>
/// A <c>json</c> slot inside a list or a map, as far as the depth vectors reach it: a chain of containers, one item
/// per level, the innermost empty. It writes both container kinds and reads lists only; the whole <c>json</c> kind
/// arrives with the objects slice, and a vector that needs more fails to parse here rather than pass.
/// </summary>
internal sealed class JsonChainElement : ElementCodec
{
    internal override object ParseValue(JsonElement value) =>
        throw new InvalidOperationException(
            "a json value other than a nested chain is not run yet"
        );

    internal override object ParseNested(Nesting nesting)
    {
        if (nesting.Leaf is not null)
        {
            throw new InvalidOperationException("a leaf inside a json tree is not run yet");
        }

        return new JsonChain([
            .. Enumerable.Range(0, nesting.Levels).Select(level => nesting.Container(level)),
        ]);
    }

    internal override WireReason Write(ref MessagePackWriter writer, object value)
    {
        var containers = ((JsonChain)value).Containers;
        for (var i = 0; i < containers.Length; i++)
        {
            var count = i < containers.Length - 1 ? 1 : 0;
            var reason =
                containers[i] == "map"
                    ? writer.WriteMapHeader(count)
                    : writer.WriteArrayHeader(count);
            if (reason == WireReason.None && containers[i] == "map" && count == 1)
            {
                reason = writer.WriteMapKey(0, string.Empty, "a");
            }

            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        for (var i = 0; i < containers.Length; i++)
        {
            writer.EndContainer();
        }

        return WireReason.None;
    }

    internal override WireReason Write(ref JsonWriter writer, object value)
    {
        var containers = ((JsonChain)value).Containers;
        for (var i = 0; i < containers.Length; i++)
        {
            var map = containers[i] == "map";
            var reason = map ? writer.WriteObjectStart() : writer.WriteArrayStart();
            if (reason == WireReason.None && map && i < containers.Length - 1)
            {
                reason = writer.WriteMapKey(0, string.Empty, "a");
            }

            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        for (var i = containers.Length - 1; i >= 0; i--)
        {
            if (containers[i] == "map")
            {
                writer.WriteObjectEnd();
            }
            else
            {
                writer.WriteArrayEnd();
            }
        }

        return WireReason.None;
    }

    internal override WireReason Read(ref MessagePackReader reader, out object? value)
    {
        value = null;
        var levels = 0;
        int count;
        do
        {
            var reason = reader.ReadArrayHeader(out count);
            if (reason != WireReason.None)
            {
                return reason;
            }

            levels++;
        } while (count == 1);

        for (var i = 0; i < levels; i++)
        {
            reader.EndContainer();
        }

        value = new JsonChain([.. Enumerable.Repeat("list", levels)]);
        return WireReason.None;
    }

    internal override WireReason Read(ref JsonReader reader, out object? value)
    {
        value = null;
        var levels = 0;
        bool hasItems;
        do
        {
            var reason = reader.ReadArrayStart(out hasItems);
            if (reason != WireReason.None)
            {
                return reason;
            }

            levels++;
        } while (hasItems);

        for (var i = 1; i < levels; i++)
        {
            var reason = reader.ReadArrayNext(out _);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        value = new JsonChain([.. Enumerable.Repeat("list", levels)]);
        return WireReason.None;
    }

    internal override bool Same(object left, object right) =>
        ((JsonChain)left).Containers.AsSpan().SequenceEqual(((JsonChain)right).Containers);
}

/// <summary>A kind or slot seen through the vector format at the top of a body: the element, then the end of the body.</summary>
internal sealed class WireKindCodec(ElementCodec element) : KindCodec
{
    internal override object ParseValue(JsonElement value) => element.ParseValue(value);

    internal override WireReason WriteMsgPack(object value, out byte[] bytes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = element.Write(ref writer, value);
        bytes = reason == WireReason.None ? buffer.WrittenSpan.ToArray() : [];
        return reason;
    }

    internal override WireReason WriteJson(object value, out byte[] text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        var reason = element.Write(ref writer, value);
        text = reason == WireReason.None ? buffer.WrittenSpan.ToArray() : [];
        return reason;
    }

    internal override WireReason ReadMsgPack(byte[] bytes, out object? value)
    {
        var reader = new MessagePackReader(bytes);
        var reason = element.Read(ref reader, out value);
        if (reason == WireReason.None)
        {
            reason = reader.Finish();
        }

        if (reason != WireReason.None)
        {
            value = null;
        }

        return reason;
    }

    internal override WireReason ReadJson(byte[] text, out object? value)
    {
        var reader = new JsonReader(text);
        var reason = element.Read(ref reader, out value);
        if (reason == WireReason.None)
        {
            reason = reader.Finish();
        }

        if (reason != WireReason.None)
        {
            value = null;
        }

        return reason;
    }

    internal override bool Same(object left, object right) => element.Same(left, right);

    internal override object RandomValue(Prng prng) => element.RandomValue(prng);
}

/// <summary>The non-numeric kinds of the slot table, and the slot expressions of the vector files, as codecs.</summary>
internal static class WireKindCodecs
{
    private static readonly Lazy<EnumTables> _enums = new(LoadEnums);

    /// <summary>Code points that each have a rule of their own, by number so that no editor can rewrite them.</summary>
    private static readonly int[] RANDOM_CODE_POINTS =
    [
        0x61,
        0x5a,
        0x30,
        0x20,
        0x22,
        0x5c,
        0x2f,
        0x7f,
        0x00,
        0x1f,
        0x08,
        0x09,
        0x0a,
        0x0c,
        0x0d,
        0xe9,
        0x7ff,
        0x800,
        0x2028,
        0xd7ff,
        0xe000,
        0xff21,
        0xfffd,
        0x1f600,
        0x10400,
        0x10ffff,
    ];

    internal static WireKindCodec? Scalar(string kind) =>
        kind == "json" ? new WireKindCodec(new JsonTreeElement())
        : ScalarElement(kind) is { } e ? new WireKindCodec(e)
        : null;

    /// <summary>The codec of a slot expression such as <c>list&lt;int32&gt;</c>, <c>nullable&lt;string&gt;</c> or a fixture enum; null when a part is not implemented.</summary>
    internal static WireKindCodec? Slot(string expression) =>
        Element(expression) is { } e ? new WireKindCodec(e) : null;

    private static ElementCodec? Element(string expression) => Element(TypeExpr.Parse(expression));

    private static ElementCodec? Element(TypeExpr type)
    {
        if (type.Arguments.Count == 0 && type.Name == "json")
        {
            // The depth vectors of wire.json nest chains of containers in list and map slots on both wires.
            return new JsonChainElement();
        }

        if (type is { Name: "map", Arguments: [{ Name: "uuid", Arguments.Count: 0 }, var value] })
        {
            return Element(value) is { } valueCodec ? new UuidMapElement(valueCodec) : null;
        }

        if (type.Arguments.Count == 1 && type.Name is "list" or "map" or "nullable")
        {
            return Element(type.Arguments[0]) is { } inner
                ? type.Name switch
                {
                    "list" => new ListElement(inner),
                    "map" => new MapElement(inner),
                    _ => new NullableElement(inner),
                }
                : null;
        }

        if (FixtureCatalog.Fixture.Find(type.Name) is { Entry: "object" or "union" } named)
        {
            return named.Entry == "object" ? ObjectCodec(type) : UnionCodec(type);
        }

        return ScalarElement(type.Name) ?? _enums.Value.Codecs.GetValueOrDefault(type.Name);
    }

    /// <summary>The interpreter of an object type of the catalog: one element per member of its layout, in position order.</summary>
    private static ObjectElement? ObjectCodec(TypeExpr type)
    {
        var layout = FixtureCatalog.Fixture.Layout(type);
        var members = layout.Select(m => Element(TypeExpr.Parse(m.Type))).ToArray();
        return members.Any(m => m is null)
            ? null
            : new ObjectElement([.. layout.Select(m => m.Name)], members!);
    }

    private static UnionElement? UnionCodec(TypeExpr type)
    {
        var union = FixtureCatalog.Fixture.Find(type.Name)!;
        var ranked = union
            .Cases.OrderBy(c => c.Id, Comparer<string>.Create((a, b) => MapKeyOrder.Compare(a, b)))
            .Select(c => c.Id)
            .ToList();
        foreach (var c in union.Cases)
        {
            if (ranked.IndexOf(c.Id) != c.Tag)
            {
                throw new InvalidOperationException(
                    $"the fixture gives the case {c.Id} of {type.Name} the tag {c.Tag}, its rank by UTF-8 bytes is {ranked.IndexOf(c.Id)} (OT-WIRE-530)"
                );
            }
        }

        var cases = union.Cases.Select(c => ObjectCodec(TypeExpr.Parse(c.Type))).ToArray();
        return cases.Any(c => c is null)
            ? null
            : new UnionElement([.. union.Cases.Select(c => c.Id)], cases!);
    }

    private static ElementCodec? ScalarElement(string kind) =>
        kind switch
        {
            "boolean" => new ScalarElement<bool>(
                v => v.GetProperty("bool").GetBoolean(),
                (ref MessagePackWriter w, bool v) =>
                {
                    w.WriteBoolean(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out bool v) => r.ReadBoolean(out v),
                (ref JsonWriter w, bool v) =>
                {
                    w.WriteBoolean(v);
                    return WireReason.None;
                },
                (ref JsonReader r, out bool v) => r.ReadBoolean(out v),
                (a, b) => a == b,
                p => p.Next(2) == 1
            ),
            "string" => new ScalarElement<string>(
                ParseString,
                (ref MessagePackWriter w, string v) => w.WriteString(v),
                (ref MessagePackReader r, out string v) =>
                {
                    var reason = r.ReadString(out var s);
                    v = reason == WireReason.None ? s.ToString() : string.Empty;
                    return reason;
                },
                (ref JsonWriter w, string v) => w.WriteString(v),
                (ref JsonReader r, out string v) =>
                {
                    var reason = r.ReadString(out var s);
                    v = reason == WireReason.None ? s.ToString() : string.Empty;
                    return reason;
                },
                string.Equals,
                RandomString
            ),
            "bytes" => new ScalarElement<byte[]>(
                v => Convert.FromHexString(v.GetProperty("bytes").GetString()!),
                (ref MessagePackWriter w, byte[] v) =>
                {
                    w.WriteBytes(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out byte[] v) =>
                {
                    var reason = r.ReadBytes(out var b);
                    v = reason == WireReason.None ? b.ToArray() : [];
                    return reason;
                },
                (ref JsonWriter w, byte[] v) =>
                {
                    w.WriteBytes(v);
                    return WireReason.None;
                },
                (ref JsonReader r, out byte[] v) =>
                {
                    var reason = r.ReadBytes(out var b);
                    v = b ?? [];
                    return reason;
                },
                (a, b) => a.AsSpan().SequenceEqual(b),
                p =>
                {
                    var bytes = new byte[p.Next(70)];
                    for (var i = 0; i < bytes.Length; i++)
                    {
                        bytes[i] = (byte)p.NextUInt64();
                    }

                    return bytes;
                }
            ),
            "uuid" => new ScalarElement<Guid>(
                v => Guid.ParseExact(v.GetProperty("text").GetString()!, "D"),
                (ref MessagePackWriter w, Guid v) =>
                {
                    w.WriteUuid(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out Guid v) => r.ReadUuid(out v),
                (ref JsonWriter w, Guid v) =>
                {
                    w.WriteUuid(v);
                    return WireReason.None;
                },
                (ref JsonReader r, out Guid v) => r.ReadUuid(out v),
                (a, b) => a == b,
                p =>
                {
                    Span<byte> bytes = stackalloc byte[16];
                    for (var i = 0; i < 16; i++)
                    {
                        bytes[i] = (byte)p.NextUInt64();
                    }

                    return new Guid(bytes, bigEndian: true);
                }
            ),
            "uri" => new ScalarElement<Uri>(
                v => new Uri(ParseString(v), UriKind.RelativeOrAbsolute),
                (ref MessagePackWriter w, Uri v) => w.WriteUri(v),
                (ref MessagePackReader r, out Uri v) =>
                {
                    var reason = r.ReadUri(out var read);
                    v = read!;
                    return reason;
                },
                (ref JsonWriter w, Uri v) => w.WriteUri(v),
                (ref JsonReader r, out Uri v) =>
                {
                    var reason = r.ReadUri(out var read);
                    v = read!;
                    return reason;
                },
                // The platform equality of Uri is not the equality of the value (OT-WIRE-420): the text is.
                (a, b) =>
                    string.Equals(a.OriginalString, b.OriginalString, StringComparison.Ordinal),
                RandomUri
            ),
            "date" => new ScalarElement<DateOnly>(
                v =>
                    DateOnly.ParseExact(
                        v.GetProperty("text").GetString()!,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture
                    ),
                (ref MessagePackWriter w, DateOnly v) =>
                {
                    w.WriteDate(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out DateOnly v) => r.ReadDate(out v),
                (ref JsonWriter w, DateOnly v) =>
                {
                    w.WriteDate(v);
                    return WireReason.None;
                },
                (ref JsonReader r, out DateOnly v) => r.ReadDate(out v),
                (a, b) => a == b,
                p => DateOnly.FromDayNumber(p.Next(DateOnly.MaxValue.DayNumber + 1))
            ),
            "time" => new ScalarElement<TimeOnly>(
                v =>
                    TimeOnly.Parse(
                        v.GetProperty("text").GetString()!,
                        CultureInfo.InvariantCulture
                    ),
                (ref MessagePackWriter w, TimeOnly v) => w.WriteTime(v),
                (ref MessagePackReader r, out TimeOnly v) => r.ReadTime(out v),
                (ref JsonWriter w, TimeOnly v) => w.WriteTime(v),
                (ref JsonReader r, out TimeOnly v) => r.ReadTime(out v),
                (a, b) => a == b,
                p => new TimeOnly(p.Next(86_400_000) * 10_000L + (p.Next(1000) * 10L))
            ),
            "datetime" => new ScalarElement<DateTimeOffset>(
                v =>
                    DateTimeOffset.Parse(
                        v.GetProperty("text").GetString()!,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None
                    ),
                (ref MessagePackWriter w, DateTimeOffset v) => w.WriteDateTime(v),
                (ref MessagePackReader r, out DateTimeOffset v) => r.ReadDateTime(out v),
                (ref JsonWriter w, DateTimeOffset v) => w.WriteDateTime(v),
                (ref JsonReader r, out DateTimeOffset v) => r.ReadDateTime(out v),
                (a, b) => a.EqualsExact(b),
                RandomDateTime
            ),
            "binary16" => new ScalarElement<Half>(
                v =>
                    BitConverter.UInt16BitsToHalf(
                        ushort.Parse(
                            v.GetProperty("bits").GetString()!,
                            NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture
                        )
                    ),
                (ref MessagePackWriter w, Half v) => w.WriteBinary16(v),
                (ref MessagePackReader r, out Half v) => r.ReadBinary16(out v),
                (ref JsonWriter w, Half v) =>
                {
                    Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
                    var reason = JsonNumbers.FormatBinary16(v, text, out var written);
                    return reason == WireReason.None ? w.WriteNumber(text[..written]) : reason;
                },
                (ref JsonReader r, out Half v) =>
                {
                    v = default;
                    var reason = r.ReadNumber(out var token);
                    return reason == WireReason.None
                        ? JsonNumbers.ParseBinary16(token, out v)
                        : reason;
                },
                (a, b) => BitConverter.HalfToUInt16Bits(a) == BitConverter.HalfToUInt16Bits(b),
                p =>
                {
                    while (true)
                    {
                        var half = BitConverter.UInt16BitsToHalf((ushort)p.NextUInt64());
                        if (Half.IsFinite(half))
                        {
                            return half;
                        }
                    }
                }
            ),
            "int8" => new ScalarElement<sbyte>(
                v => (sbyte)KindCodec.ParseInt(v),
                (ref MessagePackWriter w, sbyte v) =>
                {
                    w.WriteInt8(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out sbyte v) => r.ReadInt8(out v),
                (ref JsonWriter w, sbyte v) =>
                {
                    Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
                    return w.WriteNumber(text[..JsonNumbers.FormatInt8(v, text)]);
                },
                (ref JsonReader r, out sbyte v) =>
                {
                    v = 0;
                    var reason = r.ReadNumber(out var token);
                    return reason == WireReason.None ? JsonNumbers.ParseInt8(token, out v) : reason;
                },
                (a, b) => a == b,
                p => (sbyte)p.NextUInt64()
            ),
            "int32" => new ScalarElement<int>(
                v => (int)KindCodec.ParseInt(v),
                (ref MessagePackWriter w, int v) =>
                {
                    w.WriteInt32(v);
                    return WireReason.None;
                },
                (ref MessagePackReader r, out int v) => r.ReadInt32(out v),
                (ref JsonWriter w, int v) =>
                {
                    Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
                    return w.WriteNumber(text[..JsonNumbers.FormatInt32(v, text)]);
                },
                (ref JsonReader r, out int v) =>
                {
                    v = 0;
                    var reason = r.ReadNumber(out var token);
                    return reason == WireReason.None
                        ? JsonNumbers.ParseInt32(token, out v)
                        : reason;
                },
                (a, b) => a == b,
                p => (int)p.NextUInt64()
            ),
            _ => null,
        };

    private static readonly string[] URI_SCHEMES =
    [
        "http",
        "https",
        "ws",
        "wss",
        "ssh",
        "ab",
        "HTTP",
        "x-y.z+1",
        "ftp",
        "net.tcp",
    ];

    private static readonly string[] URI_HOSTS =
    [
        "example.com",
        "EXAMPLE.com",
        "a",
        "127.1",
        "0x7f.1",
        "a-b.c-d.example",
        "xn--bcher-kva.example",
        "[::1]",
        "[2001:db8::1]",
        "[1:2:3:4:5:6:7:8]",
        "[::ffff:127.0.0.1]",
        "[1::]",
    ];

    private static readonly string[] URI_PORTS = ["", ":80", ":0", ":65535", ":0080", ":00000"];

    private static readonly string[] URI_PIECES =
    [
        "a",
        "B",
        "0",
        "-._~",
        "!$&'()*+,;=:@",
        "%7e",
        "%7E",
        "%C3%A9",
        "%00",
        "/",
        "//",
        "..",
        ".",
        "?",
    ];

    /// <summary>An absolute URI with an authority that the grammar accepts, of every part the grammar has, spread over the shapes it keeps as written.</summary>
    internal static Uri RandomUri(Prng p)
    {
        var text = new StringBuilder();
        text.Append(URI_SCHEMES[p.Next(URI_SCHEMES.Length)]).Append("://");
        text.Append(URI_HOSTS[p.Next(URI_HOSTS.Length)])
            .Append(URI_PORTS[p.Next(URI_PORTS.Length)]);
        for (var part = 0; part < 3; part++)
        {
            if (p.Next(3) == 0)
            {
                continue;
            }

            text.Append(
                part == 0 ? "/"
                : part == 1 ? "?"
                : "#"
            );
            for (var i = p.Next(4); i > 0; i--)
            {
                var piece = URI_PIECES[p.Next(URI_PIECES.Length)];
                text.Append(part == 0 && piece == "?" ? "%3F" : piece);
            }
        }

        return new Uri(text.ToString(), UriKind.Absolute);
    }

    internal static string ParseString(JsonElement value)
    {
        if (value.TryGetProperty("utf16", out var units))
        {
            var hex = units.GetString()!;
            var chars = new char[hex.Length / 4];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)
                    ushort.Parse(
                        hex.AsSpan(i * 4, 4),
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture
                    );
            }

            return new string(chars);
        }

        return value.GetProperty("text").GetString()!;
    }

    /// <summary>A well-formed string that leans on the characters with a rule of their own: controls, quote, backslash, solidus, DEL, line separators, every UTF-8 length and surrogate pairs.</summary>
    private static string RandomString(Prng prng)
    {
        var length = prng.Between(0, 40);
        var text = new StringBuilder();
        for (var i = 0; i < length; i++)
        {
            text.Append(
                char.ConvertFromUtf32(RANDOM_CODE_POINTS[prng.Next(RANDOM_CODE_POINTS.Length)])
            );
        }

        return text.ToString();
    }

    private static DateTimeOffset RandomDateTime(Prng prng)
    {
        var offsetMinutes = prng.Next(4) == 0 ? 0 : prng.Between(-14 * 60, 14 * 60);
        var offset = TimeSpan.FromMinutes(offsetMinutes);
        // Local ticks that keep the UTC instant inside years 1 to 9999, in whole microseconds.
        var low = offset.Ticks > 0 ? offset.Ticks : 0;
        var high = DateTime.MaxValue.Ticks - (offset.Ticks < 0 ? -offset.Ticks : 0);
        var span = (high - low) / 10;
        var ticks = low + (long)(prng.NextUInt64() % (ulong)span) * 10;
        return new DateTimeOffset(ticks, offset);
    }

    /// <summary>The kind range and the declared values of a flags type: what a writer judges a value wider than the kind against.</summary>
    private sealed record FlagsKind(BigInteger Min, BigInteger Max, BigInteger[] Declared);

    private sealed record EnumTables(
        Dictionary<string, ElementCodec> Codecs,
        Dictionary<string, FlagsKind> Flags
    );

    /// <summary>
    /// The writer's judgement of an integer that its flags slot cannot hold (<c>flags.write-refuse.above-range-256</c>:
    /// 256 into a <c>uint8</c> slot): a typed value cannot carry it, so the writer sees it as an integer of a wider
    /// type, and every bit outside the mask is <c>flags-mask</c> (OT-WIRE-501, point P53). <see langword="null"/> when
    /// the slot is not a flags type or the integer is inside its kind.
    /// </summary>
    internal static WireReason? WriteOutsideKind(string? slot, JsonElement value)
    {
        if (slot is null || !_enums.Value.Flags.TryGetValue(slot, out var kind))
        {
            return null;
        }

        var integer = KindCodec.ParseInt(value);
        return integer >= kind.Min && integer <= kind.Max
            ? null
            : WireEnums.CheckFlags<BigInteger>(integer, kind.Declared);
    }

    private static EnumTables LoadEnums()
    {
        var path = Path.Combine(SpecLocator.Find(), "vectors", "fixture.opentransport.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var codecs = new Dictionary<string, ElementCodec>();
        var flagsKinds = new Dictionary<string, FlagsKind>();
        foreach (var type in document.RootElement.GetProperty("types").EnumerateArray())
        {
            if (type.GetProperty("entry").GetString() != "enum")
            {
                continue;
            }

            var flags = type.TryGetProperty("flags", out var f) && f.GetBoolean();
            var values = type.GetProperty("members")
                .EnumerateArray()
                .Select(m =>
                    BigInteger.Parse(
                        m.GetProperty("value").GetString()!,
                        CultureInfo.InvariantCulture
                    )
                )
                .ToArray();
            var underlying = type.GetProperty("underlying").GetString();
            ElementCodec? codec = underlying switch
            {
                "int32" => Enumeration<int>(
                    flags,
                    values.Select(v => (int)v).ToArray(),
                    (ref MessagePackWriter w, int v) => w.WriteInt32(v),
                    (ref MessagePackReader r, out int v) => r.ReadInt32(out v),
                    JsonNumbers.FormatInt32,
                    JsonNumbers.ParseInt32
                ),
                "int8" => Enumeration<sbyte>(
                    flags,
                    values.Select(v => (sbyte)v).ToArray(),
                    (ref MessagePackWriter w, sbyte v) => w.WriteInt8(v),
                    (ref MessagePackReader r, out sbyte v) => r.ReadInt8(out v),
                    JsonNumbers.FormatInt8,
                    JsonNumbers.ParseInt8
                ),
                "uint8" => Enumeration<byte>(
                    flags,
                    values.Select(v => (byte)v).ToArray(),
                    (ref MessagePackWriter w, byte v) => w.WriteUInt8(v),
                    (ref MessagePackReader r, out byte v) => r.ReadUInt8(out v),
                    JsonNumbers.FormatUInt8,
                    JsonNumbers.ParseUInt8
                ),
                "uint64" => Enumeration<ulong>(
                    flags,
                    values.Select(v => (ulong)v).ToArray(),
                    (ref MessagePackWriter w, ulong v) => w.WriteUInt64(v),
                    (ref MessagePackReader r, out ulong v) => r.ReadUInt64(out v),
                    JsonNumbers.FormatUInt64,
                    JsonNumbers.ParseUInt64
                ),
                _ => null,
            };
            if (codec is not null)
            {
                var name = type.GetProperty("name").GetString()!;
                codecs[name] = codec;
                if (flags)
                {
                    var (min, max) = underlying switch
                    {
                        "int8" => (new BigInteger(sbyte.MinValue), new BigInteger(sbyte.MaxValue)),
                        "int32" => (new BigInteger(int.MinValue), new BigInteger(int.MaxValue)),
                        "uint8" => (BigInteger.Zero, new BigInteger(byte.MaxValue)),
                        _ => (BigInteger.Zero, new BigInteger(ulong.MaxValue)),
                    };
                    flagsKinds[name] = new FlagsKind(min, max, values);
                }
            }
        }

        return new EnumTables(codecs, flagsKinds);
    }

    private delegate void MsgPackWriteValue<T>(ref MessagePackWriter writer, T value);

    private delegate int JsonFormatValue<T>(T value, Span<byte> destination);

    private static ScalarElement<T> Enumeration<T>(
        bool flags,
        T[] declared,
        MsgPackWriteValue<T> write,
        MsgPackReadElement<T> read,
        JsonFormatValue<T> format,
        JsonRead<T> parse
    )
        where T : struct, System.Numerics.IBinaryInteger<T>
    {
        WireReason Check(T value) =>
            flags
                ? WireEnums.CheckFlags<T>(value, declared)
                : WireEnums.CheckEnum<T>(value, declared);

        return new ScalarElement<T>(
            v => T.CreateChecked(KindCodec.ParseInt(v)),
            (ref MessagePackWriter w, T v) =>
            {
                var reason = Check(v);
                if (reason == WireReason.None)
                {
                    write(ref w, v);
                }

                return reason;
            },
            (ref MessagePackReader r, out T v) =>
            {
                var reason = read(ref r, out v);
                return reason == WireReason.None ? Check(v) : reason;
            },
            (ref JsonWriter w, T v) =>
            {
                var reason = Check(v);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
                return w.WriteNumber(text[..format(v, text)]);
            },
            (ref JsonReader r, out T v) =>
            {
                v = default;
                var reason = r.ReadNumber(out var token);
                if (reason == WireReason.None)
                {
                    reason = parse(token, out v);
                }

                return reason == WireReason.None ? Check(v) : reason;
            },
            (a, b) => a == b
        );
    }
}
