// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace OpenTransport.AotSmoke;

// Contract types of the AOT smoke: the generator writes their codecs at build time, and the published binary runs them.

[DataContract]
internal sealed record Row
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

[DataContract]
[KnownType(typeof(Round))]
[KnownType(typeof(Cube))]
internal abstract record Solid;

[DataContract]
internal sealed record Round : Solid
{
    [DataMember]
    public required int Radius { get; init; }

    [DataMember]
    public string? Label { get; init; }
}

[DataContract]
internal sealed record Cube : Solid
{
    [DataMember]
    public required int Side { get; init; }
}

[DataContract]
internal sealed record Pager<T>
{
    [DataMember]
    public required int Total { get; init; }

    [DataMember]
    public string? Next { get; init; }

    [DataMember]
    public required IReadOnlyList<T> Items { get; init; }
}

[DataContract]
internal enum Mood
{
    [EnumMember]
    Calm = 1,

    [EnumMember]
    Eager = 5,
}

[DataContract]
internal sealed record Grid
{
    [DataMember]
    public required IReadOnlyList<IReadOnlyList<int>> Rows { get; init; }

    [DataMember]
    public required IReadOnlyDictionary<string, Solid> Named { get; init; }

    [DataMember]
    public required Pager<string> Page { get; init; }

    [DataMember]
    public Mood? Mood { get; init; }

    [DataMember]
    public required TimeSpan Elapsed { get; init; }

    [DataMember]
    public required Guid Id { get; init; }

    [DataMember]
    public required System.Numerics.Decimal128 Price { get; init; }

    /// <summary>A C# decimal is the decimal128 slot (OpenTransport.NET-archive#180).</summary>
    [DataMember]
    public required decimal Cost { get; init; }

    [DataMember]
    public required IReadOnlyList<decimal?> Costs { get; init; }

    [DataMember]
    public required IReadOnlyDictionary<Guid, string> ById { get; init; }

    /// <summary>A uri is a System.Uri, written from its original text (OT-WIRE-420, OT-WIRE-422).</summary>
    [DataMember]
    public required Uri Home { get; init; }

    [DataMember]
    public IReadOnlyList<Uri>? Mirrors { get; init; }
}

/// <summary>Asks for the codec of a closed generic that no contract member mentions.</summary>
internal abstract class Roots
{
    [OpenTransport.Serialization.Generated.WireRoots]
    internal abstract void Of(Pager<int> page);
}
