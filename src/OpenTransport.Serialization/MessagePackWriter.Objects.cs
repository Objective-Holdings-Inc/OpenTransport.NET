// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Serialization;

/// <summary>
/// The object, union and <c>json</c> tree writes of <see cref="MessagePackWriter"/>. The generated code of an object
/// type opens the array with <see cref="WriteObjectBegin"/>, writes every member in position order with the writer of
/// its kind (a null member as <see cref="WriteNull"/>) and closes it with <see cref="EndContainer"/> (OT-WIRE-520,
/// OT-WIRE-551: every member is written, nothing names a member, no position is left empty).
/// </summary>
public ref partial struct MessagePackWriter
{
    /// <summary>
    /// Writes the header of an object (OT-WIRE-520): an <c>array</c> in its shortest form of exactly
    /// <paramref name="shape"/> items, and opens one level of nesting. Write each member, then call <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="shape">The shape of the type; only its member count matters on this wire.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-604).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is <see langword="null"/>.</exception>
    public WireReason WriteObjectBegin(ObjectShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        return WriteArrayHeader(shape.Count);
    }

    /// <summary>
    /// Writes the header and the tag of a union value (OT-WIRE-530): an <c>array</c> of 1 plus the members of the case,
    /// whose first item is the tag, the rank of the case id among the ids by UTF-8 bytes, as an unsigned integer in its
    /// shortest form. Opens one level of nesting; write the members of the case, then call <see cref="EndContainer"/>.
    /// </summary>
    /// <param name="cases">The case ids of the union.</param>
    /// <param name="caseIndex">The index of the case in <paramref name="cases"/>.</param>
    /// <param name="caseShape">The shape of the case's members.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-604).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cases"/> or <paramref name="caseShape"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="caseIndex"/> is not a case of <paramref name="cases"/>.</exception>
    public WireReason WriteUnionBegin(UnionShape cases, int caseIndex, ObjectShape caseShape)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(caseShape);
        ArgumentOutOfRangeException.ThrowIfNegative(caseIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(caseIndex, cases.Count);
        var reason = WriteArrayHeader(1 + caseShape.Count);
        if (reason == WireReason.None)
        {
            WriteUnsigned((ulong)cases.Tag(caseIndex));
        }

        return reason;
    }

    /// <summary>
    /// Writes a <c>json</c> value (OT-WIRE-540, OT-WIRE-541): the tree in the one form of each of its values, the keys
    /// of an object in the order the tree holds them (ascending by UTF-8 bytes). A value the wire cannot carry is
    /// refused where it is met and the bytes of the values before it stay in the output, so the caller discards the
    /// output; the writer must not be used again.
    /// </summary>
    /// <param name="value">The tree. A C# <see langword="null"/> is not a tree: use <see cref="JsonNode.Null"/>.</param>
    /// <returns>
    /// <see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN or an infinity,
    /// <see cref="WireReason.IntegralDouble"/> for a number that is an integer within <c>int64</c> (zero of either
    /// sign included), <see cref="WireReason.Range"/> for a whole number of magnitude 2^63 or more (OT-WIRE-542),
    /// <see cref="WireReason.UnpairedSurrogate"/> and <see cref="WireReason.Depth"/> for the 65th level.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public WireReason WriteJsonValue(JsonNode value)
    {
        ArgumentNullException.ThrowIfNull(value);
        WireReason reason;
        switch (value.Kind)
        {
            case JsonKind.Null:
                WriteNull();
                return WireReason.None;
            case JsonKind.Boolean:
                WriteBoolean(value.AsBoolean);
                return WireReason.None;
            case JsonKind.WholeNumber:
                WriteInt64(value.AsInteger);
                return WireReason.None;
            case JsonKind.Number:
                reason = JsonNode.CheckNumber(value.AsNumber);
                return reason == WireReason.None ? WriteBinary64(value.AsNumber) : reason;
            case JsonKind.Text:
                return WriteString(value.AsString);
            case JsonKind.Array:
                var items = value.Items;
                reason = WriteArrayHeader(items.Length);
                for (var i = 0; i < items.Length && reason == WireReason.None; i++)
                {
                    reason = WriteJsonValue(items[i]);
                }

                if (reason == WireReason.None)
                {
                    EndContainer();
                }

                return reason;
            default:
                var members = value.Members;
                reason = WriteMapHeader(members.Length);
                var previous = string.Empty;
                for (var i = 0; i < members.Length && reason == WireReason.None; i++)
                {
                    reason = WriteMapKey(i, previous, members[i].Key);
                    if (reason == WireReason.None)
                    {
                        reason = WriteJsonValue(members[i].Value);
                    }

                    previous = members[i].Key;
                }

                if (reason == WireReason.None)
                {
                    EndContainer();
                }

                return reason;
        }
    }
}
