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
internal sealed record NamedExpr : TypeExpr
{
    private string _name;

    /// <summary>Creates the use of <paramref name="name"/> with <paramref name="args"/>; the name is interned.</summary>
    public NamedExpr(string name, IReadOnlyList<TypeExpr> args)
    {
        _name = string.Intern(name);
        Args = args;
    }

    /// <summary>The name, interned: <see cref="StructuralComparer"/> compares and hashes names by reference.</summary>
    public string Name
    {
        get => _name;
        init => _name = string.Intern(value);
    }

    /// <summary>The type arguments of a closed generic, empty for a plain name.</summary>
    public IReadOnlyList<TypeExpr> Args { get; init; }

    /// <inheritdoc/>
    public override string Text =>
        Args.Count == 0 ? Name : Name + "<" + string.Join(",", Args.Select(a => a.Text)) + ">";
}

/// <summary>
/// The structural equality of type expressions: a closed use is kept by its structure and never by its text, which can be
/// millions of characters long when each of a thousand arguments is a name of four thousand (OT-CAT-022). The names of
/// every <see cref="NamedExpr"/> are interned, so they are compared and hashed by reference.
/// </summary>
internal sealed class StructuralComparer : IEqualityComparer<TypeExpr>
{
    /// <summary>The one instance.</summary>
    public static readonly StructuralComparer Instance = new();

    /// <inheritdoc/>
    public bool Equals(TypeExpr? x, TypeExpr? y)
    {
        // An explicit stack: the depth of an expression costs no stack.
        var pending = new Stack<(TypeExpr, TypeExpr)>();
        pending.Push((x!, y!));
        while (pending.Count > 0)
        {
            var (a, b) = pending.Pop();
            if (ReferenceEquals(a, b))
            {
                continue;
            }

            switch (a, b)
            {
                case (KindExpr ka, KindExpr kb)
                    when string.Equals(ka.Kind, kb.Kind, StringComparison.Ordinal):
                    break;
                case (ListExpr la, ListExpr lb):
                    pending.Push((la.Item, lb.Item));
                    break;
                case (NullableExpr na, NullableExpr nb):
                    pending.Push((na.Inner, nb.Inner));
                    break;
                case (MapExpr ma, MapExpr mb) when ma.UuidKeys == mb.UuidKeys:
                    pending.Push((ma.Value, mb.Value));
                    break;
                case (NamedExpr xa, NamedExpr xb)
                    when ReferenceEquals(xa.Name, xb.Name) && xa.Args.Count == xb.Args.Count:
                    for (var i = 0; i < xa.Args.Count; i++)
                    {
                        pending.Push((xa.Args[i], xb.Args[i]));
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public int GetHashCode(TypeExpr obj)
    {
        var hash = new HashCode();
        // One stack per thread, emptied after each use: a hash is asked for everywhere and never calls back.
        var pending = _hashStack ??= new Stack<TypeExpr>();
        pending.Clear();
        pending.Push(obj);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case KindExpr kind:
                    hash.Add(kind.Kind, StringComparer.Ordinal);
                    break;
                case ListExpr list:
                    hash.Add(1);
                    pending.Push(list.Item);
                    break;
                case NullableExpr nullable:
                    hash.Add(2);
                    pending.Push(nullable.Inner);
                    break;
                case MapExpr map:
                    hash.Add(map.UuidKeys ? 3 : 4);
                    pending.Push(map.Value);
                    break;
                case NamedExpr named:
                    hash.Add(
                        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(named.Name)
                    );
                    hash.Add(named.Args.Count);
                    foreach (var argument in named.Args)
                    {
                        pending.Push(argument);
                    }

                    break;
                default:
                    break;
            }
        }

        return hash.ToHashCode();
    }

    [ThreadStatic]
    private static Stack<TypeExpr>? _hashStack;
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

        private int _depth;

        /// <summary>
        /// The most syntactic levels the parser follows (OT-CAT-022, OT-CAT-053): a constructor (<c>nullable&lt;</c>,
        /// <c>list&lt;</c>, <c>map&lt;</c>, a closed generic <c>Name&lt;</c>) or the kind or bare name at the end of a path is one
        /// level, counted along the deepest path. The most a valid expression has is 130: 64 levels of a value, a
        /// <c>nullable</c> around each of them and around the innermost kind (64 lists, 65 nullables and the kind).
        /// </summary>
        private const int MAX_PARSE_DEPTH = 130;

        public TypeExpr? ParseExpression()
        {
            if (++_depth > MAX_PARSE_DEPTH)
            {
                return Fail(
                    "type-nesting-too-deep",
                    $"the type expression nests more than {MAX_PARSE_DEPTH.ToString(System.Globalization.CultureInfo.InvariantCulture)} syntactic levels, the most a valid expression has (OT-CAT-022, OT-CAT-053)"
                );
            }

            try
            {
                return ParseLevel();
            }
            finally
            {
                _depth--;
            }
        }

        private TypeExpr? ParseLevel()
        {
            var start = Position;
            while (
                Position < text.Length
                && (char.IsAsciiLetterOrDigit(text[Position]) || text[Position] == '.')
            )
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
            // A name with a dot is a qualified name of format 1.1: segments that each begin with a capital (OT-CAT-097).
            if (
                name.Contains('.', StringComparison.Ordinal)
                && name.Split('.').Any(s => s.Length == 0 || !char.IsAsciiLetterUpper(s[0]))
            )
            {
                return Fail(
                    "invalid-type-expression",
                    $"'{name}' is not segments joined by dots, each beginning with a capital letter (OT-CAT-097)"
                );
            }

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
