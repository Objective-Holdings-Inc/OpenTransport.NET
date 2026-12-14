// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>A parsed type expression (<c>catalog.md</c> section 5).</summary>
internal abstract record TypeExpr
{
    /// <summary>The canonical text of the expression.</summary>
    public abstract string Text { get; }
}

/// <summary>One of the 27 leaf kinds, such as <c>int32</c> or <c>uuid</c>.</summary>
internal sealed record KindExpr(string Kind) : TypeExpr
{
    /// <inheritdoc/>
    public override string Text => Kind;
}

/// <summary><c>list&lt;T&gt;</c>.</summary>
internal sealed record ListExpr(TypeExpr Item) : TypeExpr
{
    /// <inheritdoc/>
    public override string Text => "list<" + Item.Text + ">";
}

/// <summary><c>map&lt;V&gt;</c> (string keys) or <c>map&lt;uuid,V&gt;</c> (<paramref name="UuidKeys"/>).</summary>
internal sealed record MapExpr(bool UuidKeys, TypeExpr Value) : TypeExpr
{
    /// <inheritdoc/>
    public override string Text =>
        UuidKeys ? "map<uuid," + Value.Text + ">" : "map<" + Value.Text + ">";
}

/// <summary><c>nullable&lt;T&gt;</c>.</summary>
internal sealed record NullableExpr(TypeExpr Inner) : TypeExpr
{
    /// <inheritdoc/>
    public override string Text => "nullable<" + Inner.Text + ">";
}

/// <summary>A declared type or a type parameter, with the arguments of a closed generic.</summary>
internal sealed record NamedExpr(string Name, IReadOnlyList<TypeExpr> Args) : TypeExpr
{
    /// <inheritdoc/>
    public override string Text =>
        Args.Count == 0 ? Name : Name + "<" + string.Join(",", Args.Select(a => a.Text)) + ">";
}

/// <summary>A fault of a type expression: the catalog code and the message.</summary>
internal sealed record ExpressionFault(string Code, string Message);

/// <summary>The grammar of <c>catalog.md</c> section 5.</summary>
internal static class TypeExpressions
{
    /// <summary>
    /// The nesting of an expression (OT-CAT-053), counted on its text: each <c>list</c>, each <c>map</c> and each closed generic
    /// adds one level to the deepest of its arguments; <c>nullable</c>, a kind and a bare name add none.
    /// </summary>
    public static int Depth(TypeExpr expression) =>
        expression switch
        {
            ListExpr list => 1 + Depth(list.Item),
            MapExpr map => 1 + Depth(map.Value),
            NullableExpr nullable => Depth(nullable.Inner),
            NamedExpr { Args.Count: > 0 } named => 1 + named.Args.Max(Depth),
            _ => 0,
        };

