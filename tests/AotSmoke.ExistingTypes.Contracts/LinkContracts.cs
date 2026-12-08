using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Acme.Links.Contracts;

// Hand-written contract types of an application that keeps its DTOs in a Contracts project of its own. opentransport-gen
// generates the hub stubs for links.catalog.json against these types (--types-namespace) and writes none of them. This
// project does not reference the serialization generator: the project that holds the stubs writes the codecs.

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
