// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>The kinds of <c>spec/slots.json</c> that a contract type can take on the wire, by the id the slot table gives them.</summary>
public enum WireKind
{
    /// <summary><c>boolean</c>.</summary>
    Boolean,

    /// <summary><c>int8</c>.</summary>
    Integer8,

    /// <summary><c>int16</c>.</summary>
    Integer16,

    /// <summary><c>int32</c>.</summary>
    Integer32,

    /// <summary><c>int64</c>.</summary>
    Integer64,

    /// <summary><c>int128</c>.</summary>
    Integer128,

    /// <summary><c>uint8</c>.</summary>
    Unsigned8,

    /// <summary><c>uint16</c>.</summary>
    Unsigned16,

    /// <summary><c>uint32</c>.</summary>
    Unsigned32,

    /// <summary><c>uint64</c>.</summary>
    Unsigned64,

    /// <summary><c>uint128</c>.</summary>
    Unsigned128,

    /// <summary><c>binary16</c>.</summary>
    Binary16,

    /// <summary><c>binary32</c>.</summary>
    Binary32,

    /// <summary><c>binary64</c>.</summary>
    Binary64,

    /// <summary><c>binary128</c>.</summary>
    Binary128,

    /// <summary><c>decimal32</c>.</summary>
    Decimal32,

    /// <summary><c>decimal64</c>.</summary>
    Decimal64,

    /// <summary><c>decimal128</c>.</summary>
    Decimal128,

    /// <summary><c>string</c>.</summary>
    Text,

    /// <summary><c>bytes</c>.</summary>
    Bytes,

    /// <summary><c>uuid</c>.</summary>
    Uuid,

    /// <summary><c>uri</c>.</summary>
    Uri,

    /// <summary><c>datetime</c>.</summary>
    DateTime,

    /// <summary><c>date</c>.</summary>
    Date,

    /// <summary><c>time</c>.</summary>
    Time,

    /// <summary><c>duration</c>.</summary>
    Duration,

    /// <summary><c>enum</c> (no <c>[Flags]</c>).</summary>
    Enum,

    /// <summary><c>flags</c> (a <c>[Flags]</c> enum).</summary>
    Flags,

    /// <summary><c>list</c>.</summary>
    List,

    /// <summary><c>map</c>.</summary>
    Map,

    /// <summary><c>ref</c>: an object type.</summary>
    Ref,

    /// <summary><c>generic</c>: a closed use of a generic object type.</summary>
    Generic,

    /// <summary><c>union</c>.</summary>
    Union,

    /// <summary><c>json</c>.</summary>
    Json,

    /// <summary><c>nullable</c>.</summary>
    Nullable,
}

/// <summary>One slot of the walk: the kind, the C# type, and what the kind holds.</summary>
public sealed class WireNode
{
    internal WireNode(WireKind kind, ITypeSymbol type)
    {
        Kind = kind;
        Type = type;
    }

    /// <summary>The kind of the slot.</summary>
    public WireKind Kind { get; }

    /// <summary>The C# type of the slot, with its nullable annotation.</summary>
    public ITypeSymbol Type { get; }

    /// <summary>The key of a <see cref="WireKind.Map"/>: a <see cref="WireKind.Text"/> or a <see cref="WireKind.Uuid"/> slot; otherwise <see langword="null"/>.</summary>
    public WireNode? Key { get; internal set; }

    /// <summary>The element of a <see cref="WireKind.List"/>, the value of a <see cref="WireKind.Map"/>, the inner slot of a <see cref="WireKind.Nullable"/>; otherwise <see langword="null"/>.</summary>
    public WireNode? Item { get; internal set; }

    /// <summary>The object type of a <see cref="WireKind.Ref"/> or <see cref="WireKind.Generic"/>; otherwise <see langword="null"/>.</summary>
    public WireObject? Contract { get; internal set; }

    /// <summary>The union of a <see cref="WireKind.Union"/>; otherwise <see langword="null"/>.</summary>
    public WireUnion? Union { get; internal set; }

    /// <summary>The enum type of a <see cref="WireKind.Enum"/> or <see cref="WireKind.Flags"/>; otherwise <see langword="null"/>.</summary>
    public WireEnumeration? Enumeration { get; internal set; }
}

/// <summary>An object type with its members in wire order (OT-WIRE-523); one per closed generic use.</summary>
public sealed class WireObject
{
    private readonly List<WireMember> _members = [];
    private readonly List<WireNode> _arguments = [];

