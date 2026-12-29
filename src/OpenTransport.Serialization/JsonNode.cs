// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Serialization;

/// <summary>The seven kinds of value of a <c>json</c> tree (OT-WIRE-540).</summary>
public enum JsonKind
{
    /// <summary><c>null</c>.</summary>
    Null = 0,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>An integer in the <c>int64</c> range (<see cref="JsonNode.AsInteger"/>).</summary>
    WholeNumber,

    /// <summary>A <c>binary64</c> number that is not an integer within <c>int64</c>.</summary>
    Number,

    /// <summary>A string (<see cref="JsonNode.AsString"/>).</summary>
    Text,

    /// <summary>An array of values.</summary>
    Array,

    /// <summary>An object (a record of members): string keys, unique, in ascending order of their UTF-8 bytes, each with a value.</summary>
    Record,
}

/// <summary>
/// One value of a <c>json</c> tree (OT-WIRE-540): null, boolean, an <c>int64</c> integer, a <c>binary64</c> number, a
/// string, an array or an object. The tree is immutable and made only here (no <c>System.Text.Json</c> document), so
/// it is safe to share between threads. An object keeps its keys in the order of the wire (ascending by UTF-8 bytes,
/// no key twice), so what a reader built is what a writer writes. The tree can hold any <see cref="double"/> and any
/// string: a writer refuses what the wire cannot carry (NaN, an infinity, an integral number, an unpaired
/// surrogate), never the tree.
/// </summary>
public sealed class JsonNode : IEquatable<JsonNode>
{
    private static readonly JsonNode _true = new(JsonKind.Boolean, 1, null);
    private static readonly JsonNode _false = new(JsonKind.Boolean, 0, null);
    private static readonly JsonNode _emptyArray = new(JsonKind.Array, 0, Array.Empty<JsonNode>());
    private static readonly JsonNode _emptyObject = new(
        JsonKind.Record,
        0,
        Array.Empty<KeyValuePair<string, JsonNode>>()
    );

    private readonly long _bits;
    private readonly object? _reference;

    private JsonNode(JsonKind kind, long bits, object? reference)
    {
        Kind = kind;
        _bits = bits;
        _reference = reference;
    }

    /// <summary>The <c>null</c> value. A C# <see langword="null"/> is not a tree; generated code maps it to this.</summary>
    public static JsonNode Null { get; } = new(JsonKind.Null, 0, null);

    /// <summary>What kind of value this is.</summary>
    public JsonKind Kind { get; }

    /// <summary>The boolean of a <see cref="JsonKind.Boolean"/> value.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public bool AsBoolean => Expect(JsonKind.Boolean) != 0;

    /// <summary>The integer of a <see cref="JsonKind.WholeNumber"/> value.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public long AsInteger => Expect(JsonKind.WholeNumber);

    /// <summary>The number of a <see cref="JsonKind.Number"/> value.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public double AsNumber => BitConverter.Int64BitsToDouble(Expect(JsonKind.Number));

    /// <summary>The string of a <see cref="JsonKind.Text"/> value.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public string AsString
    {
        get
        {
            _ = Expect(JsonKind.Text);
            return (string)_reference!;
        }
    }

    /// <summary>The items of a <see cref="JsonKind.Array"/> value, in order.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public ReadOnlySpan<JsonNode> Items
    {
        get
        {
            _ = Expect(JsonKind.Array);
            return (JsonNode[])_reference!;
        }
    }

    /// <summary>The members of a <see cref="JsonKind.Record"/> value, in the order of the wire: ascending by the UTF-8 bytes of the keys.</summary>
    /// <exception cref="InvalidOperationException">The value is of another kind.</exception>
    public ReadOnlySpan<KeyValuePair<string, JsonNode>> Members
    {
        get
        {
            _ = Expect(JsonKind.Record);
            return (KeyValuePair<string, JsonNode>[])_reference!;
        }
    }

