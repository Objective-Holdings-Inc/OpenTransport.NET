// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;

namespace OpenTransport.OpenApi;

/// <summary>
/// OpenEndpoints / OpenTransport closed-generic schema names: <c>Name_Arg_Arg</c>
/// (<c>Page_Note</c>, <c>QueryResultDto_ContactDto_ContactFields</c>).
/// </summary>
internal static class SchemaNamer
{
    public static string Of(TypeExpr expression) =>
        expression switch
        {
            KindExpr kind => kind.Kind,
            NamedExpr { Args.Count: 0 } named => named.Name,
            NamedExpr named => named.Name + "_" + string.Join("_", named.Args.Select(Of)),
            ListExpr list => "List_" + Of(list.Item),
            MapExpr { UuidKeys: true } map => "Map_uuid_" + Of(map.Value),
            MapExpr map => "Map_" + Of(map.Value),
            NullableExpr nullable => "Nullable_" + Of(nullable.Inner),
            _ => expression.Text,
        };

    public static string Pascal(string id)
    {
        var parts = id.Split('-');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            parts[i] = char.ToUpperInvariant(part[0]) + part[1..];
        }

        return string.Concat(parts);
    }
}
