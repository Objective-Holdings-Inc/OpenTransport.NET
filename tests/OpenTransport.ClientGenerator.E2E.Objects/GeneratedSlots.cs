// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;

namespace OpenTransport.Serialization.Tests;

internal delegate WireReason GeneratedRead<T>(ReadOnlySpan<byte> input, out T value);

internal delegate WireReason GeneratedWrite<T>(T value, IBufferWriter<byte> output);

/// <summary>One slot of the vector file seen through the generated codec of its type: the four entry points, on typed values.</summary>
internal abstract class GeneratedSlot
{
    internal abstract WireReason ReadMessagePack(byte[] bytes, out object? value);

    internal abstract WireReason ReadJson(byte[] text, out object? value);

    internal abstract WireReason WriteMessagePack(object? value, out byte[] bytes);

    internal abstract WireReason WriteJson(object? value, out byte[] text);
}

/// <summary>A generated slot: <typeparamref name="TWrite"/> is the type the write takes, <typeparamref name="TRead"/> the type the read gives.</summary>
internal sealed class GeneratedSlot<TWrite, TRead>(
    GeneratedRead<TRead> readMessagePack,
    GeneratedWrite<TWrite> writeMessagePack,
    GeneratedRead<TRead> readJson,
    GeneratedWrite<TWrite> writeJson
) : GeneratedSlot
{
    internal override WireReason ReadMessagePack(byte[] bytes, out object? value)
    {
        var reason = readMessagePack(bytes, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override WireReason ReadJson(byte[] text, out object? value)
    {
        var reason = readJson(text, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override WireReason WriteMessagePack(object? value, out byte[] bytes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = writeMessagePack((TWrite)value!, buffer);
        bytes = reason == WireReason.None ? buffer.WrittenSpan.ToArray() : [];
        return reason;
    }

    internal override WireReason WriteJson(object? value, out byte[] text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = writeJson((TWrite)value!, buffer);
        text = reason == WireReason.None ? buffer.WrittenSpan.ToArray() : [];
        return reason;
    }
}

/// <summary>
/// The slots of <c>objects.json</c> by the expression the file gives them, each bound to the codec the generator wrote
/// for the contract type that mirrors it (<c>Contracts/FixtureContracts.cs</c>), and the typed values that the
/// write-refusal vectors need. Nothing here reads a catalog: the member lists exist only as generated code.
/// </summary>
internal static class GeneratedSlots
{
    private static readonly Dictionary<string, GeneratedSlot> _slots = new()
    {
        ["Flat5"] = Slot<Flat5, Flat5?>(
            Flat5Codec.MessagePack.Read,
            Flat5Codec.MessagePack.Write,
            Flat5Codec.Json.Read,
            Flat5Codec.Json.Write
        ),
        ["Ordered"] = Slot<Ordered, Ordered?>(
            OrderedCodec.MessagePack.Read,
            OrderedCodec.MessagePack.Write,
            OrderedCodec.Json.Read,
            OrderedCodec.Json.Write
        ),
        ["Leaf"] = Slot<Leaf, Leaf?>(
            LeafCodec.MessagePack.Read,
            LeafCodec.MessagePack.Write,
            LeafCodec.Json.Read,
            LeafCodec.Json.Write
        ),
        ["Holder"] = Slot<Holder, Holder?>(
            HolderCodec.MessagePack.Read,
            HolderCodec.MessagePack.Write,
            HolderCodec.Json.Read,
            HolderCodec.Json.Write
        ),
        ["Registry"] = Slot<Registry, Registry?>(
            RegistryCodec.MessagePack.Read,
            RegistryCodec.MessagePack.Write,
            RegistryCodec.Json.Read,
            RegistryCodec.Json.Write
        ),
        ["Pair2"] = Slot<Pair2, Pair2?>(
            Pair2Codec.MessagePack.Read,
            Pair2Codec.MessagePack.Write,
            Pair2Codec.Json.Read,
            Pair2Codec.Json.Write
        ),
        ["Wide15"] = Slot<Wide15, Wide15?>(
            Wide15Codec.MessagePack.Read,
            Wide15Codec.MessagePack.Write,
            Wide15Codec.Json.Read,
            Wide15Codec.Json.Write
        ),
        ["Wide16"] = Slot<Wide16, Wide16?>(
            Wide16Codec.MessagePack.Read,
            Wide16Codec.MessagePack.Write,
            Wide16Codec.Json.Read,
            Wide16Codec.Json.Write
        ),
        ["Empty"] = Slot<Empty, Empty?>(
            EmptyCodec.MessagePack.Read,
            EmptyCodec.MessagePack.Write,
            EmptyCodec.Json.Read,
            EmptyCodec.Json.Write
        ),
        ["Shape"] = Slot<Shape, Shape?>(
            ShapeCodec.MessagePack.Read,
            ShapeCodec.MessagePack.Write,
            ShapeCodec.Json.Read,
            ShapeCodec.Json.Write
        ),
        ["Color"] = Slot<Color, Color>(
            ColorCodec.MessagePack.Read,
            ColorCodec.MessagePack.Write,
            ColorCodec.Json.Read,
            ColorCodec.Json.Write
        ),
        ["Level"] = Slot<Level, Level>(
            LevelCodec.MessagePack.Read,
            LevelCodec.MessagePack.Write,
            LevelCodec.Json.Read,
            LevelCodec.Json.Write
        ),
        ["Permission"] = Slot<Permission, Permission>(
            PermissionCodec.MessagePack.Read,
            PermissionCodec.MessagePack.Write,
            PermissionCodec.Json.Read,
            PermissionCodec.Json.Write
        ),
        ["Access"] = Slot<Access, Access>(
            AccessCodec.MessagePack.Read,
            AccessCodec.MessagePack.Write,
            AccessCodec.Json.Read,
            AccessCodec.Json.Write
        ),
        ["Mask8"] = Slot<Mask8, Mask8>(
            Mask8Codec.MessagePack.Read,
            Mask8Codec.MessagePack.Write,
            Mask8Codec.Json.Read,
            Mask8Codec.Json.Write
        ),
        ["Mask64"] = Slot<Mask64, Mask64>(
            Mask64Codec.MessagePack.Read,
            Mask64Codec.MessagePack.Write,
            Mask64Codec.Json.Read,
            Mask64Codec.Json.Write
        ),
        ["list<Permission>"] = Slot<IReadOnlyList<Permission>, IReadOnlyList<Permission>?>(
            ListOfPermissionCodec.MessagePack.Read,
            ListOfPermissionCodec.MessagePack.Write,
            ListOfPermissionCodec.Json.Read,
            ListOfPermissionCodec.Json.Write
        ),
        ["nullable<Permission>"] = Slot<Permission?, Permission?>(
            NullableOfPermissionCodec.MessagePack.Read,
            NullableOfPermissionCodec.MessagePack.Write,
            NullableOfPermissionCodec.Json.Read,
            NullableOfPermissionCodec.Json.Write
        ),
        ["Page<int32>"] = Slot<Page<int>, Page<int>?>(
            PageOfInt32Codec.MessagePack.Read,
            PageOfInt32Codec.MessagePack.Write,
            PageOfInt32Codec.Json.Read,
            PageOfInt32Codec.Json.Write
        ),
        ["Page<string>"] = Slot<Page<string>, Page<string>?>(
            PageOfStringCodec.MessagePack.Read,
            PageOfStringCodec.MessagePack.Write,
            PageOfStringCodec.Json.Read,
            PageOfStringCodec.Json.Write
        ),
        ["Page<Flat5>"] = Slot<Page<Flat5>, Page<Flat5>?>(
            PageOfFlat5Codec.MessagePack.Read,
            PageOfFlat5Codec.MessagePack.Write,
            PageOfFlat5Codec.Json.Read,
            PageOfFlat5Codec.Json.Write
        ),
        ["json"] = Slot<JsonNode, JsonNode?>(
            JsonCodec.MessagePack.Read,
            JsonCodec.MessagePack.Write,
            JsonCodec.Json.Read,
            JsonCodec.Json.Write
        ),
        ["nullable<int32>"] = Slot<int?, int?>(
            NullableOfInt32Codec.MessagePack.Read,
            NullableOfInt32Codec.MessagePack.Write,
            NullableOfInt32Codec.Json.Read,
            NullableOfInt32Codec.Json.Write
        ),
        ["nullable<list<int32>>"] = Slot<IReadOnlyList<int>?, IReadOnlyList<int>?>(
            NullableOfListOfInt32Codec.MessagePack.Read,
            NullableOfListOfInt32Codec.MessagePack.Write,
            NullableOfListOfInt32Codec.Json.Read,
            NullableOfListOfInt32Codec.Json.Write
        ),
        ["nullable<Level>"] = Slot<Level?, Level?>(
            NullableOfLevelCodec.MessagePack.Read,
            NullableOfLevelCodec.MessagePack.Write,
            NullableOfLevelCodec.Json.Read,
            NullableOfLevelCodec.Json.Write
        ),
        ["nullable<Shape>"] = Slot<Shape?, Shape?>(
            NullableOfShapeCodec.MessagePack.Read,
            NullableOfShapeCodec.MessagePack.Write,
            NullableOfShapeCodec.Json.Read,
            NullableOfShapeCodec.Json.Write
        ),
        ["list<Shape>"] = Slot<IReadOnlyList<Shape>, IReadOnlyList<Shape>?>(
            ListOfShapeCodec.MessagePack.Read,
            ListOfShapeCodec.MessagePack.Write,
            ListOfShapeCodec.Json.Read,
            ListOfShapeCodec.Json.Write
        ),
        ["map<Shape>"] = Slot<
            IReadOnlyDictionary<string, Shape>,
            IReadOnlyDictionary<string, Shape>?
        >(
            MapOfShapeCodec.MessagePack.Read,
            MapOfShapeCodec.MessagePack.Write,
            MapOfShapeCodec.Json.Read,
            MapOfShapeCodec.Json.Write
        ),
    };

    private static readonly GeneratedSlot _deep63Flat5 = Slot<L63Flat5, L63Flat5?>(
        List63OfFlat5Codec.MessagePack.Read,
        List63OfFlat5Codec.MessagePack.Write,
        List63OfFlat5Codec.Json.Read,
        List63OfFlat5Codec.Json.Write
    );

    private static readonly GeneratedSlot _deep64Flat5 = Slot<L64Flat5, L64Flat5?>(
        List64OfFlat5Codec.MessagePack.Read,
        List64OfFlat5Codec.MessagePack.Write,
        List64OfFlat5Codec.Json.Read,
        List64OfFlat5Codec.Json.Write
    );

    private static readonly GeneratedSlot _deep64Shape = Slot<L64Shape, L64Shape?>(
        List64OfShapeCodec.MessagePack.Read,
        List64OfShapeCodec.MessagePack.Write,
        List64OfShapeCodec.Json.Read,
        List64OfShapeCodec.Json.Write
    );

    /// <summary>The generated slot of a vector, by its kind and slot expression; <see langword="null"/> when there is none.</summary>
    internal static GeneratedSlot? For(string kind, string? slot)
    {
        if (kind == "json" && slot is null)
        {
            return _slots["json"];
        }

        if (slot is null)
        {
            return null;
        }

        if (slot.StartsWith("list<list<", StringComparison.Ordinal))
        {
            var parts = slot.Split('<');
            var depth = parts.Length - 1;
            var leaf = parts[^1].TrimEnd('>');
            return (depth, leaf) switch
            {
                (63, "Flat5") => _deep63Flat5,
                (64, "Flat5") => _deep64Flat5,
                (64, "Shape") => _deep64Shape,
                _ => null,
            };
        }

        return _slots.GetValueOrDefault(slot);
    }

    /// <summary>
    /// The typed value of a vector for a write refusal, for the values the generated code can hold. A C# value-typed
    /// member cannot be null, so the vector's null in the <c>int32</c> slot of <c>Flat5</c> becomes the null that C#
    /// can hold in a non-nullable slot: a null <c>string</c> in a member that is not nullable.
    /// </summary>
    internal static object? TypedValue(VectorCase vector)
    {
        var value = vector.Value!.Value;
        switch (vector.Slot)
        {
            case "Color":
                return (Color)(int)KindCodec.ParseInt(value);
            case "Permission":
                return (Permission)(byte)KindCodec.ParseInt(value);
            case "Access":
                return (Access)(byte)KindCodec.ParseInt(value);
            case "Mask8":
                return (Mask8)(sbyte)KindCodec.ParseInt(value);
            case "Mask64":
                return (Mask64)(ulong)KindCodec.ParseInt(value);
            case "Flat5":
                return new Flat5
                {
                    Alpha = 0,
                    Beta = null,
                    Delta = default,
                    Epsilon = null,
                    Gamma = null!,
                };
            default:
                break;
        }

        if (vector.Kind == "json")
        {
            return new JsonTreeElement().ParseValue(value);
        }

        var nested = value.GetProperty("nested").GetInt32();
        var leafValue = value.GetProperty("leaf");
        if (vector.Slot!.EndsWith("Flat5" + new string('>', nested), StringComparison.Ordinal))
        {
            return nested == 64
                ? DeepSlots.Nest64OfFlat5(ParseFlat5(leafValue))
                : DeepSlots.Nest63OfFlat5(ParseFlat5(leafValue));
        }

        return DeepSlots.Nest64OfShape(ParseCircle(leafValue));
    }

    private static Flat5 ParseFlat5(JsonElement leaf)
    {
        var members = Members(leaf);
        return new Flat5
        {
            Alpha = (int)KindCodec.ParseInt(members["alpha"]),
            Beta = Text(members["beta"]),
            Delta = BitConverter.UInt16BitsToHalf(
                ushort.Parse(
                    members["delta"].GetProperty("bits").GetString()!,
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture
                )
            ),
            Epsilon = members["epsilon"].TryGetProperty("null", out _)
                ? null
                : (int)KindCodec.ParseInt(members["epsilon"]),
            Gamma = Text(members["gamma"])!,
        };
    }

    private static Circle ParseCircle(JsonElement leaf)
    {
        var members = Members(leaf);
        return new Circle
        {
            Label = Text(members["label"]),
            Radius = (int)KindCodec.ParseInt(members["radius"]),
        };
    }

    private static string? Text(JsonElement value) =>
        value.TryGetProperty("null", out _) ? null : value.GetProperty("text").GetString();

    private static Dictionary<string, JsonElement> Members(JsonElement value)
    {
        var members = new Dictionary<string, JsonElement>();
        foreach (var member in value.GetProperty("members").EnumerateArray())
        {
            members[member.GetProperty("name").GetString()!] = member.GetProperty("value");
        }

        return members;
    }

    private static GeneratedSlot<TWrite, TRead> Slot<TWrite, TRead>(
        GeneratedRead<TRead> readMessagePack,
        GeneratedWrite<TWrite> writeMessagePack,
        GeneratedRead<TRead> readJson,
        GeneratedWrite<TWrite> writeJson
    ) => new GeneratedSlot<TWrite, TRead>(readMessagePack, writeMessagePack, readJson, writeJson);
}
