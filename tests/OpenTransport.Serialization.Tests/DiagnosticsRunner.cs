// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// Runs <c>vectors/generator-diagnostics.json</c>, the cases of what a generator refuses when it builds a catalog
/// (OT-WIRE-523, OT-WIRE-524, OT-WIRE-527, OT-WIRE-514, a union case id included), through <see cref="MemberOrder.Diagnose"/>. These are not wire refusals:
/// each case lists contract types and either the one diagnostic the generator gives or the positions it accepts.
/// </summary>
internal static class DiagnosticsRunner
{
    /// <summary>Runs every case; returns the number of cases and the failures.</summary>
    internal static (int Total, List<string> Failures) Run(string specFolder)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(specFolder, "vectors", "generator-diagnostics.json"))
        );
        var failures = new List<string>();
        var total = 0;
        foreach (var e in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            total++;
            var id = e.GetProperty("id").GetString()!;
            var declared = e.GetProperty("types").EnumerateArray().ToList();
            var types = declared.Where(t => !IsUnion(t)).Select(ReadType).ToList();
            var unions = declared.Where(IsUnion).Select(ReadUnion).ToList();
            var diagnostic = MemberOrder.Diagnose(types, unions);
            if (e.GetProperty("expect").GetString() == "refuse")
            {
                var expected = e.GetProperty("diagnostic").GetString();
                if (diagnostic != expected)
                {
                    failures.Add(
                        $"{id}: the generator said {diagnostic ?? "nothing"}, expected {expected}"
                    );
                }

                continue;
            }

            if (diagnostic is not null)
            {
                failures.Add($"{id}: the generator refused with {diagnostic}, expected to accept");
                continue;
            }

            var of = e.GetProperty("positionsOf").GetString();
            var ranked = MemberOrder
                .Rank(MemberOrder.ChainOf(types.Single(t => t.Type == of), types))
                .Select(m => m.Name);
            var expectedPositions = e.GetProperty("positions")
                .EnumerateArray()
                .Select(p => p.GetString()!);
            if (!ranked.SequenceEqual(expectedPositions))
            {
                failures.Add(
                    $"{id}: the positions are {string.Join(",", ranked)}, expected {string.Join(",", expectedPositions)}"
                );
            }
        }

        return (total, failures);
    }

    private static bool IsUnion(JsonElement type) => type.TryGetProperty("entry", out _);

    private static DeclaredUnion ReadUnion(JsonElement type) =>
        new(
            type.GetProperty("name").GetString()!,
            [
                .. type.GetProperty("cases")
                    .EnumerateArray()
                    .Select(c => c.GetProperty("id").GetString()!),
            ]
        );

    private static DeclaredLevel ReadType(JsonElement type) =>
        new(
            type.GetProperty("name").GetString()!,
            type.TryGetProperty("parent", out var parent) ? parent.GetString() : null,
            [
                .. type.GetProperty("members")
                    .EnumerateArray()
                    .Select(m => new DeclaredMember(
                        m.GetProperty("name").GetString()!,
                        m.TryGetProperty("order", out var order) ? order.GetInt32() : null,
                        m.TryGetProperty("position", out var position) ? position.GetInt32() : null,
                        m.GetProperty("type").GetString()
                    )),
            ]
        );
}
