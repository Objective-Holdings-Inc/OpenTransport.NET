// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.E2E.Rich.Contracts;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.E2E.Rich;

/// <summary>
/// A generated DTO owns its collections (OT-WIRE-408, review round 1, B3): a hand-built value never aliases the caller's list,
/// dictionary or byte array, every route to the collection that the language offers (a cast to the mutable interface) throws,
/// and equality and the hash code cannot change after construction. The values are built by hand, as a sender builds them.
/// </summary>
internal sealed class RichOwnershipTests
{
    private static Containers Hand(
        List<string> names,
        Dictionary<string, string> labels,
        byte[] blob,
        List<List<int>>? grid = null,
        Dictionary<string, Dictionary<string, long>>? nested = null
    ) =>
        new()
        {
            Blobs = new Dictionary<string, byte[]> { ["a"] = blob },
            Grid =
                grid?.Select(row => (IReadOnlyList<int>)row).ToList()
                ??
                [
                    [1],
                ],
            Items = [1],
            Labels = labels,
            MaybeLabels = null,
            MaybeNames = names,
            Names = names,
            Nested =
                nested?.ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, long>)p.Value)
                ?? new Dictionary<string, IReadOnlyDictionary<string, long>>(),
            Owners = new Dictionary<Guid, string> { [RichValues.A] = "a" },
            Payload = new Dictionary<string, JsonNode>(),
            TagsById = new Dictionary<Guid, IReadOnlyList<Guid>>(),
        };

    [Test]
    public void ChangingTheCallersListOrDictionaryAfterwardsDoesNotChangeTheValue()
    {
        var names = new List<string> { "a" };
        var labels = new Dictionary<string, string> { ["k"] = "v" };
        var blob = new byte[] { 1 };
        var grid = new List<List<int>> { new() { 1 } };
        var nested = new Dictionary<string, Dictionary<string, long>>
        {
            ["o"] = new() { ["i"] = 1 },
        };
        var value = Hand(names, labels, blob, grid, nested);
        var hash = value.GetHashCode();
        var reference = Hand(
            ["a"],
            new Dictionary<string, string> { ["k"] = "v" },
            [1],
            [
                [1],
            ],
            new Dictionary<string, Dictionary<string, long>> { ["o"] = new() { ["i"] = 1 } }
        );

        names.Add("b");
        labels["z"] = "y";
        blob[0] = 9;
        grid[0].Add(2);
        grid.Add([3]);
        nested["o"]["j"] = 2;
        nested["p"] = new Dictionary<string, long>();

        Expect.That(value.Names.Count == 1 && value.MaybeNames!.Count == 1, "the list was aliased");
        Expect.That(value.Labels.Count == 1, "the dictionary was aliased");
        Expect.That(value.Blobs["a"][0] == 1, "the byte array was aliased");
        Expect.That(value.Grid.Count == 1 && value.Grid[0].Count == 1, "a nested list was aliased");
        Expect.That(
            value.Nested.Count == 1 && value.Nested["o"].Count == 1,
            "a nested dictionary was aliased"
        );
        Expect.That(value.GetHashCode() == hash, "the hash code changed after construction");
        Expect.That(
            value.Equals(reference) && reference.Equals(value),
            "the value changed with its source"
        );
    }

    [Test]
    public void EveryCastToAMutableInterfaceThrows()
    {
        var value = Hand(
            ["a"],
            new Dictionary<string, string> { ["k"] = "v" },
            [1],
            [
                [1],
            ],
            new Dictionary<string, Dictionary<string, long>> { ["o"] = new() { ["i"] = 1 } }
        );
        Expect.That(
            value.Names is not List<string> && value.Names is not string[],
            "a list that is a List or an array"
        );
        Expect.Throws<NotSupportedException>(() => ((IList<string>)value.Names).Add("x"));
        Expect.Throws<NotSupportedException>(() => ((IList<string>)value.Names)[0] = "x");
        Expect.Throws<NotSupportedException>(() => ((IList<string>)value.Names).Clear());
        Expect.Throws<NotSupportedException>(() => ((IList<string>)value.MaybeNames!).Add("x"));
        Expect.Throws<NotSupportedException>(() => ((IList<int>)value.Grid[0]).Add(2));
        Expect.Throws<NotSupportedException>(() =>
            ((IList<IReadOnlyList<int>>)value.Grid).Add([2])
        );
        Expect.That(
            value.Labels is not Dictionary<string, string>,
            "a dictionary that is a Dictionary"
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, string>)value.Labels).Add("x", "y")
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, string>)value.Labels)["k"] = "w"
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, string>)value.Labels).Remove("k")
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<Guid, string>)value.Owners).Clear()
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, long>)value.Nested["o"]).Add("x", 1)
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, IReadOnlyDictionary<string, long>>)value.Nested).Clear()
        );
        Expect.That(
            ReferenceEquals(value.Blobs["a"], value.Blobs["a"]),
            "the one exception (DESIGN-LOCK D6): a bytes member is a byte[] whose getter returns the private array; the init accessor cloned it"
        );
    }

    [Test]
    public void AMapOfAnotherComparerIsComparedAndHashedSymmetrically()
    {
        var ignoringCase = Hand(
            ["a"],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["K"] = "1" },
            [1]
        );
        var exact = Hand(["a"], new Dictionary<string, string> { ["K"] = "1" }, [1]);
        var lower = Hand(["a"], new Dictionary<string, string> { ["k"] = "1" }, [1]);
        Expect.That(
            ignoringCase.Equals(exact) && exact.Equals(ignoringCase),
            "the same entries are equal both ways"
        );
        Expect.That(
            ignoringCase.GetHashCode() == exact.GetHashCode(),
            "equal values have equal hash codes"
        );
        Expect.That(
            !ignoringCase.Equals(lower) && !lower.Equals(ignoringCase),
            "K and k are two keys, both ways"
        );
        Expect.That(
            ignoringCase.Labels["K"] == "1" && !ignoringCase.Labels.ContainsKey("k"),
            "the keys keep the generator's comparer"
        );
    }

    [Test]
    public void ACopyWithAChangedListOwnsItToo()
    {
        var names = new List<string> { "a" };
        var value = Hand(names, new Dictionary<string, string>(), [1]);
        var changed = value with { Names = names };
        names.Add("b");
        Expect.That(changed.Names.Count == 1 && value.Names.Count == 1, "a copy aliased the list");
        Expect.That(value.Equals(changed), "unchanged members stay equal");
    }

    [Test]
    public void ANullMemberIsHandledWhereverTheWriterWillRefuseIt()
    {
        Containers broken = Hand(["a"], new Dictionary<string, string>(), [1]) with
        {
            Names = null!,
        };
        var copy = broken with { };
        Expect.That(
            broken.Equals(copy) && broken.GetHashCode() == copy.GetHashCode(),
            "equality and hash are null-safe"
        );
        var bytes = new System.Buffers.ArrayBufferWriter<byte>();
        var reason = OpenTransport.Serialization.Generated.ContainersCodec.Json.Write(
            broken,
            bytes
        );
        Expect.That(
            reason == WireReason.NullNotAllowed,
            "the writer refuses it: " + reason.ToCode()
        );
        Expect.That(!broken.Equals((Containers?)null), "null");
    }
}
