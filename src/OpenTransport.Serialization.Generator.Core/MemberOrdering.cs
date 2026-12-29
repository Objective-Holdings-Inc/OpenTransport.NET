// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenTransport.Serialization.Generator;

/// <summary>The faults of <c>vectors/generator-diagnostics.json</c>, by the code names the file uses.</summary>
public enum OrderingFault
{
    /// <summary>Two members of one level have the same order (OT-WIRE-523).</summary>
    DuplicateOrder,

    /// <summary>A member has an order below 0 (OT-WIRE-523).</summary>
    NegativeOrder,

    /// <summary>A wire name occurs twice in the chain (OT-WIRE-523).</summary>
    DuplicateMemberName,

    /// <summary>A wire name does not match <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527).</summary>
    InvalidMemberName,

    /// <summary>A union case id does not match <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527).</summary>
    InvalidCaseId,
}

/// <summary>A member as the ranking sees it: its wire name, its inheritance level and its optional order.</summary>
public sealed class DeclaredMember
{
    /// <summary>Creates a declared member.</summary>
    /// <param name="name">The wire name.</param>
    /// <param name="level">The inheritance level of the declaring type; the root is 0.</param>
    /// <param name="order">The <c>Order</c> of the member, or <see langword="null"/> when none is given.</param>
    public DeclaredMember(string name, int level, int? order)
    {
        Name = name;
        Level = level;
        Order = order;
    }

    /// <summary>The wire name.</summary>
    public string Name { get; }

    /// <summary>The inheritance level of the declaring type; the root is 0.</summary>
    public int Level { get; }

    /// <summary>The <c>Order</c> of the member, or <see langword="null"/> when none is given.</summary>
    public int? Order { get; }
}

/// <summary>One fault found while ranking, with the names it concerns.</summary>
public sealed class OrderingProblem
{
    internal OrderingProblem(
        OrderingFault fault,
        int level,
        IReadOnlyList<string> names,
        IReadOnlyList<int> indexes
    )
    {
        Fault = fault;
        Level = level;
        Names = names;
        Indexes = indexes;
    }

    /// <summary>The indexes of the members the fault concerns in the list given to <see cref="MemberOrdering.Rank"/>, in the order of <see cref="Names"/>; empty for a case id.</summary>
    internal IReadOnlyList<int> Indexes { get; }

    /// <summary>The fault.</summary>
    public OrderingFault Fault { get; }

    /// <summary>The inheritance level the fault was found at; 0 for a fault that is not level-bound.</summary>
    public int Level { get; }

    /// <summary>The wire names the fault concerns, in the order they were declared.</summary>
    public IReadOnlyList<string> Names { get; }
}

/// <summary>The outcome of ranking the members of a type.</summary>
public sealed class OrderingResult
{
    internal OrderingResult(IReadOnlyList<int> sequence, IReadOnlyList<OrderingProblem> problems)
    {
        Sequence = sequence;
        Problems = problems;
    }

    /// <summary>The indexes of the input members in position order: <c>Sequence[p]</c> is the member at position <c>p</c>.</summary>
    public IReadOnlyList<int> Sequence { get; }

    /// <summary>Every fault found, in the order <c>negative-order</c>, <c>duplicate-order</c>, <c>duplicate-member-name</c>, <c>invalid-member-name</c>.</summary>
    public IReadOnlyList<OrderingProblem> Problems { get; }
}

