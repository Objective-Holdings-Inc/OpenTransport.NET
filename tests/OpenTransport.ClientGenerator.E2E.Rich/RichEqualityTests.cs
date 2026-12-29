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
/// OT-WIRE-408: two records built separately with equal collections are equal and have equal hash codes, a record with a
/// different item is not equal, whatever backs the collection.
/// </summary>
internal sealed class RichEqualityTests
{
    private static Containers Containers(
        string name = "b",
        long number = 7,
        byte blob = 1,
        bool reverse = false
    )
    {
        var owners = new List<KeyValuePair<Guid, string>>
        {
            new(RichValues.C, "c"),
            new(RichValues.A, "a"),
        };
        if (reverse)
        {
            owners.Reverse();
        }

        return new Containers
        {
            Blobs = new Dictionary<string, byte[]> { ["a"] = [blob] },
            Grid =
            [
                [1, 2],
                [3],
            ],
            Items = [1, null],
            Labels = new Dictionary<string, string> { ["x"] = "y" },
            MaybeLabels = null,
            MaybeNames = null,
            Names = ["a", name],
            Nested = new Dictionary<string, IReadOnlyDictionary<string, long>>
            {
                ["o"] = new Dictionary<string, long> { ["i"] = number },
            },
            Owners = owners.ToDictionary(p => p.Key, p => p.Value),
            Payload = new Dictionary<string, JsonNode>(),
            TagsById = new Dictionary<Guid, IReadOnlyList<Guid>>
            {
                [RichValues.B] = [RichValues.A],
            },
        };
    }

    private static void SameValue(Containers left, Containers right)
    {
        Expect.That(left.Equals(right) && right.Equals(left), "equal records are Equal both ways");
        Expect.That(left == right && !(left != right), "the operators agree");
        Expect.That(
            left.GetHashCode() == right.GetHashCode(),
            "equal records have equal hash codes"
        );
        Expect.That(
            !ReferenceEquals(left.Names, right.Names),
            "the collections are separate objects"
        );
    }

    private static void OtherValue(Containers left, Containers right)
    {
        Expect.That(
            !left.Equals(right) && !right.Equals(left) && left != right,
            "different records are not Equal"
        );
    }

    [Test]
    public void TwoSeparatelyBuiltRecordsWithEqualCollectionsAreEqualWithEqualHashCodes()
    {
        SameValue(Containers(), Containers());
    }

    [Test]
    public void AMapIsEqualWithoutRegardToTheOrderOfItsEntries()
    {
        SameValue(Containers(), Containers(reverse: true));
    }

    [Test]
    public void ADifferentItemInAnyCollectionMakesTheRecordsDifferent()
    {
        var baseline = Containers();
        OtherValue(baseline, Containers(name: "c"));
        OtherValue(baseline, Containers(number: 8));
        OtherValue(baseline, Containers(blob: 2));
        OtherValue(
            baseline,
            Containers() with
            {
                Grid =
                [
                    [1, 2],
                    [4],
                ],
            }
        );
        OtherValue(baseline, Containers() with { Items = [1] });
        OtherValue(baseline, Containers() with { Names = ["a"] });
        OtherValue(
            baseline,
            Containers() with
            {
                Labels = new Dictionary<string, string> { ["x"] = "z" },
            }
        );
        OtherValue(
            baseline,
            Containers() with
            {
                Labels = new Dictionary<string, string> { ["w"] = "y" },
            }
        );
        OtherValue(baseline, Containers() with { MaybeNames = [] });
    }

    [Test]
    public void AListIsEqualWhateverBacksIt()
    {
        var array = Containers() with { Names = new[] { "a", "b" } };
        var list = Containers() with
        {
            Names = new List<string> { "a", "b" },
        };
        var readOnly = Containers() with
        {
            Names = new System.Collections.ObjectModel.ReadOnlyCollection<string>(["a", "b"]),
        };
        SameValue(array, list);
        SameValue(list, readOnly);
    }

    [Test]
    public void AListIsComparedInOrder()
    {
        OtherValue(
            Containers() with
            {
                Names = ["a", "b"],
            },
            Containers() with
            {
                Names = ["b", "a"],
            }
        );
    }

    [Test]
    public void AnInheritedRecordComparesTheMembersOfItsBaseToo()
    {
        var left = new Started
        {
            At = RichValues.Noon,
            Plan = "p",
            Source = RichValues.A,
        };
        var same = new Started
        {
            At = RichValues.Noon,
            Plan = "p",
            Source = RichValues.A,
        };
        var otherSource = new Started
        {
            At = RichValues.Noon,
            Plan = "p",
            Source = RichValues.B,
        };
        Expect.That(left.Equals(same) && left.GetHashCode() == same.GetHashCode(), "equal");
        Expect.That(!left.Equals(otherSource), "a member of the base differs");
        Event asBase = left;
        Expect.That(asBase.Equals(same), "equal through the base type");
        Expect.That(!asBase.Equals(RichValues.Stopped()), "two cases of one union are not equal");
    }

    [Test]
    public void ARecordThatHoldsARecordWithCollectionsComparesThemByItems()
    {
        var left = RichValues.Box();
        var right = RichValues.Box();
        Expect.That(
            left.Equals(right) && left.GetHashCode() == right.GetHashCode(),
            "nested records with equal lists"
        );
        Expect.That(
            !left.Equals(
                left with
                {
                    Numbers = new Page<int>
                    {
                        Items = [1, 2, 4],
                        Next = null,
                        Total = 3,
                    },
                }
            ),
            "a different item of a nested list"
        );
    }

    [Test]
    public void AJsonMemberComparesByValue()
    {
        var left = Containers() with
        {
            Payload = new Dictionary<string, JsonNode> { ["k"] = JsonNode.FromInteger(1) },
        };
        var right = Containers() with
        {
            Payload = new Dictionary<string, JsonNode> { ["k"] = JsonNode.FromInteger(1) },
        };
        SameValue(left, right);
        OtherValue(
            left,
            Containers() with
            {
                Payload = new Dictionary<string, JsonNode> { ["k"] = JsonNode.FromInteger(2) },
            }
        );
    }
}
