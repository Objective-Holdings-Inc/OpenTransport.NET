// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace OpenTransport.Serialization;

/// <summary>
/// The object, union and <c>json</c> tree reads of <see cref="MessagePackReader"/>. An object is an <c>array</c> of
/// exactly as many items as the type has members, the member at position <c>i</c> in item <c>i</c> (OT-WIRE-520); the
/// generated code opens it with <see cref="ReadObjectBegin"/>, reads each member with the reader of its kind (a nullable
/// member with <see cref="ReadNullable"/> first) and closes it with <see cref="EndContainer"/>.
/// </summary>
public ref partial struct MessagePackReader
{
    /// <summary>The storage a container read starts with: a count is a claim, so a read grows from here as items are really read.</summary>
    private const int FIRST_CHUNK = 256;

    /// <summary>
    /// Reads the header of an object (OT-WIRE-520, OT-WIRE-521) and opens one level of nesting: an <c>array</c> in its
    /// shortest header of exactly <paramref name="shape"/> items. The members follow in position order, then
    /// <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="shape">The shape of the type; only its member count matters on this wire.</param>
    /// <returns>
    /// <see cref="WireReason.None"/> or the reason the bytes are refused: <see cref="WireReason.WrongType"/> for any token
    /// but an array (a map included), <see cref="WireReason.NullNotAllowed"/> for <c>c0</c>, the header reasons of
    /// <see cref="ReadArrayHeader"/> (<see cref="WireReason.NonShortest"/>, <see cref="WireReason.UnderRead"/> for a count
    /// the bytes cannot hold, <see cref="WireReason.Depth"/>), then <see cref="WireReason.MissingMember"/> for fewer items
    /// and <see cref="WireReason.UnknownMember"/> for more.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is <see langword="null"/>.</exception>
    public WireReason ReadObjectBegin(ObjectShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var reason = ReadArrayHeader(out var count);
        return reason == WireReason.None ? CheckMemberCount(count, shape.Count) : reason;
    }

    /// <summary>
    /// Reads the header and the tag of a union value (OT-WIRE-530, OT-WIRE-531) and opens one level of nesting: an
    /// <c>array</c> whose first item is the tag, the rank of the case id among the ids by UTF-8 bytes, followed by the
    /// members of that case. The members follow in position order, then <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="cases">The case ids of the union.</param>
    /// <param name="caseShapes">The shape of each case's members, in the order of the ids given to <paramref name="cases"/>.</param>
    /// <param name="caseIndex">The index of the case in <paramref name="cases"/> when the read succeeds.</param>
    /// <returns>
    /// <see cref="WireReason.None"/> or the reason the bytes are refused: the header reasons of <see cref="ReadObjectBegin"/>
    /// (<see cref="WireReason.WrongType"/> for a map), <see cref="WireReason.UnionTag"/> for an empty array, a tag that is
    /// not an integer (a string, <c>c0</c>, a negative number included) and a tag that names no case, then
    /// <see cref="WireReason.MissingMember"/> or <see cref="WireReason.UnknownMember"/> for a case array whose length
    /// is not 1 plus the case's members. A tag that is cut, not in its shortest form or <c>c1</c> keeps its own reason.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="cases"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="caseShapes"/> does not hold one shape per case.</exception>
    public WireReason ReadUnionBegin(
        UnionShape cases,
        scoped ReadOnlySpan<ObjectShape> caseShapes,
        out int caseIndex
    )
    {
        caseIndex = 0;
        ArgumentNullException.ThrowIfNull(cases);
        if (caseShapes.Length != cases.Count)
        {
            throw new ArgumentException(
                "There must be one shape for each case.",
                nameof(caseShapes)
            );
        }

        var reason = ReadArrayHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (count == 0)
        {
            return WireReason.UnionTag;
        }

        reason = ReadIntegerToken(out var negative, out var tag);
        if (reason is WireReason.WrongType or WireReason.NullNotAllowed)
        {
            return WireReason.UnionTag;
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        var index = negative ? -1 : cases.IndexOfTag(tag);
        if (index < 0)
        {
            return WireReason.UnionTag;
        }

        reason = CheckMemberCount(count - 1, caseShapes[index].Count);
        if (reason == WireReason.None)
        {
            caseIndex = index;
        }

        return reason;
    }

    /// <summary>
    /// Reads a <c>json</c> value (OT-WIRE-540, OT-WIRE-541): <c>c0</c>, a boolean, an integer of the int family within
    /// <c>int64</c>, a <c>float 64</c>, a <c>str</c>, an <c>array</c> and a <c>map</c> whose keys are <c>str</c>, unique and
    /// ascending by UTF-8 bytes (<see cref="WireReason.DuplicateKey"/>, <see cref="WireReason.UnsortedKey"/>). A float
    /// that is an integer within <c>int64</c> is <see cref="WireReason.IntegralDouble"/>, one outside it (a whole number
    /// of magnitude 2^63 or more, which no writer writes, OT-WIRE-542) <see cref="WireReason.Range"/>, NaN and the infinities <see cref="WireReason.NonFinite"/>, and every other token
    /// (<c>bin</c>, an ext, <c>float 32</c>) <see cref="WireReason.WrongType"/>. The tree is nested at most 64 levels with
    /// the slot's own (<see cref="WireReason.Depth"/>).
    /// </summary>
    /// <param name="value">The tree when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the bytes are refused.</returns>
    public WireReason ReadJsonValue(out JsonNode? value)
    {
        value = null;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        WireReason reason;
        switch (_input[_position])
        {
            case NIL:
                _position++;
                value = JsonNode.Null;
                return WireReason.None;
            case FALSE or TRUE:
                reason = ReadBoolean(out var boolean);
                value = JsonNode.FromBoolean(boolean);
                return reason;
            case FLOAT64:
                reason = ReadBinary64(out var number);
                if (reason == WireReason.None)
                {
                    reason = JsonNode.CheckNumber(number);
                    value = reason == WireReason.None ? JsonNode.FromNumber(number) : null;
                }

                return reason;
            case (>= 0xa0 and <= 0xbf) or 0xd9 or 0xda or 0xdb:
                reason = ReadString(out var text);
                value = reason == WireReason.None ? JsonNode.FromString(text.ToString()) : null;
                return reason;
            case (>= 0x90 and <= 0x9f) or 0xdc or 0xdd:
                return ReadJsonArray(out value);
            case (>= 0x80 and <= 0x8f) or 0xde or 0xdf:
                return ReadJsonObject(out value);
            default:
                reason = ReadInt64(out var integer);
                value = reason == WireReason.None ? JsonNode.FromInteger(integer) : null;
                return reason;
        }
    }

    /// <summary>A case or object array must hold exactly the members of its type (OT-WIRE-521): fewer is <c>missing-member</c>, more <c>unknown-member</c>.</summary>
    private static WireReason CheckMemberCount(int actual, int expected) =>
        actual == expected ? WireReason.None
        : actual < expected ? WireReason.MissingMember
        : WireReason.UnknownMember;

    private WireReason ReadJsonArray(out JsonNode? value)
    {
        value = null;
        var reason = ReadArrayHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        // The count is a claim, bounded only by the bytes left in the whole body; storage grows as items are read.
        var items = count == 0 ? [] : new JsonNode[Math.Min(count, FIRST_CHUNK)];
        for (var i = 0; i < count; i++)
        {
            reason = ReadJsonValue(out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (i == items.Length)
            {
                Array.Resize(ref items, (int)Math.Min(count, 2L * items.Length));
            }

            items[i] = item!;
        }

        EndContainer();
        value = JsonNode.FromItems(items);
        return WireReason.None;
    }

    private WireReason ReadJsonObject(out JsonNode? value)
    {
        value = null;
        var reason = ReadMapHeader(out var count);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var members =
            count == 0 ? [] : new KeyValuePair<string, JsonNode>[Math.Min(count, FIRST_CHUNK)];
        WireString previous = default;
        for (var i = 0; i < count; i++)
        {
            reason = ReadMapKey(i, previous, out var key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ReadJsonValue(out var member);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (i == members.Length)
            {
                Array.Resize(ref members, (int)Math.Min(count, 2L * members.Length));
            }

            members[i] = new KeyValuePair<string, JsonNode>(key.ToString(), member!);
            previous = key;
        }

        EndContainer();
        value = JsonNode.FromOrderedMembers(members);
        return WireReason.None;
    }

    /// <summary>
    /// Consumes one complete MessagePack wire value of any kind without building a tree, enforcing shortest-form
    /// headers (including <c>ext8</c>/<c>ext16</c>/<c>ext32</c>), <c>0xc1</c> rejection, UTF-8 strings, bounds and the
    /// container depth ceiling (<see cref="WireLimits.MAX_DEPTH"/>).
    /// </summary>
    internal WireReason SkipValue()
    {
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var marker = _input[_position];
        if (marker is <= 0x7f or >= 0xe0 or NIL or FALSE or TRUE)
        {
            _position++;
            return WireReason.None;
        }

        switch (marker)
        {
            case NEVER_USED:
                return WireReason.Syntax;
            case >= 0x80 and <= 0x8f:
            case 0xde:
            case 0xdf:
            {
                var reason = ReadMapHeader(out var count);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                for (var i = 0; i < count; i++)
                {
                    reason = SkipValue();
                    if (reason != WireReason.None)
                    {
                        return reason;
                    }

                    reason = SkipValue();
                    if (reason != WireReason.None)
                    {
                        return reason;
                    }
                }

                EndContainer();
                return WireReason.None;
            }
            case >= 0x90 and <= 0x9f:
            case 0xdc:
            case 0xdd:
            {
                var reason = ReadArrayHeader(out var count);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                for (var i = 0; i < count; i++)
                {
                    reason = SkipValue();
                    if (reason != WireReason.None)
                    {
                        return reason;
                    }
                }

                EndContainer();
                return WireReason.None;
            }
            case >= 0xa0 and <= 0xbf:
            case 0xd9:
            case 0xda:
            case 0xdb:
                return ReadStringPayload(out _);
            case 0xc4:
            case 0xc5:
            case 0xc6:
                return ReadBytes(out _);
            case 0xc7:
                return SkipExt(width: 1);
            case 0xc8:
                return SkipExt(width: 2);
            case 0xc9:
                return SkipExt(width: 4);
            case FLOAT32:
                if (Remaining < 5)
                {
                    return WireReason.UnderRead;
                }

                _position += 5;
                return WireReason.None;
            case FLOAT64:
                if (Remaining < 9)
                {
                    return WireReason.UnderRead;
                }

                _position += 9;
                return WireReason.None;
            case >= 0xd4 and <= 0xd8:
            {
                var total = 2 + (1 << (marker - 0xd4));
                if (Remaining < total)
                {
                    return WireReason.UnderRead;
                }

                _position += total;
                return WireReason.None;
            }
            default:
                return ReadIntegerToken(out _, out _);
        }
    }

    private WireReason SkipExt(int width)
    {
        var headerLength = 1 + width + 1; // marker + length + ext type
        var rest = _input[_position..];
        if (rest.Length < headerLength)
        {
            return WireReason.UnderRead;
        }

        var length = width switch
        {
            1 => (uint)rest[1],
            2 => BinaryPrimitives.ReadUInt16BigEndian(rest[1..]),
            _ => BinaryPrimitives.ReadUInt32BigEndian(rest[1..]),
        };
        if (
            (width == 1 && length is 1 or 2 or 4 or 8 or 16)
            || (width == 2 && length <= byte.MaxValue)
            || (width == 4 && length <= ushort.MaxValue)
        )
        {
            return WireReason.NonShortest;
        }

        _position += headerLength;
        if (length > (uint)Remaining)
        {
            return WireReason.UnderRead;
        }

        _position += (int)length;
        return WireReason.None;
    }
}