/// <summary>
/// The member order of OT-WIRE-523 and the position rule of OT-WIRE-524 as a function of names, levels and orders only,
/// so the walk of Roslyn symbols and a reader of the vector catalogs run the same code.
/// </summary>
public static class MemberOrdering
{
    /// <summary>Ranks the members: level, then members with an order ascending by order, then the rest ascending by the UTF-8 bytes of the name.</summary>
    /// <param name="members">The members of one type, every level of its chain included, in any order.</param>
    /// <returns>The position order and every fault found; a type with a fault still gets an order (ties go in declaration order) so a caller can go on.</returns>
    public static OrderingResult Rank(IReadOnlyList<DeclaredMember> members)
    {
        if (members is null)
        {
            throw new ArgumentNullException(nameof(members));
        }

        var problems = new List<OrderingProblem>();
        for (var i = 0; i < members.Count; i++)
        {
            if (members[i].Order is < 0)
            {
                problems.Add(
                    new OrderingProblem(
                        OrderingFault.NegativeOrder,
                        members[i].Level,
                        [members[i].Name],
                        [i]
                    )
                );
            }
        }

        var sameOrder = new Dictionary<(int Level, int Order), List<int>>();
        var groups = new List<(int Level, int Order)>();
        for (var i = 0; i < members.Count; i++)
        {
            if (members[i].Order is not >= 0)
            {
                continue;
            }

            var key = (members[i].Level, members[i].Order!.Value);
            if (!sameOrder.TryGetValue(key, out var group))
            {
                sameOrder[key] = group = [];
                groups.Add(key);
            }

            group.Add(i);
        }

        foreach (var key in groups)
        {
            if (sameOrder[key].Count > 1)
            {
                problems.Add(
                    new OrderingProblem(
                        OrderingFault.DuplicateOrder,
                        key.Level,
                        [.. sameOrder[key].Select(i => members[i].Name)],
                        sameOrder[key]
                    )
                );
            }
        }

        var seen = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var folded = new List<string>();
        for (var i = 0; i < members.Count; i++)
        {
            var key = FoldFirstLetter(members[i].Name);
            if (!seen.TryGetValue(key, out var group))
            {
                seen[key] = group = [];
                folded.Add(key);
            }

            group.Add(i);
        }

        foreach (var key in folded)
        {
            if (seen[key].Count > 1)
            {
                problems.Add(
                    new OrderingProblem(
                        OrderingFault.DuplicateMemberName,
                        0,
                        [.. seen[key].Select(i => members[i].Name)],
                        seen[key]
                    )
                );
            }
        }

        for (var i = 0; i < members.Count; i++)
        {
            if (!IsWireName(members[i].Name))
            {
                problems.Add(
                    new OrderingProblem(
                        OrderingFault.InvalidMemberName,
                        members[i].Level,
                        [members[i].Name],
                        [i]
                    )
                );
            }
        }

        var sequence = new List<int>(members.Count);
        for (var i = 0; i < members.Count; i++)
        {
            sequence.Add(i);
        }

        sequence.Sort(
            (left, right) =>
            {
                var a = members[left];
                var b = members[right];
                var byLevel = a.Level.CompareTo(b.Level);
                if (byLevel != 0)
                {
                    return byLevel;
                }

                var aOrdered = a.Order is not null;
                var bOrdered = b.Order is not null;
                if (aOrdered != bOrdered)
                {
                    return aOrdered ? -1 : 1;
                }

                if (aOrdered)
                {
                    var byOrder = a.Order!.Value.CompareTo(b.Order!.Value);
                    if (byOrder != 0)
                    {
                        return byOrder;
                    }
                }

                var byName = CompareUtf8(a.Name, b.Name);
                return byName != 0 ? byName : left.CompareTo(right);
            }
        );
        return new OrderingResult(sequence, problems);
    }

    /// <summary>Judges the ids of the cases of one union against OT-WIRE-527.</summary>
    /// <param name="ids">The case ids.</param>
    /// <returns>One <see cref="OrderingFault.InvalidCaseId"/> problem per id that is no wire name.</returns>
    public static IReadOnlyList<OrderingProblem> CheckCaseIds(IReadOnlyList<string> ids)
    {
        if (ids is null)
        {
            throw new ArgumentNullException(nameof(ids));
        }

        var problems = new List<OrderingProblem>();
        foreach (var id in ids)
        {
            if (!IsWireName(id))
            {
                problems.Add(new OrderingProblem(OrderingFault.InvalidCaseId, 0, [id], []));
            }
        }

        return problems;
    }

    /// <summary>Judges the positions a catalog states for the members it lists against the ranks of those members (OT-WIRE-524).</summary>
    /// <param name="ranked">The result of <see cref="Rank"/> for the same members.</param>
    /// <param name="statedPositions">The stated position of each member, in the order the members were given to <see cref="Rank"/>.</param>
    /// <returns><see langword="true"/> when every stated position equals the rank of its member.</returns>
    public static bool PositionsAgree(OrderingResult ranked, IReadOnlyList<int> statedPositions)
    {
        if (ranked is null)
        {
            throw new ArgumentNullException(nameof(ranked));
        }

        if (statedPositions is null)
        {
            throw new ArgumentNullException(nameof(statedPositions));
        }

        if (statedPositions.Count != ranked.Sequence.Count)
        {
            return false;
        }

        for (var position = 0; position < ranked.Sequence.Count; position++)
        {
            if (statedPositions[ranked.Sequence[position]] != position)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether <paramref name="name"/> matches <c>^[a-z][A-Za-z0-9]*$</c> (OT-WIRE-527).</summary>
    /// <param name="name">The candidate wire name or case id.</param>
    /// <returns><see langword="true"/> for a valid wire name.</returns>
    public static bool IsWireName(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (name.Length == 0 || name[0] is not (>= 'a' and <= 'z'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The wire name of a C# member or type name: the first character lowered (<c>AIInstructions</c> is <c>aIInstructions</c>).</summary>
    /// <param name="name">The C# name.</param>
    /// <returns>The wire name, which may still be invalid (<see cref="IsWireName"/>).</returns>
    public static string ToWireName(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        return FoldFirstLetter(name);
    }

    /// <summary>Compares two names as the unsigned bytes of their UTF-8 encodings, which is code point order (OT-WIRE-523).</summary>
    /// <param name="left">The first name.</param>
    /// <param name="right">The second name.</param>
    /// <returns>A negative number, zero or a positive number.</returns>
    public static int CompareUtf8(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        var common = Math.Min(a.Length, b.Length);
        for (var i = 0; i < common; i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    private static string FoldFirstLetter(string name) =>
        name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
}