    internal WireObject(INamedTypeSymbol symbol, string id, string identity)
    {
        Symbol = symbol;
        Id = id;
        Stem = id;
        Identity = identity;
    }

    /// <summary>The identity of the type: its full name with type arguments and their nullable annotations.</summary>
    internal string Identity { get; }

    /// <summary>The C# type; a closed generic for a closed use.</summary>
    public INamedTypeSymbol Symbol { get; }

    /// <summary>The catalog id: the C# type name, without type arguments.</summary>
    public string Id { get; }

    /// <summary>The start of the codec class name: <see cref="Id"/>, with the namespace when the id is shared.</summary>
    internal string Stem { get; set; }

    /// <summary>The slots of the type arguments of a closed generic, in declaration order; empty for a type that is not generic.</summary>
    public IReadOnlyList<WireNode> Arguments => _arguments;

    /// <summary>The members, every inheritance level included, in position order.</summary>
    public IReadOnlyList<WireMember> Members => _members;

    internal List<WireMember> MemberList => _members;

    internal List<WireNode> ArgumentList => _arguments;

    /// <summary>The <c>OpenTransport.Serialization.Generated</c> name of the codec class of this object.</summary>
    public string CodecName { get; internal set; } = string.Empty;

    /// <summary>The constructor the generated read calls, or <see langword="null"/> when an object initializer builds the value.</summary>
    internal IMethodSymbol? Constructor { get; set; }

    /// <summary>The data member each parameter of <see cref="Constructor"/> stands for, in the order of the parameters.</summary>
    internal List<WireMember> ConstructorMembers { get; } = [];

    /// <summary>Whether a union lists the type as a case: its members then get a function of their own.</summary>
    internal bool IsUnionCase { get; set; }
}

/// <summary>One data member of an object.</summary>
public sealed class WireMember
{
    private static readonly SymbolDisplayFormat _nameOnly = new(
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
    );

    internal WireMember(
        IPropertySymbol property,
        string wireName,
        int level,
        int? order,
        WireNode node
    )
    {
        Property = property;
        Reference = property.ToDisplayString(_nameOnly);
        WireName = wireName;
        Level = level;
        Order = order;
        Node = node;
    }

    /// <summary>The C# property.</summary>
    public IPropertySymbol Property { get; }

    /// <summary>The C# name of the property.</summary>
    public string PropertyName => Property.Name;

    /// <summary>The name of the property as C# code writes it: a keyword is escaped (<c>@event</c>).</summary>
    internal string Reference { get; }

    /// <summary>The name on the wire: the C# name with its first character lowered (OT-WIRE-527).</summary>
    public string WireName { get; }

    /// <summary>The inheritance level of the type that declares the member; the root is level 0 (OT-WIRE-523).</summary>
    public int Level { get; }

    /// <summary>The <c>Order</c> of <c>[DataMember]</c>, or <see langword="null"/> when none is given.</summary>
    public int? Order { get; }

    /// <summary>The 0-based rank of the member among all the members of the type (OT-WIRE-524).</summary>
    public int Position { get; internal set; }

    /// <summary>The slot of the member.</summary>
    public WireNode Node { get; }
}

/// <summary>A union: the closed list of cases of an abstract contract record.</summary>
public sealed class WireUnion
{
    private readonly List<WireUnionCase> _cases = [];

    internal WireUnion(INamedTypeSymbol symbol, string id)
    {
        Symbol = symbol;
        Id = id;
        Stem = id;
    }

    /// <summary>The abstract base type.</summary>
    public INamedTypeSymbol Symbol { get; }

    /// <summary>The catalog id: the C# type name.</summary>
    public string Id { get; }

    /// <summary>The start of the codec class name, as <see cref="WireObject.Stem"/>.</summary>
    internal string Stem { get; set; }

    /// <summary>The cases in tag order: ascending by the UTF-8 bytes of their ids (OT-WIRE-530).</summary>
    public IReadOnlyList<WireUnionCase> Cases => _cases;

    internal List<WireUnionCase> CaseList => _cases;

    /// <summary>The identity of the type, nullable annotations included.</summary>
    internal string Identity { get; set; } = string.Empty;

    /// <summary>The <c>OpenTransport.Serialization.Generated</c> name of the codec class of this union.</summary>
    public string CodecName { get; internal set; } = string.Empty;
}

/// <summary>One case of a union.</summary>
public sealed class WireUnionCase
{
    internal WireUnionCase(string id, int tag, WireObject contract)
    {
        Id = id;
        Tag = tag;
        Contract = contract;
    }

