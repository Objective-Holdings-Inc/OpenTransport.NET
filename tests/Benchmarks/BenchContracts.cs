// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Runtime.Serialization;

namespace OpenTransport.Benchmarks.Contracts;

/// <summary>The contracts of the benchmark: the same shapes as the hand-written codecs, as the generator sees them.</summary>
[DataContract]
internal sealed record FiveMembers
{
    [DataMember]
    public required int Alpha { get; init; }

    [DataMember]
    public string? Beta { get; init; }

    [DataMember]
    public required Half Delta { get; init; }

    [DataMember]
    public int? Epsilon { get; init; }

    [DataMember]
    public required string Gamma { get; init; }
}

[DataContract]
internal sealed record TwentyMembers
{
    [DataMember]
    public required int I0 { get; init; }

    [DataMember]
    public required int I1 { get; init; }

    [DataMember]
    public required int I2 { get; init; }

    [DataMember]
    public required int I3 { get; init; }

    [DataMember]
    public required int I4 { get; init; }

    [DataMember]
    public required int I5 { get; init; }

    [DataMember]
    public required int I6 { get; init; }

    [DataMember]
    public required int I7 { get; init; }

    [DataMember]
    public required int I8 { get; init; }

    [DataMember]
    public required int I9 { get; init; }

    [DataMember]
    public int? N0 { get; init; }

    [DataMember]
    public int? N1 { get; init; }

    [DataMember]
    public int? N2 { get; init; }

    [DataMember]
    public int? N3 { get; init; }

    [DataMember]
    public required string S0 { get; init; }

    [DataMember]
    public required string S1 { get; init; }

    [DataMember]
    public required string S2 { get; init; }

    [DataMember]
    public required string S3 { get; init; }

    [DataMember]
    public required string S4 { get; init; }

    [DataMember]
    public required string S5 { get; init; }
}

[DataContract]
internal sealed record FifteenMembers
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

[DataContract]
[KnownType(typeof(Circle))]
[KnownType(typeof(Square))]
internal abstract record Solid;

[DataContract]
internal sealed record Circle : Solid
{
    [DataMember]
    public string? Label { get; init; }

    [DataMember]
    public required int Radius { get; init; }
}

[DataContract]
internal sealed record Square : Solid
{
    [DataMember]
    public required int Side { get; init; }
}

/// <summary>Asks for the codec of the <c>json</c> tree the benchmark measures.</summary>
internal abstract class Roots
{
    [OpenTransport.Serialization.Generated.WireRoots]
    internal abstract void Of(OpenTransport.Serialization.JsonNode tree);
}
