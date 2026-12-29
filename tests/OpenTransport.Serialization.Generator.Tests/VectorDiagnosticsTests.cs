// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// The 30 cases of <c>vectors/generator-diagnostics.json</c>, run twice. Every case runs through
/// <see cref="MemberOrdering"/>, the function the walk itself calls, on the catalog as the file gives it. Every case
/// whose names a C# contract can spell also runs through the Roslyn generator driver, as C# source built from the
/// catalog; a wire name is the C# name with its first character lowered, so a name such as <c>1a</c>, the empty case
/// id and an upper-case first letter have no C# spelling and are catalog-only.
/// </summary>
internal sealed class VectorDiagnosticsTests
{
    private static readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal)
    {
        ["duplicate-order"] = "OTS0016",
        ["negative-order"] = "OTS0017",
        ["duplicate-member-name"] = "OTS0018",
        ["invalid-member-name"] = "OTS0019",
        ["invalid-case-id"] = "OTS0020",
        ["invalid-map-key"] = "OTS0026",
    };

    private static readonly Dictionary<string, OrderingFault> _faults = new(StringComparer.Ordinal)
    {
        ["duplicate-order"] = OrderingFault.DuplicateOrder,
        ["negative-order"] = OrderingFault.NegativeOrder,
        ["duplicate-member-name"] = OrderingFault.DuplicateMemberName,
        ["invalid-member-name"] = OrderingFault.InvalidMemberName,
        ["invalid-case-id"] = OrderingFault.InvalidCaseId,
    };

    [Test]
    public void TheCatalogFunctionAnswersEveryCase()
    {
        using var document = Load();
        var failures = new List<string>();
        var count = 0;
        foreach (var e in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            count++;
            var id = e.GetProperty("id").GetString()!;
            if (
                e.TryGetProperty("diagnostic", out var kind)
                && kind.GetString() == "invalid-map-key"
            )
            {
                // judged on a type expression, not on names: the Roslyn walk runs these
                continue;
            }

            var types = Types(e);
            var problems = new List<OrderingProblem>();
            var positionsDisagree = false;
            List<string>? rankedNames = null;
            var positionsOf = e.TryGetProperty("positionsOf", out var of) ? of.GetString() : null;
            foreach (var type in types.Where(t => !t.IsUnion))
            {
                var chain = Chain(type, types);
                var members = chain
                    .SelectMany(
                        (level, depth) => level.Members.Select(m => (Level: depth, Member: m))
                    )
                    .ToList();
                var result = MemberOrdering.Rank([
                    .. members.Select(m => new DeclaredMember(
                        m.Member.Name,
                        m.Level,
                        m.Member.Order
                    )),
                ]);
                problems.AddRange(result.Problems);
                if (type.Name == positionsOf)
                {
                    rankedNames = [.. result.Sequence.Select(i => members[i].Member.Name)];
                }

                if (members.All(m => m.Member.Position is not null))
                {
                    var stated = members.Select(m => m.Member.Position!.Value).ToList();
                    positionsDisagree |= !MemberOrdering.PositionsAgree(result, stated);
                }
            }

            foreach (var union in types.Where(t => t.IsUnion))
            {
                problems.AddRange(MemberOrdering.CheckCaseIds([.. union.Cases.Select(c => c.Id)]));
            }

            if (
                e.TryGetProperty("diagnostic", out var positionFault)
                && positionFault.GetString() == "invalid-position"
            )
            {
                // a catalog diagnostic: a generator computes every position, a catalog reader checks the stated ones
                if (!positionsDisagree || problems.Count > 0)
                {
                    failures.Add(
                        $"{id}: the stated positions must differ from the ranks and nothing else be wrong"
                    );
                }

                continue;
            }

            if (e.GetProperty("expect").GetString() == "refuse")
            {
                var expected = _faults[e.GetProperty("diagnostic").GetString()!];
                if (problems.Count == 0 || problems[0].Fault != expected)
                {
                    failures.Add(
                        $"{id}: expected {expected}, got {string.Join(", ", problems.Select(p => p.Fault))}"
                    );
                }
            }
            else
            {
                if (problems.Count > 0 || positionsDisagree)
                {
                    failures.Add(
                        $"{id}: expected to accept, got {string.Join(", ", problems.Select(p => p.Fault))}"
                    );
                }

                var wanted = e.GetProperty("positions")
                    .EnumerateArray()
                    .Select(p => p.GetString()!)
                    .ToList();
                if (rankedNames is null || !rankedNames.SequenceEqual(wanted))
                {
                    failures.Add(
                        $"{id}: positions {string.Join(",", rankedNames ?? [])}, expected {string.Join(",", wanted)}"
                    );
                }
            }
        }

        Expect.That(count == 34, $"generator-diagnostics.json holds {count} cases, expected 34");
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>The refusals whose refused member is a type parameter used as a map key: the generator sees no open generic.</summary>
    private static readonly HashSet<string> OpenGenericRefusals = new(StringComparer.Ordinal)
    {
        "invalid-map-key.type-parameter",
        "invalid-map-key.type-parameter-closed-with-uuid",
    };

    [Test]
    public void TheRoslynGeneratorAnswersEveryCaseACSharpContractCanSpell()
    {
        using var document = Load();
        var failures = new List<string>();
        var ran = 0;
        var catalogOnly = new List<string>();
        foreach (var e in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var id = e.GetProperty("id").GetString()!;
            var types = Types(e);
            var source = Translate(types, out var spellable);
            // The generator computes every position, so a C# contract cannot state a wrong one: catalog-only. It sees closed
            // generics only, so the refusal of a member of an open generic (a type parameter as a map key) is the catalog's:
            // catalog-only too, and only for the cases that say so.
            if (
                !spellable
                || e.TryGetProperty("diagnostic", out var fault)
                    && fault.GetString() == "invalid-position"
                || OpenGenericRefusals.Contains(id)
            )
            {
                catalogOnly.Add(id);
                continue;
            }

            ran++;
            var run = Harness.Generate(source);
            if (e.GetProperty("expect").GetString() == "refuse")
            {
                var expected = _ids[e.GetProperty("diagnostic").GetString()!];
                if (!run.OtsIds.Contains(expected))
                {
                    failures.Add(
                        $"{id}: expected {expected}, got {string.Join(", ", run.OtsIds)}\n{source}"
                    );
                }

                var message =
                    run.GeneratorDiagnostics.FirstOrDefault(d => d.Id == expected)
                        ?.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
                    ?? string.Empty;
                if (
                    message.Length > 0
                    && !message.StartsWith(
                        e.GetProperty("diagnostic").GetString()! + ":",
                        StringComparison.Ordinal
                    )
                )
                {
                    failures.Add($"{id}: the message does not start with the code name: {message}");
                }

                continue;
            }

            if (run.OtsIds.Count > 0)
            {
                failures.Add(
                    $"{id}: expected to accept, got {string.Join(", ", run.OtsIds)}: {string.Join(" | ", run.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}\n{source}"
                );
                continue;
            }

            var result = Walk(source);
            var of = e.GetProperty("positionsOf").GetString()!;
            var node = result.Roots.FirstOrDefault(r => r.Root.Name == of)?.Node;
            if (node is null)
            {
                failures.Add(
                    $"{id}: no walk for {of}: {string.Join("; ", result.Diagnostics.Select(d => d.ToString()))}"
                );
                continue;
            }

            var names = node.Contract!.Members.Select(m => m.WireName).ToList();
            var wanted = e.GetProperty("positions")
                .EnumerateArray()
                .Select(p => p.GetString()!)
                .ToList();
            if (!names.SequenceEqual(wanted))
            {
                failures.Add(
                    $"{id}: the walk gave {string.Join(",", names)}, expected {string.Join(",", wanted)}"
                );
            }

            for (var position = 0; position < node.Contract!.Members.Count; position++)
            {
                if (node.Contract.Members[position].Position != position)
                {
                    failures.Add(
                        $"{id}: member {names[position]} has position {node.Contract.Members[position].Position}"
                    );
                }
            }
        }

        Console.WriteLine(
            $"generator-diagnostics.json: {ran} cases through the Roslyn driver, {catalogOnly.Count} catalog-only ({string.Join(", ", catalogOnly)})"
        );
        Expect.That(ran >= 22, $"only {ran} cases ran through the Roslyn generator");
        Expect.That(
            document
                .RootElement.GetProperty("cases")
                .EnumerateArray()
                .Count(c =>
                    c.TryGetProperty("diagnostic", out var d) && d.GetString() == "invalid-map-key"
                ) == 11
                && catalogOnly
                    .Where(id => id.StartsWith("invalid-map-key", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal)
                    .SequenceEqual(OpenGenericRefusals.Order(StringComparer.Ordinal)),
            "every invalid-map-key case runs through the generator but the two whose refused member is in an open generic"
        );
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void ThePositionsOfACatalogAreCheckedAgainstTheRanks()
    {
        var ranked = MemberOrdering.Rank([
            new DeclaredMember("a", 0, null),
            new DeclaredMember("b", 0, null),
        ]);
        Expect.That(MemberOrdering.PositionsAgree(ranked, [0, 1]), "0, 1 are the ranks");
        Expect.That(!MemberOrdering.PositionsAgree(ranked, [1, 0]), "1, 0 are not");
        Expect.That(!MemberOrdering.PositionsAgree(ranked, [0, 2]), "a gap is not");
        Expect.That(!MemberOrdering.PositionsAgree(ranked, [0]), "a short list is not");
    }

    private static GenerationResult Walk(string source)
    {
        var compilation = Harness.Compile(Preludes(source));
        var roots = compilation
            .Assembly.GlobalNamespace.GetTypeMembers()
            .Where(t => !t.IsAbstract)
            .Cast<Microsoft.CodeAnalysis.ITypeSymbol>();
        return WireGenerator.Generate(compilation, roots);
    }

    private static string Preludes(string source) =>
        "using System; using System.Collections.Generic; using System.Runtime.Serialization; using OpenTransport.Serialization;\n"
        + source;

    private static JsonDocument Load() =>
        JsonDocument.Parse(
            File.ReadAllBytes(
                Path.Combine(SpecLocator.Find(), "vectors", "generator-diagnostics.json")
            )
        );

    private static List<CatalogTypeInfo> Types(JsonElement e) =>
        [
            .. e.GetProperty("types")
                .EnumerateArray()
                .Select(t => new CatalogTypeInfo(
                    t.GetProperty("name").GetString()!,
                    t.TryGetProperty("parent", out var p) ? p.GetString() : null,
                    t.TryGetProperty("entry", out var entry) && entry.GetString() == "union",
                    t.TryGetProperty("members", out var members)
                        ?
                        [
                            .. members
                                .EnumerateArray()
                                .Select(m => new CatalogMemberInfo(
                                    m.GetProperty("name").GetString()!,
                                    m.GetProperty("type").GetString()!,
                                    m.TryGetProperty("order", out var o) ? o.GetInt32() : null,
                                    m.TryGetProperty("position", out var pos)
                                        ? pos.GetInt32()
                                        : null
                                )),
                        ]
                        : [],
                    t.TryGetProperty("cases", out var cases)
                        ?
                        [
                            .. cases
                                .EnumerateArray()
                                .Select(c => new CatalogCaseInfo(
                                    c.GetProperty("id").GetString()!,
                                    c.GetProperty("type").GetString()!
                                )),
                        ]
                        : [],
                    t.TryGetProperty("parameters", out var parameters)
                        ? [.. parameters.EnumerateArray().Select(x => x.GetString()!)]
                        : []
                )),
        ];

    /// <summary>The levels of the chain of a type, root first.</summary>
    private static List<CatalogTypeInfo> Chain(CatalogTypeInfo type, List<CatalogTypeInfo> all)
    {
        var chain = new List<CatalogTypeInfo>();
        for (
            var current = type;
            current is not null;
            current = current.Parent is null ? null : all.First(t => t.Name == current.Parent)
        )
        {
            chain.Insert(0, current);
        }

        return chain;
    }

    /// <summary>
    /// C# source for the catalog: a contract record per object type (an abstract one when another type derives from it), a
    /// member per catalog member, a case record per union case that holds the members of the type it names.
    /// </summary>
    private static string Translate(List<CatalogTypeInfo> types, out bool spellable)
    {
        spellable = true;
        var text = new StringBuilder();
        text.AppendLine(
            "using System; using System.Collections.Generic; using System.Runtime.Serialization; using OpenTransport.Serialization;"
        );
        foreach (var type in types.Where(t => !t.IsUnion))
        {
            var isBase = types.Any(t => t.Parent == type.Name);
            text.Append("[DataContract] public ")
                .Append(isBase ? "abstract " : "sealed ")
                .Append("record ")
                .Append(type.Name);
            if (type.Parameters.Count > 0)
            {
                text.Append('<').Append(string.Join(", ", type.Parameters)).Append('>');
            }

            if (type.Parent is not null)
            {
                text.Append(" : ").Append(type.Parent);
            }

            text.AppendLine(" {");
            AppendMembers(text, type.Members, ref spellable);
            text.AppendLine("}");
        }

        foreach (var union in types.Where(t => t.IsUnion))
        {
            text.Append("[DataContract] ");
            foreach (var @case in union.Cases)
            {
                text.Append("[KnownType(typeof(")
                    .Append(CaseType(@case.Id, ref spellable))
                    .Append("))] ");
            }

            text.AppendLine("public abstract record " + union.Name + ";");
            foreach (var @case in union.Cases)
            {
                var members = types.First(t => t.Name == @case.Type).Members;
                text.Append("[DataContract] public sealed record ")
                    .Append(CaseType(@case.Id, ref spellable))
                    .Append(" : ")
                    .Append(union.Name)
                    .AppendLine(" {");
                AppendMembers(text, members, ref spellable);
                text.AppendLine("}");
            }
        }

        return text.ToString();
    }

    /// <summary>The C# type of a catalog type expression: <c>map&lt;uuid,string&gt;</c> is <c>IReadOnlyDictionary&lt;Guid, string&gt;</c>.</summary>
    private static string CSharpType(string expression)
    {
        var open = expression.IndexOf('<', StringComparison.Ordinal);
        if (open < 0)
        {
            return expression switch
            {
                "int32" => "int",
                "int64" => "long",
                "string" => "string",
                "bytes" => "byte[]",
                "json" => "JsonNode",
                "uuid" => "Guid",
                "datetime" => "DateTimeOffset",
                _ => expression,
            };
        }

        var name = expression[..open];
        var arguments = SplitArguments(expression[(open + 1)..^1]);
        return name switch
        {
            "list" => $"IReadOnlyList<{CSharpType(arguments[0])}>",
            "nullable" => CSharpType(arguments[0]) + "?",
            "map" when arguments.Count == 1 =>
                $"IReadOnlyDictionary<string, {CSharpType(arguments[0])}>",
            "map" => $"IReadOnlyDictionary<{CSharpType(arguments[0])}, {CSharpType(arguments[1])}>",
            _ => $"{name}<{string.Join(", ", arguments.Select(CSharpType))}>",
        };
    }

    private static List<string> SplitArguments(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<':
                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
                default:
                    break;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    private static string CaseType(string id, ref bool spellable)
    {
        var name = id.Length == 0 ? id : char.ToUpperInvariant(id[0]) + id[1..];
        if (
            !Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(name)
            || MemberOrdering.ToWireName(name) != id
        )
        {
            spellable = false;
        }

        return name;
    }

    private static void AppendMembers(
        StringBuilder text,
        List<CatalogMemberInfo> members,
        ref bool spellable
    )
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            var name = char.ToUpperInvariant(member.Name[0]) + member.Name[1..];
            if (!used.Add(name))
            {
                name = member.Name;
                used.Add(name);
            }

            if (
                !SyntaxFacts.IsValidIdentifier(name)
                || MemberOrdering.ToWireName(name) != member.Name
            )
            {
                spellable = false;
            }

            text.Append("    [DataMember")
                .Append(member.Order is { } order ? $"(Order = {order})" : string.Empty)
                .Append("] public required ")
                .Append(CSharpType(member.Type))
                .Append(' ')
                .Append(name)
                .AppendLine(" { get; init; }");
        }
    }

    private sealed record CatalogMemberInfo(string Name, string Type, int? Order, int? Position);

    private sealed record CatalogCaseInfo(string Id, string Type);

    private sealed record CatalogTypeInfo(
        string Name,
        string? Parent,
        bool IsUnion,
        List<CatalogMemberInfo> Members,
        List<CatalogCaseInfo> Cases,
        List<string> Parameters
    );
}