    /// <summary>The case id: the name of the case type with its first character lowered.</summary>
    public string Id { get; }

    /// <summary>The rank of the id among the ids of the union by their UTF-8 bytes; the first item of a MessagePack union (OT-WIRE-530).</summary>
    public int Tag { get; }

    /// <summary>The members of the case, the members of the base included.</summary>
    public WireObject Contract { get; }
}

/// <summary>An enum or flags type: its underlying integer kind and its declared values.</summary>
public sealed class WireEnumeration
{
    internal WireEnumeration(
        INamedTypeSymbol symbol,
        string id,
        WireKind underlying,
        bool isFlags,
        IReadOnlyList<WireEnumerationMember> members
    )
    {
        Symbol = symbol;
        Id = id;
        Stem = id;
        Underlying = underlying;
        IsFlags = isFlags;
        Members = members;
    }

    /// <summary>The enum type.</summary>
    public INamedTypeSymbol Symbol { get; }

    /// <summary>The catalog id: the C# type name.</summary>
    public string Id { get; }

    /// <summary>The start of the codec class name, as <see cref="WireObject.Stem"/>.</summary>
    internal string Stem { get; set; }

    /// <summary>The identity of the type, nullable annotations included.</summary>
    internal string Identity { get; set; } = string.Empty;

    /// <summary>The integer kind the enum is written in (<c>int32</c> when none is declared).</summary>
    public WireKind Underlying { get; }

    /// <summary>Whether the type is a <c>[Flags]</c> enum.</summary>
    public bool IsFlags { get; }

    /// <summary>The declared values in declaration order.</summary>
    public IReadOnlyList<WireEnumerationMember> Members { get; }

    /// <summary>The <c>OpenTransport.Serialization.Generated</c> name of the codec class of this enum.</summary>
    public string CodecName { get; internal set; } = string.Empty;
}

/// <summary>A declared enum value.</summary>
public sealed class WireEnumerationMember
{
    internal WireEnumerationMember(string name, string literal)
    {
        Name = name;
        Literal = literal;
    }

    /// <summary>The C# name of the constant.</summary>
    public string Name { get; }

    /// <summary>The value as a C# integer literal of the underlying type, in the invariant culture.</summary>
    public string Literal { get; }
}

/// <summary>What the walk made of one root.</summary>
public sealed class RootWalk
{
    internal RootWalk(ITypeSymbol root, WireNode? node, string codecName)
    {
        Root = root;
        Node = node;
        CodecName = codecName;
    }

    /// <summary>The root as it was given.</summary>
    public ITypeSymbol Root { get; }

    /// <summary>The slot-kind tree of the root; <see langword="null"/> when the walk reported an error for it.</summary>
    public WireNode? Node { get; }

    /// <summary>The name of the codec class of the root; empty when <see cref="Node"/> is <see langword="null"/>.</summary>
    public string CodecName { get; }
}

/// <summary>A file the generator emits.</summary>
public sealed class GeneratedSource
{
    internal GeneratedSource(string hintName, string text)
    {
        HintName = hintName;
        Text = text;
    }

    /// <summary>The file name to give <c>AddSource</c>.</summary>
    public string HintName { get; }

    /// <summary>The C# text.</summary>
    public string Text { get; }
}

/// <summary>The outcome of one <see cref="WireGenerator.Generate(Compilation, IEnumerable{ITypeSymbol}, CatalogInfo?)"/> call.</summary>
public sealed class GenerationResult
{
    internal GenerationResult(
        IReadOnlyList<RootWalk> roots,
        IReadOnlyList<GeneratedSource> sources,
        IReadOnlyList<Diagnostic> diagnostics,
        CatalogOutput? catalog
    )
    {
        Roots = roots;
        Sources = sources;
        Diagnostics = diagnostics;
        Catalog = catalog;
    }

    /// <summary>The qualified names of the types whose codec class names carry their namespace (<see cref="TypeWalker.QualifySharedNames"/>).</summary>
    internal ICollection<string> SharedNames { get; set; } = [];

    /// <summary>One entry per root, in the order the roots were given.</summary>
    public IReadOnlyList<RootWalk> Roots { get; }

    /// <summary>The emitted files; empty when the walk reported an error.</summary>
    public IReadOnlyList<GeneratedSource> Sources { get; }

    /// <summary>The <c>OTS</c> diagnostics, in a stable order.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>The catalog of the walked types; <see langword="null"/> when none was asked for or an error was reported.</summary>
    public CatalogOutput? Catalog { get; }
}
