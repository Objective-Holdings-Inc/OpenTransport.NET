using System;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The C# type of every type expression, from the csharp column of <c>spec/slots.json</c>. Every library name is spelled
/// with <c>global::</c> so no catalog name and no namespace segment can capture it.
/// </summary>
internal static class CSharpTypes
{
    private static readonly Dictionary<string, string> _kinds = new(StringComparer.Ordinal)
    {
        ["int8"] = "sbyte",
        ["int16"] = "short",
        ["int32"] = "int",
        ["int64"] = "long",
        ["int128"] = "global::System.Int128",
        ["uint8"] = "byte",
        ["uint16"] = "ushort",
        ["uint32"] = "uint",
        ["uint64"] = "ulong",
        ["uint128"] = "global::System.UInt128",
        ["binary16"] = "global::System.Half",
        ["binary32"] = "float",
        ["binary64"] = "double",
        ["binary128"] = "global::OpenTransport.Serialization.Binary128",
        ["decimal32"] = "global::System.Numerics.Decimal32",
        ["decimal64"] = "global::System.Numerics.Decimal64",
        ["decimal128"] = "global::System.Numerics.Decimal128",
        ["boolean"] = "bool",
        ["string"] = "string",
        ["bytes"] = "byte[]",
        ["uuid"] = "global::System.Guid",
        ["uri"] = "global::System.Uri",
        ["datetime"] = "global::System.DateTimeOffset",
        ["date"] = "global::System.DateOnly",
        ["time"] = "global::System.TimeOnly",
        ["duration"] = "global::System.TimeSpan",
        ["json"] = "global::OpenTransport.Serialization.JsonNode",
    };

    /// <summary>The C# spelling of <paramref name="expression"/>.</summary>
    public static string Map(TypeExpr expression) =>
        expression switch
        {
            KindExpr kind => _kinds[kind.Kind],
            ListExpr list => $"global::System.Collections.Generic.IReadOnlyList<{Map(list.Item)}>",
            MapExpr map =>
                $"global::System.Collections.Generic.IReadOnlyDictionary<{(map.UuidKeys ? "global::System.Guid" : "string")}, {Map(map.Value)}>",
            NullableExpr nullable => Map(nullable.Inner) + "?",
            NamedExpr named when named.Args.Count == 0 => named.Name,
            NamedExpr named => $"{named.Name}<{string.Join(", ", named.Args.Select(Map))}>",
            _ => throw new ArgumentOutOfRangeException(nameof(expression)),
        };

    /// <summary>The expression without its outermost <c>nullable</c>.</summary>
    public static TypeExpr WithoutNullable(TypeExpr expression) =>
        expression is NullableExpr nullable ? nullable.Inner : expression;

    /// <summary>True when the type is a <c>uri</c>, also inside a nullable: the value is its original text, not the platform equality (OT-WIRE-420).</summary>
    public static bool IsUri(TypeExpr expression) =>
        WithoutNullable(expression) is KindExpr { Kind: "uri" };

    /// <summary>
    /// True when a record compares the type by reference although equal items should make it equal: a list, a map, or
    /// <c>bytes</c>, also inside a nullable (OT-WIRE-408).
    /// </summary>
    public static bool IsDeep(TypeExpr expression) =>
        WithoutNullable(expression) is ListExpr or MapExpr or KindExpr { Kind: "bytes" };
}
