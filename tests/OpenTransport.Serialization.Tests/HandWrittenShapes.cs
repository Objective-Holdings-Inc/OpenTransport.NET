// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Serialization.Tests.HandWritten;

/// <summary>
/// The scalar reads and writes that generated code inlines for a member, written out once: a number is formatted
/// into a stack buffer and handed to the writer, or its exact token is handed to the parser of the member's kind.
/// </summary>
internal static class JsonScalars
{
    internal static void WriteInt32(ref JsonWriter writer, int value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        _ = writer.WriteNumber(text[..JsonNumbers.FormatInt32(value, text)]);
    }

    internal static void WriteInt8(ref JsonWriter writer, sbyte value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        _ = writer.WriteNumber(text[..JsonNumbers.FormatInt8(value, text)]);
    }

    internal static WireReason WriteHalf(ref JsonWriter writer, Half value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary16(value, text, out var written);
        return reason == WireReason.None ? writer.WriteNumber(text[..written]) : reason;
    }

    internal static WireReason ReadInt32(ref JsonReader reader, out int value)
    {
        value = 0;
        var reason = reader.ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt32(token, out value) : reason;
    }

    internal static WireReason ReadInt8(ref JsonReader reader, out sbyte value)
    {
        value = 0;
        var reason = reader.ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseInt8(token, out value) : reason;
    }

    internal static WireReason ReadHalf(ref JsonReader reader, out Half value)
    {
        value = default;
        var reason = reader.ReadNumber(out var token);
        return reason == WireReason.None ? JsonNumbers.ParseBinary16(token, out value) : reason;
    }

    internal static WireReason ReadString(ref JsonReader reader, out string value)
    {
        value = string.Empty;
        var reason = reader.ReadString(out var text);
        if (reason == WireReason.None)
        {
            value = text.ToString();
        }

        return reason;
    }

    internal static WireReason ReadNullableString(ref JsonReader reader, out string? value)
    {
        value = null;
        var reason = reader.ReadNullable(out var isNull);
        if (reason != WireReason.None || isNull)
        {
            return reason;
        }

        reason = ReadString(ref reader, out var text);
        value = reason == WireReason.None ? text : null;
        return reason;
    }

    internal static WireReason ReadNullableInt32(ref JsonReader reader, out int? value)
    {
        value = null;
        var reason = reader.ReadNullable(out var isNull);
        if (reason != WireReason.None || isNull)
        {
            return reason;
        }

        reason = ReadInt32(ref reader, out var number);
        value = reason == WireReason.None ? number : null;
        return reason;
    }

    internal static WireReason WriteNullableString(ref JsonWriter writer, string? value)
    {
        if (value is null)
        {
            writer.WriteNull();
            return WireReason.None;
        }

        return writer.WriteString(value);
    }

    internal static void WriteNullableInt32(ref JsonWriter writer, int? value)
    {
        if (value is null)
        {
            writer.WriteNull();
            return;
        }

        WriteInt32(ref writer, value.Value);
    }
}

/// <summary>Five members, three of them nullable or not: what the generated code of a flat object type is (the fixture's <c>Flat5</c> shape).</summary>
internal sealed record Flat5(int Alpha, string? Beta, Half Delta, int? Epsilon, string Gamma);

internal static class Flat5Codec
{
    internal static readonly ObjectShape Shape = new("alpha", "beta", "delta", "epsilon", "gamma");

