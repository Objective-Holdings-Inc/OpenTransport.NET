// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenTransport.Serialization.Tests;

/// <summary>A member as a contract type declares it: the wire name and the optional explicit order (OT-WIRE-523).</summary>
internal sealed record DeclaredMember(string Name, int? Order, int? Position, string? Type = null);

/// <summary>One class of an inheritance chain and the members it declares.</summary>
internal sealed record DeclaredLevel(
    string Type,
    string? Parent,
    IReadOnlyList<DeclaredMember> Members
);

/// <summary>A union as a catalog declares it: the ids of its cases (OT-WIRE-527 makes each a wire name).</summary>
internal sealed record DeclaredUnion(string Type, IReadOnlyList<string> CaseIds);

/// <summary>
/// A straightforward implementation of the member order and the diagnostics of <c>spec/protocol.md</c> OT-WIRE-523,
/// OT-WIRE-524 and OT-WIRE-527, for the test project only: the vector runner computes the rank of every fixture
/// member from level, order and name and compares it with the position the fixture states, and runs
/// <c>generator-diagnostics.json</c> through <see cref="Diagnose"/>. It is not the generator of the later slice, and
/// it shares no code with the library.
/// </summary>
internal static class MemberOrder
{
    /// <summary>The wire-name pattern of OT-WIRE-527, <c>^[a-z][A-Za-z0-9]*$</c>, written out by hand.</summary>
    internal static bool IsWireName(string name) =>
        name.Length > 0
        && name[0] is >= 'a' and <= 'z'
        && name.Skip(1)
            .All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'));

    /// <summary>
    /// <c>memberOrder(T)</c> of OT-WIRE-523: the chain root first; in each level the members with an order first,
    /// ascending by order, then those without, ascending by the unsigned bytes of the UTF-8 name.
    /// </summary>
    internal static List<DeclaredMember> Rank(IReadOnlyList<DeclaredLevel> chainRootFirst)
    {
        var result = new List<DeclaredMember>();
        foreach (var level in chainRootFirst)
        {
            result.AddRange(level.Members.Where(m => m.Order is not null).OrderBy(m => m.Order));
            result.AddRange(
                level
                    .Members.Where(m => m.Order is null)
                    .OrderBy(m => Encoding.UTF8.GetBytes(m.Name), ByteOrder.Instance)
            );
        }

        return result;
    }

    /// <summary>
    /// What OT-WIRE-524 says about the positions of a catalog type: each stated position is the rank of its member,
    /// and a type of N members states exactly 0 to N - 1. Returns the problems, empty when the catalog is right.
    /// Members that state no position are not judged.
    /// </summary>
    internal static List<string> PositionProblems(IReadOnlyList<DeclaredLevel> chainRootFirst)
    {
        var problems = new List<string>();
        var ranked = Rank(chainRootFirst);
        var stated = new List<int>();
        for (var rank = 0; rank < ranked.Count; rank++)
        {
            if (ranked[rank].Position is not { } position)
            {
                continue;
            }

            stated.Add(position);
            if (position != rank)
            {
                problems.Add($"{ranked[rank].Name} states position {position}, its rank is {rank}");
            }
        }

        if (stated.Count > 0 && !stated.Order().SequenceEqual(Enumerable.Range(0, ranked.Count)))
        {
            problems.Add($"the positions are not exactly 0 to {ranked.Count - 1}");
        }

        return problems;
    }

    /// <summary>
    /// The diagnostic a generator gives for the types of a catalog, or <see langword="null"/> when it accepts them.
    /// Every vector holds one fault; when a catalog has several, the first of these checks decides:
    /// <c>negative-order</c>, <c>duplicate-order</c> (one level), <c>duplicate-member-name</c> (the whole chain, names
    /// that differ only in the case of the first letter included), <c>invalid-member-name</c>, <c>invalid-case-id</c>
    /// (a union case id that is no wire name, OT-WIRE-527), <c>invalid-map-key</c> (a map key that is neither
    /// <c>string</c> nor <c>uuid</c>, OT-WIRE-514), <c>invalid-position</c>.
    /// </summary>
    internal static string? Diagnose(
        IReadOnlyList<DeclaredLevel> types,
        IReadOnlyList<DeclaredUnion> unions
    )
    {
        var all = types.Select(t => (Type: t, Chain: ChainOf(t, types))).ToList();
        foreach (var (type, _) in all)
        {
            if (type.Members.Any(m => m.Order < 0))
            {
                return "negative-order";
            }

            if (
                type
                    .Members.Where(m => m.Order is not null)
                    .GroupBy(m => m.Order)
                    .Any(g => g.Count() > 1)
            )
            {
                return "duplicate-order";
            }
        }

        foreach (var (_, chain) in all)
        {
            var names = chain.SelectMany(l => l.Members).Select(m => FoldFirstLetter(m.Name));
            if (names.GroupBy(n => n).Any(g => g.Count() > 1))
            {
                return "duplicate-member-name";
            }
        }

        if (all.Any(a => a.Type.Members.Any(m => !IsWireName(m.Name))))
        {
            return "invalid-member-name";
        }

        if (unions.Any(u => u.CaseIds.Any(id => !IsWireName(id))))
        {
            return "invalid-case-id";
        }

        if (
            all.Any(a =>
                a.Type.Members.Any(m =>
                    m.Type is { } type && HasInvalidMapKey(TypeExpr.Parse(type))
                )
            )
        )
        {
            return "invalid-map-key";
        }

        foreach (var (_, chain) in all)
        {
            if (PositionProblems(chain).Count > 0)
            {
                return "invalid-position";
            }
        }

        return null;
    }

    /// <summary>
    /// OT-WIRE-514: a map anywhere in a type expression whose key is not the kind <c>string</c> (the one-argument form
    /// <c>map&lt;V&gt;</c>) or <c>uuid</c>. A key is a plain kind, never a type with arguments or a type parameter.
    /// </summary>
    internal static bool HasInvalidMapKey(TypeExpr type) =>
        (
            type is { Name: "map", Arguments.Count: 2 }
            && type.Arguments[0] is not { Name: "string" or "uuid", Arguments.Count: 0 }
        ) || type.Arguments.Any(HasInvalidMapKey);

    /// <summary>The chain of a type, root first.</summary>
    internal static List<DeclaredLevel> ChainOf(
        DeclaredLevel type,
        IReadOnlyList<DeclaredLevel> types
    )
    {
        var chain = new List<DeclaredLevel> { type };
        var parent = type.Parent;
        while (parent is not null)
        {
            var next = types.Single(t => t.Type == parent);
            chain.Insert(0, next);
            parent = next.Parent;
        }

        return chain;
    }

    private static string FoldFirstLetter(string name) =>
        name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    private sealed class ByteOrder : IComparer<byte[]>
    {
        internal static readonly ByteOrder Instance = new();

        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
