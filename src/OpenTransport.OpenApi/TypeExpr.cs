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
    public static TypeExpr Parse(string text)
    {
        var parser = new Parser(text);
        var expression = parser.ParseExpression();
        if (expression is null || parser.Position != text.Length)
        {
            throw new OpenApiException(
                "invalid-catalog",
                "invalid-type-expression: '" + text + "'"
            );
        }

        return expression;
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

    private sealed class Parser(string text)
    {
        public int Position { get; private set; }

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
