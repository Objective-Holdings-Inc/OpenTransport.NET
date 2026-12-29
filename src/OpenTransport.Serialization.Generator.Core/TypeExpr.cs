// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// A type expression of <c>spec/catalog.md</c> section 5 as a tree: a kind, a name with arguments (a type, a closed generic
/// or a type parameter), <c>list</c>, <c>map</c>, <c>map&lt;uuid,V&gt;</c> or <c>nullable</c>. The text form is the only
/// form, with no space.
/// </summary>
internal abstract class TypeExpr
{
    private string? _text;

    /// <summary>The text of the expression, as the catalog holds it.</summary>
    internal string Text => _text ??= Render();

    /// <summary>The direct sub-expressions.</summary>
    internal abstract IReadOnlyList<TypeExpr> Children { get; }

    /// <summary>The expression with every type parameter of <paramref name="bindings"/> replaced by its argument.</summary>
    internal abstract TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings);

    /// <summary>
    /// How deep the expression nests (OT-CAT-053, counted on the text): a kind and a bare name nest 0, <c>nullable</c> nests as
    /// its inner expression, and <c>list</c>, <c>map</c> and a closed generic nest 1 more than the deepest argument.
    /// </summary>
    internal abstract int Depth { get; }

    /// <summary>The number of nodes of the tree.</summary>
    internal int Size => 1 + Children.Sum(c => c.Size);

    /// <summary>Every node of the tree, this one first.</summary>
    internal IEnumerable<TypeExpr> Nodes()
    {
        yield return this;
        foreach (var child in Children)
        {
            foreach (var node in child.Nodes())
            {
                yield return node;
            }
        }
    }

    /// <summary>A list, a map or <c>bytes</c>, or a nullable of one (OT-CAT-054).</summary>
    internal bool IsCollection =>
        this switch
        {
            ListExpr or MapExpr or KindExpr { Kind: "bytes" } => true,
            NullableExpr nullable => nullable.Inner.IsCollection,
            _ => false,
        };

    private protected abstract string Render();

    public override string ToString() => Text;
}

/// <summary>One of the 27 kinds of the slot table.</summary>
internal sealed class KindExpr(string kind) : TypeExpr
{
    internal string Kind { get; } = kind;

    internal override IReadOnlyList<TypeExpr> Children => [];

    internal override int Depth => 0;

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) => this;

    private protected override string Render() => Kind;
}

/// <summary>The name of a declared type or of a type parameter, with the arguments of a closed generic.</summary>
internal sealed class NamedExpr(string name, IReadOnlyList<TypeExpr> arguments) : TypeExpr
{
    internal string Name { get; } = name;

    internal IReadOnlyList<TypeExpr> Arguments { get; } = arguments;

    internal override IReadOnlyList<TypeExpr> Children => Arguments;

    internal override int Depth => Arguments.Count == 0 ? 0 : 1 + Arguments.Max(a => a.Depth);

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) =>
        Arguments.Count == 0 && bindings.TryGetValue(Name, out var bound) ? bound
        : Arguments.Count == 0 ? this
        : new NamedExpr(Name, [.. Arguments.Select(a => a.Substitute(bindings))]);

    private protected override string Render() =>
        Arguments.Count == 0
            ? Name
            : Name + "<" + string.Join(",", Arguments.Select(a => a.Text)) + ">";
}

/// <summary><c>list&lt;T&gt;</c>.</summary>
internal sealed class ListExpr(TypeExpr item) : TypeExpr
{
    internal TypeExpr Item { get; } = item;

    internal override IReadOnlyList<TypeExpr> Children => [Item];

    internal override int Depth => 1 + Item.Depth;

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) =>
        new ListExpr(Item.Substitute(bindings));

    private protected override string Render() => "list<" + Item.Text + ">";
}

/// <summary><c>map&lt;V&gt;</c> (a string key, written by omission) or <c>map&lt;uuid,V&gt;</c>.</summary>
internal sealed class MapExpr(bool uuidKey, TypeExpr value, string? badKey = null) : TypeExpr
{
    internal bool UuidKey { get; } = uuidKey;

    /// <summary>
    /// The key as C# writes it when it is neither <c>string</c> nor <c>System.Guid</c>, a type parameter included: the format
    /// has no text for such a map (OT-CAT-051), so the rules refuse it. <see langword="null"/> for a valid key.
    /// </summary>
    internal string? BadKey { get; } = badKey;

    internal TypeExpr Value { get; } = value;

