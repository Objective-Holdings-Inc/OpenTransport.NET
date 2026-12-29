// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.Serialization;

namespace OpenTransport.Serialization.Tests.Contracts;

/// <summary>One member of every kind of the slot table that a member can have, and the containers around them.</summary>
[DataContract]
internal sealed record Kinds
{
    [DataMember]
    public required bool Bool { get; init; }

    [DataMember]
    public required sbyte Int8 { get; init; }

    [DataMember]
    public required short Int16 { get; init; }

    [DataMember]
    public required int Int32 { get; init; }

    [DataMember]
    public required long Int64 { get; init; }

    [DataMember]
    public required Int128 Int128 { get; init; }

    [DataMember]
    public required byte UInt8 { get; init; }

    [DataMember]
    public required ushort UInt16 { get; init; }

    [DataMember]
    public required uint UInt32 { get; init; }

    [DataMember]
    public required ulong UInt64 { get; init; }

    [DataMember]
    public required UInt128 UInt128 { get; init; }

    [DataMember]
    public required Half Binary16 { get; init; }

    [DataMember]
    public required float Binary32 { get; init; }

    [DataMember]
    public required double Binary64 { get; init; }

    [DataMember]
    public required Binary128 Binary128 { get; init; }

    [DataMember]
    public required Decimal32 Decimal32 { get; init; }

    [DataMember]
    public required Decimal64 Decimal64 { get; init; }

    [DataMember]
    public required Decimal128 Decimal128 { get; init; }

    [DataMember]
    public required string Text { get; init; }

    [DataMember]
    public required byte[] Bytes { get; init; }

    [DataMember]
    public required Guid Uuid { get; init; }

    [DataMember]
    public required Uri Uri { get; init; }

    [DataMember]
    public required DateTimeOffset DateTime { get; init; }

    [DataMember]
    public required DateOnly Date { get; init; }

    [DataMember]
    public required TimeOnly Time { get; init; }

    [DataMember]
    public required TimeSpan Duration { get; init; }

    [DataMember]
    public required JsonNode Tree { get; init; }

    [DataMember]
    public required Color Color { get; init; }

    [DataMember]
    public required Permission Permission { get; init; }

    [DataMember]
    public Level? Level { get; init; }

    [DataMember]
    public required IReadOnlyList<IReadOnlyList<int>> Nested { get; init; }

    [DataMember]
    public required IReadOnlyDictionary<string, IReadOnlyList<string?>> Map { get; init; }

    [DataMember]
    public required IReadOnlyCollection<long> Collection { get; init; }

    [DataMember]
    public Shape? Shape { get; init; }
}

/// <summary>A positional record: the generated read builds it through its constructor.</summary>
[DataContract]
internal sealed record Positional(
    [property: DataMember] int Count,
    [property: DataMember] IReadOnlyList<string> Names
)
{
    [DataMember]
    public string? Note { get; init; }
}

/// <summary>A case of no union: a value of it in a <c>Shape</c> slot is refused.</summary>
[DataContract]
internal sealed record Triangle : Shape
{
    [DataMember]
    public required int Side { get; init; }
}

/// <summary>A duration and nothing else, to read counts a <c>TimeSpan</c> cannot hold.</summary>
[DataContract]
internal sealed record OneSpan
{
    [DataMember]
    public required TimeSpan Span { get; init; }
}

/// <summary>A uri and nothing else, to read texts the grammar refuses.</summary>
[DataContract]
internal sealed record OneUri
{
    [DataMember]
    public required Uri Link { get; init; }

    [DataMember]
    public Uri? Mirror { get; init; }
}

/// <summary>A tree: the type refers to itself.</summary>
[DataContract]
internal sealed record Node
{
    [DataMember]
    public required string Name { get; init; }

    [DataMember]
    public Node? Parent { get; init; }

    [DataMember]
    public required IReadOnlyList<Node> Children { get; init; }
}

/// <summary>A list of itself: a body can claim a count at every level.</summary>
[DataContract]
internal sealed record Tree
{
    [DataMember]
    public required IReadOnlyList<Tree> Children { get; init; }
}

/// <summary>A map of itself.</summary>
[DataContract]
internal sealed record Bush
{
    [DataMember]
    public required IReadOnlyDictionary<string, Bush> Twigs { get; init; }
}
