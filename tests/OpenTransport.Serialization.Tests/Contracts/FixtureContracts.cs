// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace OpenTransport.Serialization.Tests.Contracts;

// The C# contract types that mirror vectors/fixture.opentransport.json. The generator writes their codecs at build
// time; GeneratedVectorTests runs every case of objects.json against them.

/// <summary>Five members, two of them nullable (the fixture's <c>Flat5</c>).</summary>
[DataContract]
internal sealed record Flat5
{
    [DataMember]
    public required string Gamma { get; init; }

    [DataMember]
    public int? Epsilon { get; init; }

    [DataMember]
    public required Half Delta { get; init; }

    [DataMember]
    public string? Beta { get; init; }

    [DataMember]
    public required int Alpha { get; init; }
}

/// <summary>Orders and names in one level: <c>beta</c>, <c>zeta</c>, then <c>aB</c>, <c>alpha</c>, <c>mid</c>.</summary>
[DataContract]
internal sealed record Ordered
{
    [DataMember(Order = 2)]
    public required int Zeta { get; init; }

    [DataMember(Order = 0)]
    public required string Beta { get; init; }

    [DataMember]
    public required int Alpha { get; init; }

    [DataMember]
    public string? Mid { get; init; }

    [DataMember]
    public required bool AB { get; init; }
}

/// <summary>Level 0 of the hierarchy of the fixture.</summary>
[DataContract]
internal abstract record Root
{
    [DataMember]
    public required string Kind { get; init; }

    [DataMember(Order = 1)]
    public required Guid Id { get; init; }
}

/// <summary>Level 1.</summary>
[DataContract]
internal abstract record Mid : Root
{
    [DataMember]
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Level 2: <c>id</c>, <c>kind</c>, <c>createdAt</c>, <c>zoom</c>, <c>note</c>, <c>title</c>.</summary>
[DataContract]
internal sealed record Leaf : Mid
{
    [DataMember]
    public required string Title { get; init; }

    [DataMember(Order = 1)]
    public int? Zoom { get; init; }

    [DataMember]
    public string? Note { get; init; }
}

/// <summary>An object, a nullable object and a list of objects.</summary>
[DataContract]
internal sealed record Holder
{
    [DataMember]
    public required IReadOnlyList<Flat5> Rows { get; init; }

    [DataMember]
    public Leaf? Leaf { get; init; }

    [DataMember]
    public required Flat5 Flat { get; init; }
}

/// <summary>A generic object; <c>Page&lt;int&gt;</c>, <c>Page&lt;string&gt;</c> and <c>Page&lt;Flat5&gt;</c> are the closed uses.</summary>
[DataContract]
internal sealed record Page<T>
{
    [DataMember]
    public required int Total { get; init; }

    [DataMember]
    public string? Next { get; init; }

    [DataMember]
    public required IReadOnlyList<T> Items { get; init; }
}

/// <summary>A map keyed by uuid (OT-WIRE-513): the keys are ext 0x11 on MessagePack, the canonical text on JSON, ascending by the 16 bytes.</summary>
[DataContract]
internal sealed record Registry
{
    [DataMember]
    public required int Size { get; init; }

    [DataMember]
    public required IReadOnlyDictionary<Guid, string> ById { get; init; }
}

/// <summary>Two members of one kind, in the order of their names: swapped on the wire they cannot be told apart.</summary>
[DataContract]
internal sealed record Pair2
{
    [DataMember]
    public required string Second { get; init; }

    [DataMember]
    public required string First { get; init; }
}

/// <summary>Sixteen members, so the MessagePack array header leaves the fixarray form.</summary>
[DataContract]
internal sealed record Wide16
{
    [DataMember]
    public required sbyte M00 { get; init; }

    [DataMember]
    public required sbyte M01 { get; init; }

    [DataMember]
    public required sbyte M02 { get; init; }

    [DataMember]
    public required sbyte M03 { get; init; }

    [DataMember]
    public required sbyte M04 { get; init; }

    [DataMember]
    public required sbyte M05 { get; init; }

    [DataMember]
    public required sbyte M06 { get; init; }