    internal static WireReason Write(ref MessagePackWriter writer, Flat5 value)
    {
        if (value.Gamma is null)
        {
            return WireReason.NullNotAllowed;
        }

        var reason = writer.WriteObjectBegin(Shape);
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteInt32(value.Alpha);
        if (value.Beta is null)
        {
            writer.WriteNull();
        }
        else
        {
            reason = writer.WriteString(value.Beta);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        reason = writer.WriteBinary16(value.Delta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (value.Epsilon is null)
        {
            writer.WriteNull();
        }
        else
        {
            writer.WriteInt32(value.Epsilon.Value);
        }

        reason = writer.WriteString(value.Gamma);
        if (reason == WireReason.None)
        {
            writer.EndContainer();
        }

        return reason;
    }

    internal static WireReason Read(ref MessagePackReader reader, out Flat5? value)
    {
        value = null;
        var reason = reader.ReadObjectBegin(Shape);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadInt32(out var alpha);
        if (reason != WireReason.None)
        {
            return reason;
        }

        string? beta = null;
        reason = reader.ReadNullable(out var betaIsNull);
        if (reason == WireReason.None && !betaIsNull)
        {
            reason = reader.ReadString(out var betaText);
            beta = reason == WireReason.None ? betaText.ToString() : null;
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadBinary16(out var delta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        int? epsilon = null;
        reason = reader.ReadNullable(out var epsilonIsNull);
        if (reason == WireReason.None && !epsilonIsNull)
        {
            reason = reader.ReadInt32(out var epsilonNumber);
            epsilon = reason == WireReason.None ? epsilonNumber : null;
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadString(out var gamma);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reader.EndContainer();
        value = new Flat5(alpha, beta, delta, epsilon, gamma.ToString());
        return WireReason.None;
    }

    internal static WireReason Write(ref JsonWriter writer, Flat5 value)
    {
        if (value.Gamma is null)
        {
            return WireReason.NullNotAllowed;
        }

        var reason = writer.WriteObjectStart();
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteMemberName(Shape, 0);
        JsonScalars.WriteInt32(ref writer, value.Alpha);
        writer.WriteMemberName(Shape, 1);
        reason = JsonScalars.WriteNullableString(ref writer, value.Beta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteMemberName(Shape, 2);
        reason = JsonScalars.WriteHalf(ref writer, value.Delta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteMemberName(Shape, 3);
        JsonScalars.WriteNullableInt32(ref writer, value.Epsilon);
        writer.WriteMemberName(Shape, 4);
        reason = writer.WriteString(value.Gamma);
        if (reason == WireReason.None)
        {
            writer.WriteObjectEnd();
        }

        return reason;
    }

    internal static WireReason Read(ref JsonReader reader, out Flat5? value)
    {
        value = null;
        var reason = reader.ReadObjectBegin();
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 0);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadInt32(ref reader, out var alpha);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 1);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadNullableString(ref reader, out var beta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 2);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadHalf(ref reader, out var delta);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 3);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadNullableInt32(ref reader, out var epsilon);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 4);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadString(ref reader, out var gamma);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadObjectEnd(Shape);
        if (reason == WireReason.None)
        {
            value = new Flat5(alpha, beta, delta, epsilon, gamma);
        }

        return reason;
    }
}

/// <summary>Fifteen <c>int8</c> members (the fixture's <c>Wide15</c>): the object path with no string, so reading it allocates nothing but the result.</summary>
internal sealed class Wide15
{
    internal sbyte[] Values { get; } = new sbyte[15];
}

internal static class Wide15Codec
{
    internal static readonly ObjectShape Shape = new(
        "m00",
        "m01",
        "m02",
        "m03",
        "m04",
        "m05",
        "m06",
        "m07",
        "m08",
        "m09",
        "m10",
        "m11",
        "m12",
        "m13",
        "m14"
    );

    internal static WireReason Write(ref MessagePackWriter writer, Wide15 value)
    {
        var reason = writer.WriteObjectBegin(Shape);
        if (reason != WireReason.None)
        {
            return reason;
        }

        for (var i = 0; i < 15; i++)
        {
            writer.WriteInt8(value.Values[i]);
        }

        writer.EndContainer();
        return WireReason.None;
    }

    internal static WireReason Read(ref MessagePackReader reader, Wide15 into)
    {
        var reason = reader.ReadObjectBegin(Shape);
        for (var i = 0; i < 15 && reason == WireReason.None; i++)
        {
            reason = reader.ReadInt8(out into.Values[i]);
        }

        if (reason == WireReason.None)
        {
            reader.EndContainer();
        }

        return reason;
    }

    internal static WireReason Write(ref JsonWriter writer, Wide15 value)
    {
        var reason = writer.WriteObjectStart();
        if (reason != WireReason.None)
        {
            return reason;
        }

        for (var i = 0; i < 15; i++)
        {
            writer.WriteMemberName(Shape, i);
            JsonScalars.WriteInt8(ref writer, value.Values[i]);
        }

        writer.WriteObjectEnd();
        return WireReason.None;
    }

    internal static WireReason Read(ref JsonReader reader, Wide15 into)
    {
        var reason = reader.ReadObjectBegin();
        for (var i = 0; i < 15 && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(Shape, i);
            if (reason == WireReason.None)
            {
                reason = JsonScalars.ReadInt8(ref reader, out into.Values[i]);
            }
        }

        return reason == WireReason.None ? reader.ReadObjectEnd(Shape) : reason;
    }
}

/// <summary>An object with a nullable object member and a list of objects (the fixture's <c>Holder</c>).</summary>
internal sealed record Holder(Flat5 Flat, Flat5? Leaf, IReadOnlyList<Flat5> Rows);

internal static class HolderCodec
{
    internal static readonly ObjectShape Shape = new("flat", "leaf", "rows");

    internal static WireReason Write(ref JsonWriter writer, Holder value)
    {
        var reason = writer.WriteObjectStart();
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteMemberName(Shape, 0);
        reason = Flat5Codec.Write(ref writer, value.Flat);
        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteMemberName(Shape, 1);
        if (value.Leaf is null)
        {
            writer.WriteNull();
        }
        else
        {
            reason = Flat5Codec.Write(ref writer, value.Leaf);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        writer.WriteMemberName(Shape, 2);
        reason = writer.WriteArrayStart();
        for (var i = 0; i < value.Rows.Count && reason == WireReason.None; i++)
        {
            reason = Flat5Codec.Write(ref writer, value.Rows[i]);
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        writer.WriteArrayEnd();
        writer.WriteObjectEnd();
        return WireReason.None;
    }

    internal static WireReason Read(ref JsonReader reader, out Holder? value)
    {
        value = null;
        var reason = reader.ReadObjectBegin();
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 0);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = Flat5Codec.Read(ref reader, out var flat);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 1);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadNullable(out var leafIsNull);
        Flat5? leaf = null;
        if (reason == WireReason.None && !leafIsNull)
        {
            reason = Flat5Codec.Read(ref reader, out leaf);
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadMemberName(Shape, 2);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var rows = new List<Flat5>();
        reason = reader.ReadArrayStart(out var hasRows);
        while (reason == WireReason.None && hasRows)
        {
            reason = Flat5Codec.Read(ref reader, out var row);
            if (reason != WireReason.None)
            {
                return reason;
            }

            rows.Add(row!);
            reason = reader.ReadArrayNext(out hasRows);
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadObjectEnd(Shape);
        if (reason == WireReason.None)
        {
            value = new Holder(flat!, leaf, rows);
        }

        return reason;
    }
}

/// <summary>A union of two cases (the fixture's <c>Shape</c>): a circle with a nullable label, a square.</summary>
internal abstract record Figure;

internal sealed record Circle(string? Label, int Radius) : Figure;

internal sealed record Square(int Side) : Figure;

internal static class FigureCodec
{
    internal static readonly UnionShape Cases = new("circle", "square");
    internal static readonly ObjectShape CircleShape = new("label", "radius");
    internal static readonly ObjectShape SquareShape = new("side");

    internal static readonly ObjectShape[] CaseShapes = [CircleShape, SquareShape];

    internal static WireReason Write(ref MessagePackWriter writer, Figure value)
    {
        WireReason reason;
        switch (value)
        {
            case Circle circle:
                reason = writer.WriteUnionBegin(Cases, 0, CircleShape);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                if (circle.Label is null)
                {
                    writer.WriteNull();
                }
                else
                {
                    reason = writer.WriteString(circle.Label);
                    if (reason != WireReason.None)
                    {
                        return reason;
                    }
                }

                writer.WriteInt32(circle.Radius);
                break;
            case Square square:
                reason = writer.WriteUnionBegin(Cases, 1, SquareShape);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                writer.WriteInt32(square.Side);
                break;
            default:
                return WireReason.UnionTag;
        }

        writer.EndContainer();
        return WireReason.None;
    }

    internal static WireReason Read(ref MessagePackReader reader, out Figure? value)
    {
        value = null;
        var reason = reader.ReadUnionBegin(Cases, CaseShapes, out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (index == 0)
        {
            string? label = null;
            reason = reader.ReadNullable(out var labelIsNull);
            if (reason == WireReason.None && !labelIsNull)
            {
                reason = reader.ReadString(out var text);
                label = reason == WireReason.None ? text.ToString() : null;
            }

            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadInt32(out var radius);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reader.EndContainer();
            value = new Circle(label, radius);
            return WireReason.None;
        }

        reason = reader.ReadInt32(out var side);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reader.EndContainer();
        value = new Square(side);
        return WireReason.None;
    }

    internal static WireReason Write(ref JsonWriter writer, Figure value)
    {
        WireReason reason;
        switch (value)
        {
            case Circle circle:
                reason = writer.WriteUnionBegin(Cases, 0);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                writer.WriteMemberName(CircleShape, 0);
                reason = JsonScalars.WriteNullableString(ref writer, circle.Label);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                writer.WriteMemberName(CircleShape, 1);
                JsonScalars.WriteInt32(ref writer, circle.Radius);
                break;
            case Square square:
                reason = writer.WriteUnionBegin(Cases, 1);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                writer.WriteMemberName(SquareShape, 0);
                JsonScalars.WriteInt32(ref writer, square.Side);
                break;
            default:
                return WireReason.UnionTag;
        }

        writer.WriteObjectEnd();
        return WireReason.None;
    }

    internal static WireReason Read(ref JsonReader reader, out Figure? value)
    {
        value = null;
        var reason = reader.ReadUnionBegin(Cases, out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (index == 0)
        {
            reason = reader.ReadMemberName(CircleShape, 0);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = JsonScalars.ReadNullableString(ref reader, out var label);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadMemberName(CircleShape, 1);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = JsonScalars.ReadInt32(ref reader, out var radius);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadObjectEnd(CircleShape);
            if (reason == WireReason.None)
            {
                value = new Circle(label, radius);
            }

            return reason;
        }

        reason = reader.ReadMemberName(SquareShape, 0);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = JsonScalars.ReadInt32(ref reader, out var side);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = reader.ReadObjectEnd(SquareShape);
        if (reason == WireReason.None)
        {
            value = new Square(side);
        }

        return reason;
    }
}
