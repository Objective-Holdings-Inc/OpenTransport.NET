// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>The member order of OT-WIRE-523 and the union tag order of OT-WIRE-530.</summary>
internal static class MemberOrder
{
    /// <summary>Unsigned byte-wise comparison of the UTF-8 encodings (code point order).</summary>
    public static int CompareBytes(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    /// <summary>
    /// The members of a chain in position order: <paramref name="levels"/> lists the (name, order) pairs each class
    /// declares, root first. Returns each member as (level, index in its level), ascending by the key (level, members
    /// with an order first, order, name bytes).
    /// </summary>
    public static IReadOnlyList<(int Level, int Index)> Rank(
        IReadOnlyList<IReadOnlyList<(string Name, int? Order)>> levels
    ) =>
        [
            .. levels
                .SelectMany(
                    (members, level) =>
                        members.Select((m, index) => (Level: level, Index: index, Member: m))
                )
                .OrderBy(x => x.Level)
                .ThenBy(x => x.Member.Order is null ? 1 : 0)
                .ThenBy(x => x.Member.Order ?? 0)
                .ThenBy(x => x.Member.Name, Comparer<string>.Create(CompareBytes))
                .Select(x => (x.Level, x.Index)),
        ];
}