    /// <summary>The 27 leaf kinds of the slot table that a type expression names.</summary>
    public static readonly IReadOnlySet<string> LeafKinds = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
        "binary16",
        "binary32",
        "binary64",
        "binary128",
        "decimal32",
        "decimal64",
        "decimal128",
        "boolean",
        "string",
        "bytes",
        "uuid",
        "uri",
        "datetime",
        "date",
        "time",
        "duration",
        "json",
    };

    /// <summary>The kinds of a path parameter that need no declared type (OT-CAT-062).</summary>
    public static readonly IReadOnlySet<string> PathKinds = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
        "boolean",
        "string",
        "uuid",
        "date",
        "time",
        "datetime",
    };

    /// <summary>CLR-only and legacy kind names, each with the name that replaces it (OT-CAT-050).</summary>
    public static readonly IReadOnlyDictionary<string, string> BannedKinds = new Dictionary<
        string,
        string
    >(StringComparer.Ordinal)
    {
        ["money"] = "decimal128",
        ["decimal"] = "decimal128",
        ["Decimal"] = "decimal128",
        ["f16"] = "binary16",
        ["f32"] = "binary32",
        ["f64"] = "binary64",
        ["f128"] = "binary128",
        ["set"] = "list<T>",
        ["integer"] = "a sized integer kind such as int32",
        ["number"] = "a sized integer or binary float kind",
        ["int"] = "int32",
        ["long"] = "int64",
        ["short"] = "int16",
        ["byte"] = "uint8",
        ["bool"] = "boolean",
        ["float"] = "binary32",
        ["double"] = "binary64",
        ["char"] = "string",
        ["object"] = "json or a union",
        ["dynamic"] = "json or a union",
        ["Guid"] = "uuid",
        ["DateTime"] = "datetime",
        ["DateTimeOffset"] = "datetime",
        ["TimeSpan"] = "duration",
    };

    /// <summary>Parses <paramref name="text"/>; on a fault returns null and sets <paramref name="fault"/>.</summary>
    public static TypeExpr? TryParse(string text, out ExpressionFault? fault)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text);
        var expression = parser.ParseExpression();
        if (expression is null)
        {
            fault = parser.Fault;
            return null;
        }

        if (parser.Position != text.Length)
        {
            fault = new ExpressionFault(
                "invalid-type-expression",
                $"'{text}' has text after the type at position {parser.Position}"
            );
            return null;
        }

        fault = null;
        return expression;
    }

    private sealed class Parser(string text)
    {
        public int Position { get; private set; }

        public ExpressionFault? Fault { get; private set; }

        public TypeExpr? ParseExpression()
        {
            var start = Position;
            while (Position < text.Length && char.IsAsciiLetterOrDigit(text[Position]))
            {
                Position++;
            }

            var name = text[start..Position];
            if (name.Length == 0)
            {
                return Fail(
                    "invalid-type-expression",
                    $"'{text}' needs a name at position {start}"
                );
            }

            var arguments = new List<TypeExpr>();
            if (Position < text.Length && text[Position] == '<')
            {
                Position++;
                while (true)
                {
                    var argument = ParseExpression();
                    if (argument is null)
                    {
                        return null;
                    }

                    arguments.Add(argument);
                    if (Position < text.Length && text[Position] == ',')
                    {
                        Position++;
                        continue;
                    }

                    break;
                }

                if (Position >= text.Length || text[Position] != '>')
                {
                    return Fail(
                        "invalid-type-expression",
                        $"'{text}' has an unclosed '<' at position {Position}"
                    );
                }

                Position++;
            }

            return Build(name, arguments);
        }

        private TypeExpr? Build(string name, List<TypeExpr> arguments)
        {
            switch (name)
            {
                case "list":
                    return arguments.Count == 1
                        ? new ListExpr(arguments[0])
                        : Fail(
                            "arity-mismatch",
                            $"'list' takes one type argument, '{text}' gives {arguments.Count}"
                        );
                case "nullable":
                    return arguments.Count == 1
                        ? new NullableExpr(arguments[0])
                        : Fail(
                            "arity-mismatch",
                            $"'nullable' takes one type argument, '{text}' gives {arguments.Count}"
                        );
                case "map":
                    return BuildMap(arguments);
                default:
                    break;
            }

            if (LeafKinds.Contains(name))
            {
                return arguments.Count == 0
                    ? new KindExpr(name)
                    : Fail("arity-mismatch", $"the kind '{name}' takes no type argument");
            }

            if (BannedKinds.TryGetValue(name, out var replacement))
            {
                return Fail(
                    "banned-kind",
                    $"'{name}' is not a kind of the catalog; use {replacement}"
                );
            }

            return new NamedExpr(name, arguments);
        }

        private TypeExpr? BuildMap(List<TypeExpr> arguments)
        {
            if (arguments.Count == 1)
            {
                return new MapExpr(false, arguments[0]);
            }

            if (arguments.Count != 2)
            {
                return Fail(
                    "arity-mismatch",
                    $"'map' takes a value type, or a key kind and a value type, '{text}' gives {arguments.Count}"
                );
            }

            return arguments[0] switch
            {
                KindExpr { Kind: "uuid" } => new MapExpr(true, arguments[1]),
                KindExpr { Kind: "string" } => Fail(
                    "non-canonical-type-expression",
                    "a map with string keys is written map<V>, not map<string,V>"
                ),
                _ => Fail(
                    "invalid-map-key",
                    $"a map key is string or uuid, not '{arguments[0].Text}' (OT-WIRE-514)"
                ),
            };
        }

        private TypeExpr? Fail(string code, string message)
        {
            Fault ??= new ExpressionFault(code, message);
            return null;
        }
    }
}
