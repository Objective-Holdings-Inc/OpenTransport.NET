// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// Keeps the names of the generated classes apart. A readable name (<c>PageOfInt32Codec</c>) is the same for two types that
/// differ in a way the name does not show (a record called <c>PageOfInt32</c> beside <c>Page&lt;int&gt;</c>, two closures of a
/// generic container); every type that shares its name with another gets a suffix made from a hash of its identity, which is
/// the full name with namespaces, containers, type arguments and nullable annotations. The suffix is the same on every run.
/// </summary>
internal static class NameResolver
{
    /// <summary>One class to name: the identity of its type, its readable name, and where the final name goes.</summary>
    internal sealed class Entry(string identity, string readableName, Action<string> assign)
    {
        internal string Identity { get; } = identity;

        internal string ReadableName { get; } = readableName;

        internal Action<string> Assign { get; } = assign;
    }

    /// <summary>Assigns every entry its final name; returns the names that are still not unique (none, unless two identities hash alike).</summary>
    internal static IReadOnlyList<string> Resolve(IReadOnlyList<Entry> entries)
    {
        var shared = entries
            .GroupBy(e => e.ReadableName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(e => e.Identity).Distinct(StringComparer.Ordinal).Count() > 1)
            .SelectMany(g => g)
            .ToList();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var clashes = new List<string>();
        foreach (var entry in entries)
        {
            var name = shared.Contains(entry)
                ? entry.ReadableName.Substring(0, entry.ReadableName.Length - "Codec".Length)
                    + "_"
                    + Hash(entry.Identity)
                    + "Codec"
                : entry.ReadableName;
            if (names.TryGetValue(name, out var owner) && owner != entry.Identity)
            {
                clashes.Add(name);
            }

            names[name] = entry.Identity;
            entry.Assign(name);
        }

        return clashes;
    }

    /// <summary>FNV-1a over the UTF-8 bytes of the identity, as 8 hex digits.</summary>
    private static string Hash(string identity)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(identity))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
