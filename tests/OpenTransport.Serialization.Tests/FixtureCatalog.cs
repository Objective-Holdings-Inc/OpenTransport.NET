// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>A type expression of the fixture and the vector slots: <c>int32</c>, <c>list&lt;T&gt;</c>, <c>Page&lt;int32&gt;</c>, <c>nullable&lt;Leaf&gt;</c>.</summary>
internal sealed record TypeExpr(string Name, IReadOnlyList<TypeExpr> Arguments)
{
    /// <summary>Parses an expression: a name, then optionally <c>&lt;</c>, arguments separated by <c>,</c>, and <c>&gt;</c>.</summary>
    internal static TypeExpr Parse(string text)
    {
        var position = 0;
        var expression = ParseAt(text, ref position);
        return position == text.Length
            ? expression
            : throw new FormatException($"'{text}' has text after the type at {position}");
    }

    /// <summary>The expression with every parameter name replaced by its argument.</summary>
    internal TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) =>
        bindings.TryGetValue(Name, out var bound) && Arguments.Count == 0
            ? bound
            : this with
            {
                Arguments = [.. Arguments.Select(a => a.Substitute(bindings))],
            };

    private static TypeExpr ParseAt(string text, ref int position)
    {
        var start = position;
        while (position < text.Length && text[position] is not ('<' or '>' or ','))
        {
            position++;
        }

        var name = text[start..position];
        if (name.Length == 0)
        {
            throw new FormatException($"'{text}' has an empty type name at {start}");
        }

        var arguments = new List<TypeExpr>();
        if (position < text.Length && text[position] == '<')
        {
            position++;
            while (true)
            {
                arguments.Add(ParseAt(text, ref position));
                if (position < text.Length && text[position] == ',')
                {
                    position++;
                    continue;
                }

                break;
            }

            if (position >= text.Length || text[position] != '>')
            {
                throw new FormatException($"'{text}' has an unclosed '<'");
            }

            position++;
        }

        return new TypeExpr(name, arguments);
    }
}

/// <summary>One member of an object type of the fixture: its own level only, as the file lists it.</summary>
internal sealed record CatalogMember(string Name, string Type, int? Order, int? Position);

/// <summary>A case of a union of the fixture: its id, the object type of its members and the tag the MessagePack layout would use.</summary>
internal sealed record CatalogCase(string Id, string Type, int Tag);

/// <summary>
/// One entry of <c>vectors/fixture.opentransport.json</c>: an object type (<c>parent</c>, <c>parameters</c>,
/// members), an enum or flags type (<c>underlying</c>, members with a value) or a union (cases).
/// </summary>
internal sealed record CatalogType(
    string Name,
    string Entry,
    string? Parent,
    IReadOnlyList<string> Parameters,
    IReadOnlyList<CatalogMember> Members,
    IReadOnlyList<CatalogCase> Cases
);

/// <summary>
/// The fixture catalog of the objects vectors and the layouts the runner derives from it. The runner does not trust
/// the stated <c>position</c> of a member: <see cref="Layout"/> ranks the members by level, order and name
/// (OT-WIRE-523) and refuses a catalog whose stated positions differ (OT-WIRE-524).
/// </summary>
internal sealed class FixtureCatalog
{
    private static readonly Lazy<FixtureCatalog> _fixture = new(Load);

    private readonly Dictionary<string, CatalogType> _types;

    private FixtureCatalog(Dictionary<string, CatalogType> types) => _types = types;

    internal static FixtureCatalog Fixture => _fixture.Value;

    internal IEnumerable<CatalogType> Types => _types.Values;

    internal CatalogType? Find(string name) => _types.GetValueOrDefault(name);

    /// <summary>
    /// The members of an object type in wire order, every level of its chain included, each with its type expression
    /// (a parameter of a generic replaced by the argument). Throws when a stated position differs from the rank.
    /// </summary>
    internal List<CatalogMember> Layout(TypeExpr type)
    {
        var chain = Chain(type.Name);
        var problems = MemberOrder.PositionProblems([.. chain.Select(AsLevel)]);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"the fixture type {type.Name} disagrees with OT-WIRE-523: {string.Join("; ", problems)}"
            );
        }

        var declared = chain.SelectMany(t => t.Members).ToDictionary(m => m.Name);
        var parameters = chain.SelectMany(t => t.Parameters).ToList();
        if (parameters.Count != type.Arguments.Count)
        {
            throw new InvalidOperationException(
                $"{type.Name} takes {parameters.Count} type arguments, the slot gives {type.Arguments.Count}"
            );
        }

        var bindings = parameters.Zip(type.Arguments).ToDictionary(p => p.First, p => p.Second);
        return
        [
            .. MemberOrder
                .Rank([.. chain.Select(AsLevel)])
                .Select(ranked =>
                {
                    var member = declared[ranked.Name];
                    return member with
                    {
                        Type = Render(TypeExpr.Parse(member.Type).Substitute(bindings)),
                    };
                }),
        ];
    }

    /// <summary>The type and its base types, root first.</summary>
    internal List<CatalogType> Chain(string name)
    {
        var chain = new List<CatalogType>();
        for (var current = name; current is not null; )
        {
            var type =
                Find(current)
                ?? throw new InvalidOperationException($"the fixture has no type {current}");
            chain.Insert(0, type);
            current = type.Parent;
        }

        return chain;
    }

    internal static DeclaredLevel AsLevel(CatalogType type) =>
        new(
            type.Name,
            type.Parent,
            [.. type.Members.Select(m => new DeclaredMember(m.Name, m.Order, m.Position, m.Type))]
        );

    internal static string Render(TypeExpr expression) =>
        expression.Arguments.Count == 0
            ? expression.Name
            : $"{expression.Name}<{string.Join(",", expression.Arguments.Select(Render))}>";

    private static FixtureCatalog Load()
    {
        var path = Path.Combine(SpecLocator.Find(), "vectors", "fixture.opentransport.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var types = new Dictionary<string, CatalogType>();
        foreach (var e in document.RootElement.GetProperty("types").EnumerateArray())
        {
            var type = new CatalogType(
                e.GetProperty("name").GetString()!,
                e.GetProperty("entry").GetString()!,
                e.TryGetProperty("parent", out var parent) ? parent.GetString() : null,
                e.TryGetProperty("parameters", out var parameters)
                    ? [.. parameters.EnumerateArray().Select(p => p.GetString()!)]
                    : [],
                e.GetProperty("entry").GetString() == "object"
                    ? [.. e.GetProperty("members").EnumerateArray().Select(ReadMember)]
                    : [],
                e.TryGetProperty("cases", out var cases)
                    ? [.. cases.EnumerateArray().Select(ReadCase)]
                    : []
            );
            types[type.Name] = type;
        }

        return new FixtureCatalog(types);
    }

    private static CatalogMember ReadMember(JsonElement e) =>
        new(
            e.GetProperty("name").GetString()!,
            e.GetProperty("type").GetString()!,
            e.TryGetProperty("order", out var order) ? order.GetInt32() : null,
            e.TryGetProperty("position", out var position) ? position.GetInt32() : null
        );

    private static CatalogCase ReadCase(JsonElement e) =>
        new(
            e.GetProperty("id").GetString()!,
            e.GetProperty("type").GetString()!,
            e.GetProperty("tag").GetInt32()
        );
}
