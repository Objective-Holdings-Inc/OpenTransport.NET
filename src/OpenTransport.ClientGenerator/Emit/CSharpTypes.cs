// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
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

    /// <summary>
    /// The C# spelling of <paramref name="expression"/>. A catalog type is written as <see cref="Qualify"/> says.
    /// </summary>
    public static string Map(TypeExpr expression, string? typesNamespace = null) =>
        expression switch
        {
            KindExpr kind => _kinds[kind.Kind],
            ListExpr list =>
                $"global::System.Collections.Generic.IReadOnlyList<{Map(list.Item, typesNamespace)}>",
            MapExpr map =>
                $"global::System.Collections.Generic.IReadOnlyDictionary<{(map.UuidKeys ? "global::System.Guid" : "string")}, {Map(map.Value, typesNamespace)}>",
            NullableExpr nullable => Map(nullable.Inner, typesNamespace) + "?",
            NamedExpr named when named.Args.Count == 0 => Qualify(named.Name, typesNamespace),
            NamedExpr named =>
                $"{Qualify(named.Name, typesNamespace)}<{string.Join(", ", named.Args.Select(a => Map(a, typesNamespace)))}>",
            _ => throw new ArgumentOutOfRangeException(nameof(expression)),
        };

    /// <summary>
    /// The name of a catalog type as the generated code writes it. A qualified name of format 1.1 is written
    /// <c>global::</c> qualified, always, so no namespace segment shadows it (OT-CAT-097); a name of format 1.0 is
    /// qualified when the types already exist. A type parameter is its own name.
    /// </summary>
    public static string Qualify(string name, string? typesNamespace) =>
        name.Contains('.', StringComparison.Ordinal) ? "global::" + name
        : typesNamespace is null ? name
        : $"global::{typesNamespace}.{name}";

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
