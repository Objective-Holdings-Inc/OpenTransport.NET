// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Acme.Links.Contracts;

// Hand-written contract types of an application that keeps its DTOs in a Contracts project of its own. opentransport-gen
// generates the hub stubs for links.catalog.json against these types (--types-namespace) and writes none of them. This
// project does not reference the serialization generator: the project that holds the stubs writes the codecs.

/// <summary>
/// What a connector may do: a set of bits, one integer on the wire. It has a zero member, a member that covers two bits
/// (<see cref="ReadWrite"/>) and a bit that no member declares (4), so the mask is 1, 2 and 8 and every other bit is refused.
/// </summary>
[DataContract]
[Flags]
public enum ConnectorOperations
{
    /// <summary>Nothing.</summary>
    [EnumMember]
    None = 0,

    /// <summary>Read.</summary>
    [EnumMember]
    Read = 1,

    /// <summary>Write.</summary>
    [EnumMember]
    Write = 2,

    /// <summary>Read and write: a declared member that covers two bits.</summary>
    [EnumMember]
    ReadWrite = 3,

    /// <summary>Delete.</summary>
    [EnumMember]
    Delete = 8,
}

/// <summary>What a connector was granted, and what was taken back.</summary>
[DataContract]
public sealed record ConnectorGrantDto
{
    /// <summary>The name of the connector.</summary>
    [DataMember]
    public required string Connector { get; init; }

    /// <summary>The operations granted.</summary>
    [DataMember]
    public required ConnectorOperations Operations { get; init; }

    /// <summary>The operations taken back, when some were.</summary>
    [DataMember]
    public ConnectorOperations? Revoked { get; init; }
}

/// <summary>The state of a link.</summary>
[DataContract]
public enum LinkState
{
    /// <summary>Waiting for the owner.</summary>
    [EnumMember]
    Pending = 0,

    /// <summary>In use.</summary>
    [EnumMember]
    Linked = 1,

    /// <summary>Withdrawn.</summary>
    [EnumMember]
    Revoked = 2,
}

/// <summary>One link.</summary>
[DataContract]
public sealed record LinkEntryDto
{
    /// <summary>The id of the link.</summary>
    [DataMember]
    public required Guid Id { get; init; }

    /// <summary>The label of the link.</summary>
    [DataMember]
    public required string Label { get; init; }

    /// <summary>The state of the link.</summary>
    [DataMember]
    public required LinkState State { get; init; }
}

/// <summary>A flat message of the stream: a kind, and the members that kind uses.</summary>
[DataContract]
public sealed record LinkStreamDto
{
    /// <summary>What the message asks or reports.</summary>
    [DataMember]
    public required string Kind { get; init; }

    /// <summary>The link the message is about, when it is about one.</summary>
    [DataMember]
    public Guid? Id { get; init; }

    /// <summary>The label of the link, when the kind carries one.</summary>
    [DataMember]
    public string? Label { get; init; }

    /// <summary>The state of the link, when the kind carries one.</summary>
    [DataMember]
    public LinkState? State { get; init; }

    /// <summary>The links of a listing, when the kind is a listing.</summary>
    [DataMember]
    public IReadOnlyList<LinkEntryDto>? Entries { get; init; }

    /// <summary>Rows of text, a list of lists.</summary>
    [DataMember]
    public required IReadOnlyList<IReadOnlyList<string>> Rows { get; init; }
}

/// <summary>What the server reports about the links.</summary>
[DataContract]
[KnownType(typeof(LinkAdded))]
[KnownType(typeof(LinkRemoved))]
public abstract record LinkEvent;

/// <summary>A link was added.</summary>
[DataContract]
public sealed record LinkAdded : LinkEvent
{
    /// <summary>The link that was added.</summary>
    [DataMember]
    public required LinkEntryDto Entry { get; init; }
}

/// <summary>A link was removed.</summary>
[DataContract]
public sealed record LinkRemoved : LinkEvent
{
    /// <summary>The id of the link that was removed.</summary>
    [DataMember]
    public required Guid Id { get; init; }
}
