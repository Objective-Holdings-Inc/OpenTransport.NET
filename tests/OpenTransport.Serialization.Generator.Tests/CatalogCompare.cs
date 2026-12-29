// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    /// <summary>
    /// The format 1.1 form of a format 1.0 catalog whose contract types are all in the namespace <paramref name="ns"/>:
    /// what the writer says for the C# types of that catalog (OT-CAT-097).
    /// </summary>
    internal static string InNamespace(string catalog, string ns)
    {
        var document = (JsonObject)StjNode.Parse(catalog)!;
        var types = document["types"]!.AsArray();
        var declared = types.Select(t => (string)t!["name"]!).ToHashSet(StringComparer.Ordinal);
        string Qualified(StjNode expression) =>
            Regex.Replace(
                (string)expression!,
                "[A-Za-z0-9]+",
                m => declared.Contains(m.Value) ? ns + "." + m.Value : m.Value
            );
        void Rewrite(JsonObject owner, string key)
        {
            if (owner[key] is { } value)
            {
                owner[key] = Qualified(value);
            }
        }

        void RewriteOperations(StjNode? owner)
        {
            foreach (var operation in owner?["operations"]?.AsArray() ?? [])
            {
                Rewrite(operation!.AsObject(), "request");
                Rewrite(operation.AsObject(), "response");
                foreach (var parameter in operation["parameters"]?.AsArray() ?? [])
                {
                    Rewrite(parameter!.AsObject(), "type");
                }
            }
        }

        document["format"] = "1.1";
        foreach (var type in types.Select(t => t!.AsObject()))
        {
            type["namespace"] = ns;
            Rewrite(type, "parent");
            if ((string)type["entry"]! != "enum")
            {
                foreach (var member in type["members"]?.AsArray() ?? [])
                {
                    Rewrite(member!.AsObject(), "type");
                }
            }

            foreach (var @case in type["cases"]?.AsArray() ?? [])
            {
                Rewrite(@case!.AsObject(), "type");
            }
        }

        foreach (var service in document["services"]?.AsArray() ?? [])
        {
            RewriteOperations(service);
            foreach (var hub in service!["hubs"]?.AsArray() ?? [])
            {
                RewriteOperations(hub);
                if (hub!["record"] is JsonObject record)
                {
                    Rewrite(record, "type");
                    Rewrite(record, "patch");
                }
            }
        }

        if (document["closedUses"] is JsonArray uses)
        {
            document["closedUses"] = new JsonArray([
                .. uses.Select(u => Qualified(u!))
                    .Order(StringComparer.Ordinal)
                    .Select(u => (StjNode?)JsonValue.Create(u)),
            ]);
        }

        return document.ToJsonString();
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
