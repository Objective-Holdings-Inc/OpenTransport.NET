// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>A <c>json</c> tree is immutable, so it has value equality: equal trees are equal and hash alike (S7 review round 1, B3).</summary>
internal sealed class JsonNodeEqualityTests
{
    private static JsonNode Tree(string text = "x", double number = 1.5, long whole = 7) =>
        Object(
            (
                "list",
                JsonNode.FromArray([
                    JsonNode.FromInteger(whole),
                    JsonNode.FromNumber(number),
                    JsonNode.Null,
                    JsonNode.FromBoolean(true),
                ])
            ),
            ("name", JsonNode.FromString(text)),
            ("nested", Object(("a", JsonNode.FromArray([]))))
        );

    private static JsonNode Object(params (string Key, JsonNode Value)[] members)
    {
        var pairs = new KeyValuePair<string, JsonNode>[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            pairs[i] = new KeyValuePair<string, JsonNode>(members[i].Key, members[i].Value);
        }

        Expect.That(JsonNode.TryFromObject(pairs, out var node) == WireReason.None, "object");
        return node!;
    }

    [Test]
    public void TwoSeparatelyBuiltEqualTreesAreEqualWithEqualHashCodes()
    {
        var left = Tree();
        var right = Tree();
        Expect.That(!ReferenceEquals(left, right), "two objects");
        Expect.That(
            left.Equals(right) && right.Equals(left) && left.Equals((object)right),
            "equal both ways"
        );
        Expect.That(left.GetHashCode() == right.GetHashCode(), "equal hash codes");
        Expect.That(
            JsonNode.Null.Equals(JsonNode.Null)
                && JsonNode.FromInteger(3).Equals(JsonNode.FromInteger(3)),
            "scalars"
        );
        Expect.That(
            JsonNode.FromString("a").GetHashCode() == JsonNode.FromString("a").GetHashCode(),
            "strings"
        );
    }

    [Test]
    public void ATreeThatDiffersInOneValueKindOrKeyIsNotEqual()
    {
        var baseline = Tree();
        Expect.That(!baseline.Equals(Tree(text: "y")), "a string");
        Expect.That(!baseline.Equals(Tree(number: 2.5)), "a number");
        Expect.That(!baseline.Equals(Tree(whole: 8)), "a whole number");
        Expect.That(!JsonNode.FromInteger(1).Equals(JsonNode.FromNumber(1.5)), "kinds");
        Expect.That(
            !JsonNode.FromInteger(1).Equals(JsonNode.FromBoolean(true)),
            "an integer and a boolean"
        );
        Expect.That(!JsonNode.Null.Equals(JsonNode.FromBoolean(false)), "null and false");
        Expect.That(!Object(("a", JsonNode.Null)).Equals(Object(("b", JsonNode.Null))), "a key");
        Expect.That(
            !Object(("a", JsonNode.Null))
                .Equals(Object(("a", JsonNode.Null), ("b", JsonNode.Null))),
            "a member count"
        );
        Expect.That(
            !JsonNode
                .FromArray([JsonNode.Null])
                .Equals(JsonNode.FromArray([JsonNode.Null, JsonNode.Null])),
            "an item count"
        );
        Expect.That(
            !JsonNode
                .FromArray([JsonNode.FromInteger(1), JsonNode.FromInteger(2)])
                .Equals(JsonNode.FromArray([JsonNode.FromInteger(2), JsonNode.FromInteger(1)])),
            "an item order"
        );
        Expect.That(
            !baseline.Equals(null) && !baseline.Equals((object?)"x"),
            "null and another type"
        );
    }

    [Test]
    public void ADeepTreeIsComparedAndHashedWithoutOverflowingTheStack()
    {
        JsonNode Deep()
        {
            var node = JsonNode.FromInteger(1);
            for (var i = 0; i < 200_000; i++)
            {
                node = JsonNode.FromArray([node]);
            }

            return node;
        }

        var left = Deep();
        var right = Deep();
        Expect.That(
            left.Equals(right) && left.GetHashCode() == right.GetHashCode(),
            "equal deep trees"
        );
    }
}
