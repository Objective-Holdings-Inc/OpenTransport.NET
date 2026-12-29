// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using StjNode = System.Text.Json.Nodes.JsonNode;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// Compares two catalogs as documents: the properties of an object in name order, the members of a type by position, the
/// cases by tag and the types by name, so the order a producer chose never matters (the format lets it choose), and nothing else does.
/// </summary>
internal static class CatalogCompare
{
    /// <summary>The canonical text of a catalog; <paramref name="withoutText"/> drops <c>description</c>, <c>obsolete</c> and <c>$schema</c>, and <paramref name="withoutServices"/> drops <c>services</c>.</summary>
    internal static string Canonical(string catalog, bool withoutText, bool withoutServices)
    {
        var root = StjNode.Parse(
            catalog,
            documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
            }
        )!;
        var document = (JsonObject)root;
        if (withoutServices)
        {
            document.Remove("services");
        }

        return Order(document, withoutText)!.ToJsonString();
    }

    /// <summary>The first difference of two canonical texts as a short message, or <see langword="null"/> when they are equal.</summary>
    internal static string? Difference(string expected, string actual)
    {
        if (expected == actual)
        {
            return null;
        }

        var left = (JsonObject)StjNode.Parse(expected)!;
        var right = (JsonObject)StjNode.Parse(actual)!;
        var differences = new List<string>();
        foreach (
            var key in left.Select(p => p.Key)
                .Union(right.Select(p => p.Key))
                .Order(StringComparer.Ordinal)
        )
        {
            if (key == "types")
            {
                var leftTypes = left[key]!
                    .AsArray()
                    .ToDictionary(t => (string)t!["name"]!, t => t!.ToJsonString());
                var rightTypes = right[key]!
                    .AsArray()
                    .ToDictionary(t => (string)t!["name"]!, t => t!.ToJsonString());
                foreach (
                    var name in leftTypes.Keys.Union(rightTypes.Keys).Order(StringComparer.Ordinal)
                )
                {
                    leftTypes.TryGetValue(name, out var l);
                    rightTypes.TryGetValue(name, out var r);
                    if (l != r)
                    {
                        differences.Add(
                            $"type {name}:\n  expected {l ?? "(none)"}\n  actual   {r ?? "(none)"}"
                        );
                    }
                }
            }
            else if (left[key]?.ToJsonString() != right[key]?.ToJsonString())
            {
                differences.Add(
                    $"{key}:\n  expected {left[key]?.ToJsonString() ?? "(none)"}\n  actual   {right[key]?.ToJsonString() ?? "(none)"}"
                );
            }
        }

        return string.Join("\n", differences);
    }

    private static StjNode? Order(StjNode? node, bool withoutText)
    {
        switch (node)
        {
            case JsonObject @object:
                var ordered = new JsonObject();
                foreach (
                    var property in @object
                        .Where(p =>
                            !withoutText || p.Key is not ("description" or "obsolete" or "$schema")
                        )
                        .OrderBy(p => p.Key, StringComparer.Ordinal)
                        .ToList()
                )
                {
                    ordered.Add(property.Key, Order(property.Value, withoutText));
                }

                return ordered;
            case JsonArray array:
                // objects (types, members, cases) are sorted; text (parameters, closedUses) keeps the order the catalog gave it
                var items = array.Select(i => Order(i, withoutText)).ToList();
                return new JsonArray([
                    .. items.All(i => i is JsonObject)
                        ? items.OrderBy(Key, StringComparer.Ordinal).ToList()
                        : items,
                ]);
            case null:
                return null;
            default:
                return node.DeepClone();
        }
    }

    /// <summary>The sort key of an array item: an object is sorted by its name, position or tag, anything else keeps its text.</summary>
    private static string Key(StjNode? item) =>
        item is JsonObject @object
            ? @object["position"] is { } position
                ? ((int)position).ToString("D10", System.Globalization.CultureInfo.InvariantCulture)
                : @object["tag"] is { } tag
                    ? ((int)tag).ToString("D10", System.Globalization.CultureInfo.InvariantCulture)
                    : @object["name"]?.ToString() ?? item.ToJsonString()
            : item?.ToJsonString() ?? string.Empty;
}
