// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenTransport.OpenApi;

/// <summary>A parsed type expression (<c>catalog.md</c> section 5).</summary>
internal abstract record TypeExpr
{
    /// <summary>The canonical text of the expression.</summary>
    public abstract string Text { get; }
}

internal sealed record KindExpr(string Kind) : TypeExpr
{
    public override string Text => Kind;
}

internal sealed record ListExpr(TypeExpr Item) : TypeExpr
{
    public override string Text => "list<" + Item.Text + ">";
}

internal sealed record MapExpr(bool UuidKeys, TypeExpr Value) : TypeExpr
{
    public override string Text =>
        UuidKeys ? "map<uuid," + Value.Text + ">" : "map<" + Value.Text + ">";
}

internal sealed record NullableExpr(TypeExpr Inner) : TypeExpr
{
    public override string Text => "nullable<" + Inner.Text + ">";
}

internal sealed record NamedExpr(string Name, IReadOnlyList<TypeExpr> Args) : TypeExpr
{
    public override string Text =>
        Args.Count == 0 ? Name : Name + "<" + string.Join(",", Args.Select(a => a.Text)) + ">";
}

/// <summary>The grammar of <c>catalog.md</c> section 5, for a catalog that already passed CatalogCheck.</summary>
internal static class TypeExpressions
{
    public static TypeExpr Parse(string text, bool namespaced = false)
    {
        var parser = new Parser(text, namespaced);
        var expression = parser.ParseExpression();
        if (parser.TooDeep)
        {
            throw new OpenApiException(
                "invalid-catalog",
                "type-nesting-too-deep: the type expression nests more than "
                    + Parser.MaxDepth.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " syntactic levels (OT-CAT-022)"
            );
        }

        if (expression is null || parser.Position != text.Length)
        {
            throw new OpenApiException(
                "invalid-catalog",
                "invalid-type-expression: '" + text + "'"
            );
        }

        return expression;
    }

