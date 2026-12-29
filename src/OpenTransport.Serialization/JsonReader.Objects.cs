// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Serialization;

/// <summary>
/// The object, union and <c>json</c> tree reads of <see cref="JsonReader"/>. An object is read member by member in
/// the order of its <see cref="ObjectShape"/>: the generated code of the type asks for the name of each member in
/// turn and reads its value with the reader of the member's kind, then closes the object.
/// </summary>
public ref partial struct JsonReader
{
    private static ReadOnlySpan<byte> TypeKey => "$type"u8;

    /// <summary>
    /// Reads the <c>{</c> of an object type or a union case's members and opens one level of nesting (OT-WIRE-526).
    /// The members follow with <see cref="ReadMemberName"/> and the object is closed with <see cref="ReadObjectEnd"/>.
    /// </summary>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused: <see cref="WireReason.WrongType"/> for any token but an object (an array included), <see cref="WireReason.NullNotAllowed"/> for <c>null</c>, <see cref="WireReason.Depth"/> for the 65th level (OT-WIRE-600).</returns>
    public WireReason ReadObjectBegin()
    {
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)'{')
        {
            return OtherToken(_input[_position]);
        }

        if (_depth >= WireLimits.MAX_DEPTH)
        {
            return WireReason.Depth;
        }

        _position++;
        _depth++;
        _hasEntries &= ~(1UL << (_depth - 1));
        return WireReason.None;
    }

    /// <summary>
    /// Reads the separator and the name of the member expected at <paramref name="position"/>, and the <c>:</c> after
    /// it; the value follows. The text is judged entry by entry as OT-WIRE-526 says: a name the type does not declare
    /// is <c>unknown-member</c> (a name that differs only in case included), a declared name at a lower position is
    /// <c>duplicate-key</c>, at a higher one <c>member-order</c>; an object that ends here has lost the member
    /// (<c>missing-member</c>); a name with an escape is <c>escaped-name</c> (OT-WIRE-023). The first fault in the text
    /// decides.
    /// </summary>
    /// <param name="shape">The member names of the type.</param>
    /// <param name="position">The position of the member, 0 to <see cref="ObjectShape.Count"/> - 1, in the order of the generated code.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> is not a member of <paramref name="shape"/>.</exception>
    /// <exception cref="InvalidOperationException">No object is open.</exception>
    public WireReason ReadMemberName(ObjectShape shape, int position)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position, shape.Count);
        var bit = EntryBit();
        var reason = BeginEntry(bit);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var prefix = shape.Prefix(position);
        if (_input[_position..].StartsWith(prefix))
        {
            _position += prefix.Length;
            _hasEntries |= bit;
            return WireReason.None;
        }

        reason = ReadNameToken(out var name);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var index = shape.IndexOf(name);
        if (index < 0)
        {
            return WireReason.UnknownMember;
        }

        if (index != position)
        {
            return index < position ? WireReason.DuplicateKey : WireReason.MemberOrder;
        }

        reason = ReadColon();
        if (reason == WireReason.None)
        {
            _hasEntries |= bit;
        }

        return reason;
    }

    /// <summary>
    /// Closes an object after its last member: reads the <c>}</c> and closes the level of nesting. An entry after the
    /// last member is a refusal named by its name: <c>unknown-member</c> or <c>duplicate-key</c> (OT-WIRE-526).
    /// </summary>
    /// <param name="shape">The member names of the type.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
    /// <exception cref="InvalidOperationException">No object is open.</exception>
    public WireReason ReadObjectEnd(ObjectShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var bit = EntryBit();
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var next = _input[_position];
        if (next == (byte)'}')
        {
            _position++;
            _depth--;
            return WireReason.None;
        }

        if ((_hasEntries & bit) != 0)
        {
            if (next != (byte)',')
            {
                return WireReason.Syntax;
            }

            _position++;
        }

        var reason = ReadNameToken(out var name);
        if (reason != WireReason.None)
        {
            return reason;
        }

        return shape.IndexOf(name) < 0 ? WireReason.UnknownMember : WireReason.DuplicateKey;
    }

    /// <summary>
    /// Reads the <c>{</c> of a union value, its first entry <c>"$type":"id"</c> and the case id (OT-WIRE-530,
    /// OT-WIRE-531), and opens one level of nesting. The members of the case follow with <see cref="ReadMemberName"/>
    /// and the case's own <see cref="ObjectShape"/>, and <see cref="ReadObjectEnd"/> closes the object.
    /// </summary>
    /// <param name="shape">The case ids of the union.</param>
    /// <param name="caseIndex">The index of the case in <paramref name="shape"/> when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused: <see cref="WireReason.UnionTag"/> for an object whose first key is not <c>$type</c>, an empty object, or a case id the union does not declare; <see cref="WireReason.WrongType"/> for a <c>$type</c> that is not a string.</returns>
    public WireReason ReadUnionBegin(UnionShape shape, out int caseIndex)
    {
        ArgumentNullException.ThrowIfNull(shape);
        caseIndex = 0;
        var reason = ReadObjectBegin();
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] == (byte)'}')
        {
            return WireReason.UnionTag;
        }

        reason = ReadNameToken(out var name);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (!name.SequenceEqual(TypeKey))
        {
            return WireReason.UnionTag;
        }

        reason = ReadColon();
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = ReadString(out var id);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var index = shape.IndexOf(id);
        if (index < 0)
        {
            return WireReason.UnionTag;
        }

        caseIndex = index;
        _hasEntries |= EntryBit();
        return WireReason.None;
    }

    /// <summary>
    /// Reads a <c>json</c> value (OT-WIRE-540, OT-WIRE-541): null, a boolean, a string, an array, an object whose keys
    /// are unique and ascending by UTF-8 bytes (<c>duplicate-key</c>, <c>unsorted-key</c>), and a number: the canonical
    /// integer text of an <c>int64</c>, or the canonical text of a <c>binary64</c> (a token with <c>.</c>, <c>e</c> or
    /// <c>E</c>) that <see cref="JsonNumbers.ParseBinary64"/> accepts. The tree is nested at most 64 levels with the
    /// slot's own (<c>depth</c>).
    /// </summary>
    /// <param name="value">The tree when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the text is refused.</returns>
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
            case (byte)'n':
                reason = ReadNullable(out var isNull);
                value = isNull ? JsonNode.Null : null;
                return reason;
            case (byte)'t' or (byte)'f':
                reason = ReadBoolean(out var boolean);
                value = reason == WireReason.None ? JsonNode.FromBoolean(boolean) : null;
                return reason;
            case (byte)'"':
                reason = ReadString(out var text);
                value = reason == WireReason.None ? JsonNode.FromString(text.ToString()) : null;
                return reason;
            case (byte)'-' or (>= (byte)'0' and <= (byte)'9'):
                reason = ReadNumber(out var token);
                return reason == WireReason.None ? ParseJsonNumber(token, out value) : reason;
            case (byte)'[':
                return ReadJsonArray(out value);
            case (byte)'{':
                return ReadJsonObject(out value);
            default:
                return WireReason.Syntax;
        }
    }

    /// <summary>The bit of the object that is open now in the entry bookkeeping.</summary>
    private readonly ulong EntryBit() =>
        _depth == 0
            ? throw new InvalidOperationException("No object is open.")
            : 1UL << (_depth - 1);

    /// <summary>Consumes the separator before an entry; an object that ends instead has lost a member.</summary>
    private WireReason BeginEntry(ulong bit)
    {
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        var next = _input[_position];
        if ((_hasEntries & bit) == 0)
        {
            return next == (byte)'}' ? WireReason.MissingMember : WireReason.None;
        }

        if (next == (byte)',')
        {
            _position++;
            return WireReason.None;
        }

        return next == (byte)'}' ? WireReason.MissingMember : WireReason.Syntax;
    }

    private WireReason ReadJsonArray(out JsonNode? value)
    {
        value = null;
        var reason = ReadArrayStart(out var hasItems);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var items = new List<JsonNode>();
        while (hasItems)
        {
            reason = ReadJsonValue(out var item);
            if (reason != WireReason.None)
            {
                return reason;
            }

            items.Add(item!);
            reason = ReadArrayNext(out hasItems);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        value = JsonNode.FromItems(items.ToArray());
        return WireReason.None;
    }

    private WireReason ReadJsonObject(out JsonNode? value)
    {
        value = null;
        var reason = ReadObjectStart(out var hasEntries);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var members = new List<KeyValuePair<string, JsonNode>>();
        WireString previous = default;
        for (var index = 0; hasEntries; index++)
        {
            reason = ReadMapKey(index, previous, out var key);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ReadJsonValue(out var member);
            if (reason != WireReason.None)
            {
                return reason;
            }

            members.Add(new KeyValuePair<string, JsonNode>(key.ToString(), member!));
            previous = key;
            reason = ReadObjectNext(out hasEntries);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        value = JsonNode.FromOrderedMembers(members.ToArray());
        return WireReason.None;
    }

    /// <summary>
    /// A number of a <c>json</c> tree. A token without <c>.</c>, <c>e</c> and <c>E</c> is an integer (OT-WIRE-541: a
    /// float that holds an integer within <c>int64</c> is written as one, so <c>1.0</c> is never read as a float);
    /// any other token is a <c>binary64</c>, whose canonical text never reads as an integer within <c>int64</c>, so the
    /// <c>integral-double</c> check of a MessagePack reader has nothing to find here (open point S1c-2). A whole number of
    /// magnitude 2^63 or more has an exponent from 1e21 up (<c>1e+21</c>): no writer writes it (OT-WIRE-542), so the
    /// reader refuses it (<c>range</c>) and every accepted text is written back as it was (OT-WIRE-001, open point S1c-10).
    /// </summary>
    private static WireReason ParseJsonNumber(ReadOnlySpan<byte> token, out JsonNode? value)
    {
        value = null;
        if (token.IndexOfAny((byte)'.', (byte)'e', (byte)'E') >= 0)
        {
            var reason = JsonNumbers.ParseBinary64(token, out var number);
            if (reason == WireReason.None)
            {
                reason = JsonNode.CheckNumber(number);
                value = reason == WireReason.None ? JsonNode.FromNumber(number) : null;
            }

            return reason;
        }

        var integerReason = JsonNumbers.ParseInt64(token, out var integer);
        value = integerReason == WireReason.None ? JsonNode.FromInteger(integer) : null;
        return integerReason;
    }

    /// <summary>Reads the name of an entry: a string whose first byte is the opening quote (any other byte is not JSON) and that holds no escape.</summary>
    private WireReason ReadNameToken(out ReadOnlySpan<byte> name)
    {
        name = default;
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        return _input[_position] != (byte)'"'
            ? WireReason.Syntax
            : ReadStringToken(out name, out _, isName: true);
    }

    /// <summary>Reads the <c>:</c> after a name.</summary>
    private WireReason ReadColon()
    {
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        if (_input[_position] != (byte)':')
        {
            return WireReason.Syntax;
        }

        _position++;
        return WireReason.None;
    }

    /// <summary>
    /// Consumes one complete RFC 8259 JSON value without whitespace or <c>json</c>-kind number/key-order limits,
    /// enforcing well-formed strings/escapes/UTF-8, valid number grammar, bounds and the container depth ceiling
    /// (<see cref="WireLimits.MAX_DEPTH"/>).
    /// </summary>
    internal WireReason SkipValue()
    {
        if (_position == _input.Length)
        {
            return WireReason.UnderRead;
        }

        switch (_input[_position])
        {
            case (byte)'n':
                return ReadNullable(out _);
            case (byte)'t' or (byte)'f':
                return ReadBoolean(out _);
            case (byte)'"':
                return ReadStringToken(out _, out _, isName: false, allowNonCanonicalEscapes: true);
            case (byte)'-' or (>= (byte)'0' and <= (byte)'9'):
            {
                var reason = ReadNumber(out var token);
                return reason == WireReason.None
                    ? JsonNumberToken.Scan(token, int.MaxValue, out _)
                    : reason;
            }
            case (byte)'[':
                return SkipJsonArray();
            case (byte)'{':
                return SkipJsonObject();
            default:
                return WireReason.Syntax;
        }
    }

    private WireReason SkipJsonArray()
    {
        var reason = ReadContainerStart((byte)'[', (byte)']', out var hasItems);
        if (reason != WireReason.None)
        {
            return reason;
        }

        while (hasItems)
        {
            reason = SkipValue();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ReadContainerNext((byte)']', out hasItems);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        return WireReason.None;
    }

    private WireReason SkipJsonObject()
    {
        var reason = ReadContainerStart((byte)'{', (byte)'}', out var hasEntries);
        if (reason != WireReason.None)
        {
            return reason;
        }

        while (hasEntries)
        {
            if (_position == _input.Length)
            {
                return WireReason.UnderRead;
            }

            if (_input[_position] != (byte)'"')
            {
                return WireReason.Syntax;
            }

            reason = ReadStringToken(out _, out _, isName: false, allowNonCanonicalEscapes: true);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ReadColon();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = SkipValue();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ReadContainerNext((byte)'}', out hasEntries);
            if (reason != WireReason.None)
            {
                return reason;
            }
        }

        return WireReason.None;
    }
}