    [DataMember]
    public required sbyte M07 { get; init; }

    [DataMember]
    public required sbyte M08 { get; init; }

    [DataMember]
    public required sbyte M09 { get; init; }

    [DataMember]
    public required sbyte M10 { get; init; }

    [DataMember]
    public required sbyte M11 { get; init; }

    [DataMember]
    public required sbyte M12 { get; init; }

    [DataMember]
    public required sbyte M13 { get; init; }

    [DataMember]
    public required sbyte M14 { get; init; }

    [DataMember]
    public required sbyte M15 { get; init; }
}

/// <summary>Fifteen members, the widest fixarray.</summary>
[DataContract]
internal sealed record Wide15
{
    [DataMember]
    public required sbyte M00 { get; init; }

    [DataMember]
    public required sbyte M01 { get; init; }

    [DataMember]
    public required sbyte M02 { get; init; }

    [DataMember]
    public required sbyte M03 { get; init; }

    [DataMember]
    public required sbyte M04 { get; init; }

    [DataMember]
    public required sbyte M05 { get; init; }

    [DataMember]
    public required sbyte M06 { get; init; }

    [DataMember]
    public required sbyte M07 { get; init; }

    [DataMember]
    public required sbyte M08 { get; init; }

    [DataMember]
    public required sbyte M09 { get; init; }

    [DataMember]
    public required sbyte M10 { get; init; }

    [DataMember]
    public required sbyte M11 { get; init; }

    [DataMember]
    public required sbyte M12 { get; init; }

    [DataMember]
    public required sbyte M13 { get; init; }

    [DataMember]
    public required sbyte M14 { get; init; }
}

/// <summary>An object without members: <c>90</c> on MessagePack, <c>{}</c> on JSON.</summary>
[DataContract]
internal sealed record Empty;

/// <summary>A union of two cases.</summary>
[DataContract]
[KnownType(typeof(Circle))]
[KnownType(typeof(Square))]
internal abstract record Shape;

/// <summary>The case <c>circle</c>: <c>label</c>, <c>radius</c>.</summary>
[DataContract]
internal sealed record Circle : Shape
{
    [DataMember]
    public required int Radius { get; init; }

    [DataMember]
    public string? Label { get; init; }
}

/// <summary>The case <c>square</c>: <c>side</c>.</summary>
[DataContract]
internal sealed record Square : Shape
{
    [DataMember]
    public required int Side { get; init; }
}

/// <summary>An <c>int32</c> enum with a gap in its values.</summary>
[DataContract]
internal enum Color
{
    [EnumMember]
    Red = 1,

    [EnumMember]
    Green = 2,

    [EnumMember]
    Blue = 5,
}

/// <summary>An <c>int8</c> enum with a negative value.</summary>
[DataContract]
internal enum Level : sbyte
{
    [EnumMember]
    Low = -1,

    [EnumMember]
    Normal = 0,

    [EnumMember]
    High = 5,
}

/// <summary>A flags type over <c>uint8</c>.</summary>
[DataContract]
[Flags]
internal enum Permission : byte
{
    [EnumMember]
    Read = 1,

    [EnumMember]
    Write = 2,

    [EnumMember]
    Execute = 4,
}

/// <summary>A flags type over <c>uint8</c> with a declared zero and a two-bit member (<c>manage</c> = 12).</summary>
[DataContract]
[Flags]
internal enum Access : byte
{
    [EnumMember]
    None = 0,

    [EnumMember]
    View = 1,

    [EnumMember]
    Manage = 12,
}

/// <summary>A flags type over <c>int8</c>: the sign bit is never in the mask.</summary>
[DataContract]
[Flags]
internal enum Mask8 : sbyte
{
    [EnumMember]
    Low = 1,

    [EnumMember]
    Mid = 2,

    [EnumMember]
    High = 64,
}

/// <summary>A flags type over <c>uint64</c> that declares the top bit.</summary>
[DataContract]
[Flags]
internal enum Mask64 : ulong
{
    [EnumMember]
    Low = 1,

    [EnumMember]
    High = 9223372036854775808,
}