    private static bool IsValidNameToken(string name, bool namespaced)
    {
        if (!namespaced)
        {
            return true;
        }

        if (!name.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var segment in name.Split('.'))
        {
            if (segment.Length == 0 || !char.IsAsciiLetterUpper(segment[0]))
            {
                return false;
            }

            for (var i = 1; i < segment.Length; i++)
            {
                if (!char.IsAsciiLetterOrDigit(segment[i]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The nesting of an expression, counted on its text (OT-CAT-053): a kind and a bare name nest 0 levels, a
    /// <c>nullable</c> nests as what it wraps, and a list, a map and a closed generic one level more than the deepest of
    /// their arguments.
    /// </summary>
    public static int Depth(TypeExpr expression) =>
        expression switch
        {
            NullableExpr nullable => Depth(nullable.Inner),
            ListExpr list => 1 + Depth(list.Item),
            MapExpr map => 1 + Depth(map.Value),
            NamedExpr { Args.Count: > 0 } named => 1 + named.Args.Max(Depth),
            _ => 0,
        };

    /// <summary>
    /// The parts of an expression (a kind, a name, a container, a generic each count one), counted as the text has them,
    /// so an argument used twice counts twice. The walk stops once the count passes <paramref name="limit"/>.
    /// </summary>
    public static int Parts(TypeExpr expression, int limit)
    {
        var count = 0;
        var pending = new Stack<TypeExpr>();
        pending.Push(expression);
        while (pending.Count > 0 && count <= limit)
        {
            count++;
            switch (pending.Pop())
            {
                case NullableExpr nullable:
                    pending.Push(nullable.Inner);
                    break;
                case ListExpr list:
                    pending.Push(list.Item);
                    break;
                case MapExpr map:
                    pending.Push(map.Value);
                    break;
                case NamedExpr named:
                    foreach (var argument in named.Args)
                    {
                        pending.Push(argument);
                    }

                    break;
                default:
                    break;
            }
        }

        return count;
    }

    /// <summary>
    /// The length of <see cref="TypeExpr.Text"/> of an expression, counted by walking it: the text itself is not built. The
    /// walk visits the same nodes as <see cref="Parts"/> and adds the characters each node writes around its children. It
    /// stops once the length passes <paramref name="limit"/>, so the caller refuses a text too long for its budget before
    /// the walk goes further. Names are ASCII, so a character is a byte.
    /// </summary>
    public static long TextLength(TypeExpr expression, long limit)
    {
        long length = 0;
        var pending = new Stack<TypeExpr>();
        pending.Push(expression);
        while (pending.Count > 0 && length <= limit)
        {
            switch (pending.Pop())
            {
                case KindExpr kind:
                    length += kind.Kind.Length;
                    break;
                case NamedExpr { Args.Count: 0 } bare:
                    length += bare.Name.Length;
                    break;
                case NamedExpr named:
                    // The name, '<', '>' and a comma between each two arguments.
                    length += named.Name.Length + 2 + named.Args.Count - 1;
                    foreach (var argument in named.Args)
                    {
                        pending.Push(argument);
                    }

                    break;
                case ListExpr list:
                    length += "list<>".Length;
                    pending.Push(list.Item);
                    break;
                case MapExpr { UuidKeys: true } uuidMap:
                    length += "map<uuid,>".Length;
                    pending.Push(uuidMap.Value);
                    break;
                case MapExpr map:
                    length += "map<>".Length;
                    pending.Push(map.Value);
                    break;
                case NullableExpr nullable:
                    length += "nullable<>".Length;
                    pending.Push(nullable.Inner);
                    break;
            }
        }

        return length;
    }

    public static TypeExpr Substitute(
        TypeExpr expression,
        IReadOnlyDictionary<string, TypeExpr> map
    ) =>
        expression switch
        {
            NamedExpr { Args.Count: 0 } named when map.TryGetValue(named.Name, out var bound) =>
                bound,
            NamedExpr named => new NamedExpr(
                named.Name,
                [.. named.Args.Select(a => Substitute(a, map))]
            ),
            ListExpr list => new ListExpr(Substitute(list.Item, map)),
            MapExpr mapExpr => new MapExpr(mapExpr.UuidKeys, Substitute(mapExpr.Value, map)),
            NullableExpr nullable => new NullableExpr(Substitute(nullable.Inner, map)),
            _ => expression,
        };

    private sealed class Parser(string text, bool namespaced)
    {
        public int Position { get; private set; }

        // The guard of OT-CAT-022: more than 130 syntactic levels (a constructor or the kind or bare name at the end of a
        // path, counted along the deepest path; the most a valid expression has) is refused before it is built. It is not
        // the rule of OT-CAT-053 (that one counts levels, see Depth).
        internal const int MaxDepth = 130;

        private int _depth;

        public bool TooDeep { get; private set; }

        public TypeExpr? ParseExpression()
        {
            if (++_depth > MaxDepth)
            {
                TooDeep = true;
                return null;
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
                && (
                    char.IsAsciiLetterOrDigit(text[Position])
                    || (namespaced && text[Position] == '.')
                )
            )
            {
                Position++;
            }

            var name = text[start..Position];
            if (name.Length == 0 || !IsValidNameToken(name, namespaced))
            {
                return null;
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
                    return null;
                }

                Position++;
            }

            return Build(name, arguments);
        }

        private static TypeExpr? Build(string name, List<TypeExpr> arguments)
        {
            switch (name)
            {
                case "list":
                    return arguments.Count == 1 ? new ListExpr(arguments[0]) : null;
                case "nullable":
                    return arguments.Count == 1 ? new NullableExpr(arguments[0]) : null;
                case "map":
                    return arguments.Count == 1 ? new MapExpr(false, arguments[0])
                        : arguments.Count == 2 && arguments[0] is KindExpr { Kind: "uuid" }
                            ? new MapExpr(true, arguments[1])
                        : null;
                default:
                    break;
            }

            return SlotSchemas.IsLeaf(name)
                ? arguments.Count == 0
                    ? new KindExpr(name)
                    : null
                : new NamedExpr(name, arguments);
        }
    }
}

/// <summary>
/// The structural equality of type expressions: a closed use is found by its structure, never by its text. The text of a
/// closing can be millions of characters long (a thousand arguments, each a name of four thousand), and building it for
/// every reach would allocate it again and again. The walk is an explicit stack, so the depth of an expression costs no stack.
/// </summary>
internal sealed class StructuralComparer : IEqualityComparer<TypeExpr>
{
    /// <summary>The one instance.</summary>
    public static readonly StructuralComparer Instance = new();

    /// <inheritdoc/>
    public bool Equals(TypeExpr? x, TypeExpr? y)
    {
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
                case (NamedExpr na, NamedExpr nb)
                    when string.Equals(na.Name, nb.Name, StringComparison.Ordinal)
                        && na.Args.Count == nb.Args.Count:
                    for (var i = 0; i < na.Args.Count; i++)
                    {
                        pending.Push((na.Args[i], nb.Args[i]));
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
        var pending = new Stack<TypeExpr>();
        pending.Push(obj);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case KindExpr kind:
                    hash.Add(1);
                    hash.Add(kind.Kind, StringComparer.Ordinal);
                    break;
                case ListExpr list:
                    hash.Add(2);
                    pending.Push(list.Item);
                    break;
                case NullableExpr nullable:
                    hash.Add(3);
                    pending.Push(nullable.Inner);
                    break;
                case MapExpr map:
                    hash.Add(map.UuidKeys ? 5 : 4);
                    pending.Push(map.Value);
                    break;
                case NamedExpr named:
                    hash.Add(6);
                    hash.Add(named.Name, StringComparer.Ordinal);
                    hash.Add(named.Args.Count);
                    foreach (var argument in named.Args)
                    {
                        pending.Push(argument);
                    }

                    break;
            }
        }

        return hash.ToHashCode();
    }
}
