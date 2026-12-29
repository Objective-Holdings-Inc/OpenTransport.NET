// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>What a catalog says about the API as a whole (<c>info</c>); the host reads both from MSBuild properties.</summary>
public sealed class CatalogInfo
{
    /// <summary>Creates the info of a catalog; a missing or malformed value is reported as <c>OTS0029</c>.</summary>
    /// <param name="title">The title of the API: one line of 1 to 256 UTF-16 code units (OT-CAT-011).</param>
    /// <param name="version">The version of the API itself, <c>&lt;major&gt;.&lt;minor&gt;</c> (OT-CAT-003).</param>
    public CatalogInfo(string? title, string? version)
    {
        Title = title;
        Version = version;
    }

    /// <summary>The title of the API, as given.</summary>
    public string? Title { get; }

    /// <summary>The version of the API, as given.</summary>
    public string? Version { get; }
}

/// <summary>The catalog of one walk.</summary>
public sealed class CatalogOutput
{
    internal CatalogOutput(string json) => Json = json;

    /// <summary>The catalog text: deterministic, indented, ending in a line feed.</summary>
    public string Json { get; }
}

/// <summary>The document the writer builds from the walk before it writes it: the types of <c>catalog.md</c> section 4, the closed uses of OT-CAT-004.</summary>
internal sealed class CatalogDocument(string title, string version)
{
    internal string Title { get; } = title;

    internal string Version { get; } = version;

    /// <summary>Every type entry, in no order; the writer sorts them.</summary>
    internal List<CatalogType> Types { get; } = [];

    /// <summary>Every service entry, in no order; the writer sorts them.</summary>
    internal List<CatalogService> Services { get; } = [];

    /// <summary>The minimal set of closed generic uses that no member names (OT-CAT-004), ascending by bytes.</summary>
    internal List<TypeExpr> ClosedUses { get; } = [];
}

/// <summary>A type entry: the name, the C# symbol it comes from (for the location of a fault) and its description.</summary>
internal abstract class CatalogType(string name, ISymbol symbol, string? description)
{
    /// <summary>The qualified name, the identity of the type and the text of every reference to it (OT-CAT-097).</summary>
    internal string Name { get; } = name;

    /// <summary>The C# namespace; empty for a type in the global namespace, which the rules refuse.</summary>
    internal string Namespace => Name.Substring(0, Math.Max(0, Name.LastIndexOf('.')));

    /// <summary>The name without its namespace.</summary>
    internal string SimpleName => Name.Substring(Name.LastIndexOf('.') + 1);

    internal ISymbol Symbol { get; } = symbol;

    internal string? Description { get; } = description;
}

/// <summary>An <c>object</c> entry: an object, an abstract base or a generic template, written once from its original definition.</summary>
internal sealed class CatalogObject(
    string name,
    ISymbol symbol,
    string? description,
    IReadOnlyList<string> parameters,
    bool isAbstract,
    NamedExpr? parent,
    IReadOnlyList<CatalogMember> members
) : CatalogType(name, symbol, description)
{
    internal IReadOnlyList<string> Parameters { get; } = parameters;

    internal bool IsAbstract { get; } = isAbstract;

    internal NamedExpr? Parent { get; } = parent;

    /// <summary>The members this type declares itself, in position order.</summary>
    internal IReadOnlyList<CatalogMember> Members { get; } = members;
}

/// <summary>A <c>union</c> entry: the abstract base of its cases, with its own level of members.</summary>
internal sealed class CatalogUnion(
    string name,
    INamedTypeSymbol symbol,
    string? description,
    IReadOnlyList<CatalogMember> members,
    IReadOnlyList<CatalogCase> cases
) : CatalogType(name, symbol, description)
{
    internal IReadOnlyList<CatalogMember> Members { get; } = members;

    /// <summary>The cases ascending by tag.</summary>
    internal IReadOnlyList<CatalogCase> Cases { get; } = cases;
}

/// <summary>A case of a union.</summary>
internal sealed class CatalogCase(string id, string type, int tag)
{
    internal string Id { get; } = id;

    internal string Type { get; } = type;

    internal int Tag { get; } = tag;
}

/// <summary>An <c>enum</c> entry.</summary>
internal sealed class CatalogEnum(
    string name,
    ISymbol symbol,
    string? description,
    string underlying,
    bool isFlags,
    IReadOnlyList<CatalogEnumMember> members
) : CatalogType(name, symbol, description)
{
    internal string Underlying { get; } = underlying;

    internal bool IsFlags { get; } = isFlags;

    internal IReadOnlyList<CatalogEnumMember> Members { get; } = members;
}

/// <summary>A declared enum value: the name with its first letter lowered, and the value as a decimal integer text.</summary>
internal sealed class CatalogEnumMember(
    string name,
    string value,
    string? description,
    ISymbol symbol
)
{
    internal string Name { get; } = name;

    internal string Value { get; } = value;

    internal string? Description { get; } = description;

    internal ISymbol Symbol { get; } = symbol;
}

/// <summary>What the catalog writer found for a <c>[ClientDefault]</c> marker (OT-CAT-110).</summary>
internal enum ClientDefaultState
{
    /// <summary>The member is not marked.</summary>
    None,

    /// <summary>The marker is present and there is no initializer.</summary>
    Missing,

    /// <summary>The marker is present and the initializer is not a compile-time constant.</summary>
    NotConstant,

    /// <summary>The marker is present and the initializer is a compile-time constant (null included).</summary>
    Constant,
}

/// <summary>A member of an object or a union.</summary>
internal sealed class CatalogMember(
    string name,
    TypeExpr type,
    int? order,
    int position,
    string? description,
    IPropertySymbol symbol,
    ClientDefaultState clientDefaultState = ClientDefaultState.None,
    object? clientDefaultValue = null,
    string? clientDefaultFault = null
)
{
    internal string Name { get; } = name;

    internal TypeExpr Type { get; } = type;

    internal int? Order { get; } = order;

    internal int Position { get; } = position;

    internal string? Description { get; } = description;

    internal IPropertySymbol Symbol { get; } = symbol;

    internal ClientDefaultState ClientDefaultState { get; } = clientDefaultState;

    internal object? ClientDefaultValue { get; } = clientDefaultValue;

    /// <summary>
    /// A <c>client-default-not-constant</c> message when more than one constant source disagrees; otherwise null and
    /// <see cref="CatalogClientDefault.TryWrite"/> writes the usual message for the state.
    /// </summary>
    internal string? ClientDefaultFault { get; } = clientDefaultFault;

    /// <summary>The JSON fragment of <c>clientDefault</c> when the marker is valid; otherwise null and the key is not written.</summary>
    internal string? ClientDefaultJson { get; set; }
}
