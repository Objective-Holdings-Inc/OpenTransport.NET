// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <c>closedUses</c> (OT-CAT-004) lists the closed generic uses that no member names. The serialization generator finds the
/// closed uses of the members by itself, so the generator gives it the listed ones as roots; without them no codec of a closed
/// use that only a caller names would exist.
/// </summary>
internal sealed class ClosedUseTests
{
    private static string Catalog(string closedUses) =>
        $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Page", "entry": "object", "parameters": ["T"], "members": [ { "name": "items", "type": "list<T>", "position": 0 } ] },
                { "name": "Pair", "entry": "object", "parameters": ["K", "V"], "members": [ { "name": "first", "type": "K", "position": 0 }, { "name": "second", "type": "V", "position": 1 } ] },
                { "name": "Outer", "entry": "object", "parameters": ["T"], "members": [ { "name": "page", "type": "Page<T>", "position": 0 } ] },
                { "name": "Use", "entry": "object", "members": [ { "name": "named", "type": "Page<int32>", "position": 0 } ] } ],
              "services": []{{closedUses}} }
            """;

    private static string[] Codecs(string closedUses) =>
        [
            .. S2Compiler
                .CodecFiles(Workspace.Generate(Encoding.UTF8.GetBytes(Catalog(closedUses))))
                .Select(n => n[..^"Codec.g.cs".Length]),
        ];

    [Test]
    public void AClosedUseThatNoMemberNamesGetsACodecOnlyBecauseTheCatalogListsIt()
    {
        var without = Codecs(string.Empty);
        Expect.That(without.SequenceEqual(["PageOfInt32", "Use"]), string.Join(",", without));

        var listed = Codecs(""", "closedUses": [ "Outer<string>", "Pair<string,uuid>" ]""");
        Expect.That(
            listed.Contains("OuterOfString") && listed.Contains("PageOfString"),
            "the use and the use closing it leads to: " + string.Join(",", listed)
        );
        Expect.That(
            listed.Any(n => n.StartsWith("PairOf", StringComparison.Ordinal)),
            "a use with two arguments: " + string.Join(",", listed)
        );
        Expect.That(listed.Contains("PageOfInt32") && listed.Contains("Use"), "the others stay");
    }

    [Test]
    public void TheRootsAreOneInternalTypeWithTheClosedUsesAsParameters()
    {
        var files = Workspace.Generate(
            Encoding.UTF8.GetBytes(
                Catalog(""", "closedUses": [ "Outer<string>", "Pair<string,uuid>" ]""")
            )
        );
        var roots = files.Single(f => f.Name == "ClosedUseRoots.g.cs").Text;
        Expect.That(
            roots.Contains("internal abstract class ClosedUseRoots", StringComparison.Ordinal),
            roots
        );
        Expect.That(
            roots.Contains(
                "[global::OpenTransport.Serialization.Generated.WireRoots]",
                StringComparison.Ordinal
            ),
            roots
        );
        Expect.That(
            roots.Contains(
                "internal abstract void Roots(Outer<string> use0, Pair<string, global::System.Guid> use1);",
                StringComparison.Ordinal
            ),
            roots
        );
        Expect.That(
            Workspace
                .Generate(Encoding.UTF8.GetBytes(Catalog(string.Empty)))
                .All(f => f.Name != "ClosedUseRoots.g.cs"),
            "no roots without closedUses"
        );
    }

    [Test]
    [Arguments(""", "closedUses": [ "Page<int32>" ]""", "redundant-closed-use", "/closedUses/0")]
    [Arguments(
        """, "closedUses": [ "Outer<string>", "Page<string>" ]""",
        "redundant-closed-use",
        "/closedUses/1"
    )]
    [Arguments(
        """, "closedUses": [ "Pair<string,uuid>", "Outer<string>" ]""",
        "closed-use-order",
        "/closedUses"
    )]
    [Arguments(
        """, "closedUses": [ "Outer<string>", "Outer<string>" ]""",
        "duplicate-closed-use",
        "/closedUses"
    )]
    [Arguments(""", "closedUses": [ "int32" ]""", "invalid-closed-use", "/closedUses/0")]
    [Arguments(""", "closedUses": [ "Unknown<int32>" ]""", "unknown-type", "/closedUses/0")]
    [Arguments(
        """, "closedUses": [ "Page<list<int32>>" ]""",
        "generic-argument-is-collection",
        "/closedUses/0"
    )]
    [Arguments(""", "closedUses": [] """, "schema", "/closedUses")]
    public void ABadClosedUseIsRefusedWithTheCodeOfTheFormat(
        string closedUses,
        string code,
        string path
    )
    {
        var findings = Workspace.Findings(Catalog(closedUses));
        Expect.That(
            findings.Contains((code, path)),
            $"{code} at {path}: " + string.Join("; ", findings)
        );
    }
}