    internal override IReadOnlyList<TypeExpr> Children => [Value];

    internal override int Depth => 1 + Value.Depth;

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) =>
        new MapExpr(UuidKey, Value.Substitute(bindings), BadKey);

    private protected override string Render() =>
        (
            BadKey is not null ? "map<" + BadKey + ","
            : UuidKey ? "map<uuid,"
            : "map<"
        )
        + Value.Text
        + ">";
}

/// <summary>A type that has no type expression (an array of anything but <c>byte</c>, a pointer, <c>dynamic</c>): the rules refuse it, so no expression is ever missing.</summary>
internal sealed class InvalidExpr(string display) : TypeExpr
{
    internal override IReadOnlyList<TypeExpr> Children => [];

    internal override int Depth => 0;

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) => this;

    private protected override string Render() => display;
}

/// <summary><c>nullable&lt;T&gt;</c>.</summary>
internal sealed class NullableExpr(TypeExpr inner) : TypeExpr
{
    internal TypeExpr Inner { get; } = inner;

    internal override IReadOnlyList<TypeExpr> Children => [Inner];

    internal override int Depth => Inner.Depth;

    internal override TypeExpr Substitute(IReadOnlyDictionary<string, TypeExpr> bindings) =>
        new NullableExpr(Inner.Substitute(bindings));

    private protected override string Render() => "nullable<" + Inner.Text + ">";
}

/// <summary>Builds the type expression of a C# type that the walk has already accepted (or that a closure of a template makes valid).</summary>
internal static class TypeExpressions
{
    /// <summary>The expression of <paramref name="type"/>; a type parameter is a name with no arguments.</summary>
    internal static TypeExpr From(ITypeSymbol type)
    {
        if (
            type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
        )
        {
            return new NullableExpr(From(nullable.TypeArguments[0]));
        }

        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            var inner = From(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
            return inner is KindExpr { Kind: "json" } ? inner : new NullableExpr(inner);
        }

        switch (type)
        {
            case ITypeParameterSymbol parameter:
                TypeExpr bare = new NamedExpr(parameter.Name, []);
                return parameter.NullableAnnotation == NullableAnnotation.Annotated
                    ? new NullableExpr(bare)
                    : bare;
            case IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }:
                return new KindExpr("bytes");
            case INamedTypeSymbol named:
                return FromNamed(named);
            default:
                return new InvalidExpr(type.ToDisplayString());
        }
    }

    private static TypeExpr FromNamed(INamedTypeSymbol type)
    {
        if (TypeWalker.ScalarKind(type) is { } kind)
        {
            return new KindExpr(kind.SlotName());
        }

        switch (TypeWalker.QualifiedMetadataName(type))
        {
            case "System.Collections.Generic.IReadOnlyList`1":
            case "System.Collections.Generic.IReadOnlyCollection`1":
                return new ListExpr(From(type.TypeArguments[0]));
            case "System.Collections.Generic.IReadOnlyDictionary`2":
                var key = type.TypeArguments[0];
                var isString =
                    key.SpecialType == SpecialType.System_String
                    && key.NullableAnnotation != NullableAnnotation.Annotated;
                var isUuid =
                    key is INamedTypeSymbol named
                    && TypeWalker.QualifiedMetadataName(named) == "System.Guid";
                return new MapExpr(
                    isUuid,
                    From(type.TypeArguments[1]),
                    isString || isUuid ? null : key.ToDisplayString()
                );
            default:
                return new NamedExpr(QualifiedName(type), [.. type.TypeArguments.Select(From)]);
        }
    }

    /// <summary>
    /// The qualified name of a declared type (OT-CAT-097): its C# namespace (built from unescaped segment names), a dot and
    /// its name; the bare name in the global namespace.
    /// </summary>
    internal static string QualifiedName(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        if (definition.ContainingNamespace is not { IsGlobalNamespace: false } containing)
        {
            return definition.Name;
        }

        var segments = new Stack<string>();
        for (var ns = containing; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            segments.Push(ns.Name);
        }

        return string.Join(".", segments) + "." + definition.Name;
    }

    /// <summary>Whether a type parameter of <paramref name="parameters"/> occurs in <paramref name="expression"/>.</summary>
    internal static bool HasParameter(TypeExpr expression, List<string> parameters) =>
        expression
            .Nodes()
            .Any(n =>
                n is NamedExpr { Arguments.Count: 0 } named && parameters.Contains(named.Name)
            );
}
