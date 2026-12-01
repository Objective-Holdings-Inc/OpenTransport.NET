using System;
using System.Buffers;

namespace OpenTransport.Serialization;

/// <summary>
/// The object, union and <c>json</c> tree writes of <see cref="JsonWriter"/>. The generated code of an object type
/// opens the object, writes every member in position order with <see cref="WriteMemberName"/> and the writer of the
/// member's kind, and closes it (OT-WIRE-525, OT-WIRE-551: every member is written, a null member as <c>null</c>).
/// </summary>
public ref partial struct JsonWriter
{
    private static ReadOnlySpan<byte> TypeKeyPrefix => "\"$type\":"u8;

    /// <summary>
    /// Writes the name of the member at <paramref name="position"/> and its <c>:</c>; the value follows. The writer
    /// places the comma. The names are the constants of the type's shape, so nothing is escaped or checked here.
    /// </summary>
    /// <param name="shape">The member names of the type.</param>
    /// <param name="position">The position of the member, 0 to <see cref="ObjectShape.Count"/> - 1.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> is not a member of <paramref name="shape"/>.</exception>
    public void WriteMemberName(ObjectShape shape, int position)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position, shape.Count);
        BeginValue();
        var prefix = shape.Prefix(position);
        prefix.CopyTo(_output.GetSpan(prefix.Length));
        _output.Advance(prefix.Length);
        _afterKey = true;
    }

    /// <summary>
    /// Writes the <c>{</c> of a union value and its first entry <c>"$type":"id"</c> (OT-WIRE-530) and opens one level
    /// of nesting; the members of the case follow like those of any object, and <see cref="WriteObjectEnd"/> closes it.
    /// </summary>
    /// <param name="shape">The case ids of the union.</param>
    /// <param name="caseIndex">The index of the case in <paramref name="shape"/>.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/> and nothing written for the 65th level (OT-WIRE-604).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="caseIndex"/> is not a case of <paramref name="shape"/>.</exception>
    public WireReason WriteUnionBegin(UnionShape shape, int caseIndex)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentOutOfRangeException.ThrowIfNegative(caseIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(caseIndex, shape.Count);
        var reason = WriteContainerStart((byte)'{');
        if (reason != WireReason.None)
        {
            return reason;
        }

        BeginValue();
        TypeKeyPrefix.CopyTo(_output.GetSpan(TypeKeyPrefix.Length));
        _output.Advance(TypeKeyPrefix.Length);
        _afterKey = true;
        // The constructor of the shape refused every id that is not well-formed, so this write cannot be refused.
        return WriteString(shape.Id(caseIndex));
    }

    /// <summary>
    /// Writes a <c>json</c> value (OT-WIRE-540, OT-WIRE-541): the tree in the one text of each of its values, the keys
    /// of an object in the order the tree holds them (ascending by UTF-8 bytes). A value the wire cannot carry is
    /// refused where it is met and the bytes of the values before it stay in the output, so the caller discards the
    /// output; the writer must not be used again.
    /// </summary>
    /// <param name="value">The tree. A C# <see langword="null"/> is not a tree: use <see cref="JsonNode.Null"/>.</param>
    /// <returns>
    /// <see cref="WireReason.None"/>, or <see cref="WireReason.NonFinite"/> for NaN or an infinity,
    /// <see cref="WireReason.IntegralDouble"/> for a number that is an integer within <c>int64</c> (zero of either
    /// sign included), <see cref="WireReason.Range"/> for an integral number the text of which would read back as an
    /// integer outside <c>int64</c> (open point S1c-1), <see cref="WireReason.UnpairedSurrogate"/> and
    /// <see cref="WireReason.Depth"/> for the 65th level.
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
                Span<byte> integer = stackalloc byte[JsonNumbers.MaxLength];
                return WriteNumber(integer[..JsonNumbers.FormatInt64(value.AsInteger, integer)]);
            case JsonKind.Number:
                return WriteJsonNumber(value.AsNumber);
            case JsonKind.Text:
                return WriteString(value.AsString);
            case JsonKind.Array:
                reason = WriteArrayStart();
                foreach (var item in value.Items)
                {
                    if (reason != WireReason.None)
                    {
                        return reason;
                    }

                    reason = WriteJsonValue(item);
                }

                if (reason == WireReason.None)
                {
                    WriteArrayEnd();
                }

                return reason;
            default:
                reason = WriteObjectStart();
                var previous = string.Empty;
                var members = value.Members;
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
                    WriteObjectEnd();
                }

                return reason;
        }
    }

    /// <summary>
    /// A number of a <c>json</c> tree. A number that is an integer within <c>int64</c> is an integer value and is never
    /// written as a float (OT-WIRE-541); an integral number beyond <c>int64</c> whose canonical text has no <c>.</c>,
    /// <c>e</c> or <c>E</c> would be read back as an integer and refused, so it is refused here (open point S1c-1).
    /// </summary>
    private WireReason WriteJsonNumber(double value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        var reason = JsonNumbers.FormatBinary64(value, text, out var written);
        if (reason != WireReason.None)
        {
            return reason;
        }

        if (double.IsInteger(value) && value >= -TWO_POW_63 && value < TWO_POW_63)
        {
            return WireReason.IntegralDouble;
        }

        if (text[..written].IndexOfAny((byte)'.', (byte)'e', (byte)'E') < 0)
        {
            return WireReason.Range;
        }

        return WriteNumber(text[..written]);
    }

    private const double TWO_POW_63 = 9223372036854775808.0;
}