    /// <summary>The value of <c>true</c> or <c>false</c>.</summary>
    /// <param name="value">The boolean.</param>
    /// <returns>The shared value.</returns>
    public static JsonNode FromBoolean(bool value) => value ? _true : _false;

    /// <summary>An integer value.</summary>
    /// <param name="value">The integer.</param>
    /// <returns>The value.</returns>
    public static JsonNode FromInteger(long value) => new(JsonKind.WholeNumber, value, null);

    /// <summary>A number value. A writer refuses NaN and the infinities (<c>non-finite</c>) and any number that is an integer (<c>integral-double</c>, <c>range</c>); the tree holds it.</summary>
    /// <param name="value">The number.</param>
    /// <returns>The value.</returns>
    public static JsonNode FromNumber(double value) =>
        new(JsonKind.Number, BitConverter.DoubleToInt64Bits(value), null);

    /// <summary>A string value.</summary>
    /// <param name="value">The string; a writer refuses an unpaired surrogate (<c>unpaired-surrogate</c>).</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static JsonNode FromString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new JsonNode(JsonKind.Text, 0, value);
    }

    /// <summary>An array value; the items are copied.</summary>
    /// <param name="items">The items in order; none may be <see langword="null"/>.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentException">An item is <see langword="null"/>.</exception>
    public static JsonNode FromArray(ReadOnlySpan<JsonNode> items)
    {
        if (items.IsEmpty)
        {
            return _emptyArray;
        }

        foreach (var item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
        }

        return new JsonNode(JsonKind.Array, 0, items.ToArray());
    }

    /// <summary>
    /// An object value. The members are copied and put in the order of the wire (ascending by the UTF-8 bytes of the
    /// keys, <see cref="MapKeyOrder"/>), as a writer sorts a <c>Dictionary</c>; a key twice is refused, never merged.
    /// </summary>
    /// <param name="members">The members in any order; no value may be <see langword="null"/>.</param>
    /// <param name="node">The object when the call succeeds.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.DuplicateKey"/> for a key twice, or <see cref="WireReason.UnpairedSurrogate"/> for a key that is not well-formed.</returns>
    /// <exception cref="ArgumentException">A key or a value is <see langword="null"/>.</exception>
    public static WireReason TryFromObject(
        ReadOnlySpan<KeyValuePair<string, JsonNode>> members,
        out JsonNode? node
    )
    {
        node = null;
        if (members.IsEmpty)
        {
            node = _emptyObject;
            return WireReason.None;
        }

        var sorted = members.ToArray();
        foreach (var (key, value) in sorted)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(value);
            if (!WireLimits.TryMeasureUtf8(key, out _))
            {
                return WireReason.UnpairedSurrogate;
            }
        }

        Array.Sort(sorted, static (a, b) => MapKeyOrder.Compare(a.Key, b.Key));
        for (var i = 1; i < sorted.Length; i++)
        {
            if (string.Equals(sorted[i].Key, sorted[i - 1].Key, StringComparison.Ordinal))
            {
                return WireReason.DuplicateKey;
            }
        }

        node = new JsonNode(JsonKind.Record, 0, sorted);
        return WireReason.None;
    }

    /// <summary>The members of an object, already in the order of the wire: what a reader that checked the order made.</summary>
    internal static JsonNode FromOrderedMembers(KeyValuePair<string, JsonNode>[] members) =>
        members.Length == 0 ? _emptyObject : new JsonNode(JsonKind.Record, 0, members);

    /// <summary>The items of an array a reader made.</summary>
    internal static JsonNode FromItems(JsonNode[] items) =>
        items.Length == 0 ? _emptyArray : new JsonNode(JsonKind.Array, 0, items);

    /// <summary>The first of the faults in a number of a tree, in the order of OT-WIRE-542: NaN or an infinity (<c>non-finite</c>), a whole number within <c>int64</c> (<c>integral-double</c>, zero of either sign included), a whole number of magnitude 2^63 or more (<c>range</c>). A writer refuses these, and a reader refuses the same set, so that every accepted tree is written back byte for byte (OT-WIRE-001).</summary>
    internal static WireReason CheckNumber(double value)
    {
        if (!double.IsFinite(value))
        {
            return WireReason.NonFinite;
        }

        if (!double.IsInteger(value))
        {
            return WireReason.None;
        }

        return value >= -TWO_POW_63 && value < TWO_POW_63
            ? WireReason.IntegralDouble
            : WireReason.Range;
    }

    private const double TWO_POW_63 = 9223372036854775808.0;

    /// <summary>
    /// Value equality: two trees are equal when they have the same shape, the same kinds and the same values (a number by
    /// its IEEE bits, a string by its UTF-16 text, an object by its members in wire order). The tree is immutable, so the
    /// answer and <see cref="GetHashCode"/> never change. The comparison is iterative: no tree is deep enough to overflow
    /// the stack.
    /// </summary>
    /// <param name="other">The tree to compare with.</param>
    /// <returns><see langword="true"/> when the trees are equal.</returns>
    public bool Equals(JsonNode? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        var pending = new Stack<(JsonNode Left, JsonNode Right)>();
        pending.Push((this, other));
        while (pending.Count > 0)
        {
            var (left, right) = pending.Pop();
            if (ReferenceEquals(left, right))
            {
                continue;
            }

            if (left.Kind != right.Kind || left._bits != right._bits)
            {
                return false;
            }

            switch (left.Kind)
            {
                case JsonKind.Text:
                    if (
                        !string.Equals(
                            (string)left._reference!,
                            (string)right._reference!,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        return false;
                    }

                    break;
                case JsonKind.Array:
                    var leftItems = (JsonNode[])left._reference!;
                    var rightItems = (JsonNode[])right._reference!;
                    if (leftItems.Length != rightItems.Length)
                    {
                        return false;
                    }

                    for (var i = 0; i < leftItems.Length; i++)
                    {
                        pending.Push((leftItems[i], rightItems[i]));
                    }

                    break;
                case JsonKind.Record:
                    var leftMembers = (KeyValuePair<string, JsonNode>[])left._reference!;
                    var rightMembers = (KeyValuePair<string, JsonNode>[])right._reference!;
                    if (leftMembers.Length != rightMembers.Length)
                    {
                        return false;
                    }

                    for (var i = 0; i < leftMembers.Length; i++)
                    {
                        if (
                            !string.Equals(
                                leftMembers[i].Key,
                                rightMembers[i].Key,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            return false;
                        }

                        pending.Push((leftMembers[i].Value, rightMembers[i].Value));
                    }

                    break;
                default:
                    break;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JsonNode other && Equals(other);

    /// <summary>A hash code of the whole tree, equal for equal trees; it visits the nodes in order and never recurses.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        var pending = new Stack<JsonNode>();
        pending.Push(this);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            hash.Add((int)node.Kind);
            hash.Add(node._bits);
            switch (node.Kind)
            {
                case JsonKind.Text:
                    hash.Add((string)node._reference!, StringComparer.Ordinal);
                    break;
                case JsonKind.Array:
                    var items = (JsonNode[])node._reference!;
                    hash.Add(items.Length);
                    for (var i = items.Length - 1; i >= 0; i--)
                    {
                        pending.Push(items[i]);
                    }

                    break;
                case JsonKind.Record:
                    var members = (KeyValuePair<string, JsonNode>[])node._reference!;
                    hash.Add(members.Length);
                    for (var i = members.Length - 1; i >= 0; i--)
                    {
                        pending.Push(members[i].Value);
                        hash.Add(members[i].Key, StringComparer.Ordinal);
                    }

                    break;
                default:
                    break;
            }
        }

        return hash.ToHashCode();
    }

    private long Expect(JsonKind kind) =>
        Kind == kind
            ? _bits
            : throw new InvalidOperationException($"The value is {Kind}, not {kind}.");
}
