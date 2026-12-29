// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

public static partial class ProtocolCodec
{
    /// <summary>
    /// Writes a <c>PUSH</c> whose <c>value</c> is already encoded in <paramref name="codec"/> (OT-SES-611).
    /// The catalog <c>request</c> of a push is not carried.
    /// </summary>
    /// <param name="codec">The session codec.</param>
    /// <param name="output">The buffer.</param>
    /// <param name="operation">The push operation key.</param>
    /// <param name="value">The encoded response value.</param>
    /// <returns><see cref="WireReason.None"/>, or <see cref="WireReason.Depth"/>.</returns>
    public static WireReason WritePush(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string operation,
        ReadOnlySpan<byte> value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(operation);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Push);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(operation);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (value.Length > 0)
            {
                value.CopyTo(output.GetSpan(value.Length));
                output.Advance(value.Length);
            }

            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Push, 0);
        start = json.WriteString(operation);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Push, 1);
        if (value.Length > 0)
        {
            value.CopyTo(output.GetSpan(value.Length));
            output.Advance(value.Length);
        }

        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>
    /// Reads a <c>PUSH</c>. The value bytes are the encoded response, measured with a bounded structural walk on the
    /// session codec so typed wire values are kept intact for the response reader while enforcing the depth ceiling,
    /// shortest-form headers and envelope bounds (OT-SES-611, OT-SES-613).
    /// </summary>
    /// <param name="codec">The session codec.</param>
    /// <param name="payload">The frame payload.</param>
    /// <param name="value">The push when the read succeeds.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the payload is refused.</returns>
    public static WireReason ReadPush(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Push? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Push);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var operation);
            if (reason != WireReason.None || operation is null)
            {
                return reason == WireReason.None ? WireReason.WrongType : reason;
            }

            var start = reader.Position;
            reason = reader.SkipValue();
            if (reason != WireReason.None)
            {
                return reason;
            }

            var raw = payload.Slice(start, reader.Position - start).ToArray();
            reader.EndContainer();
            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Push(operation, raw);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Push, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonOperation);
        if (begin != WireReason.None || jsonOperation is null)
        {
            return begin == WireReason.None ? WireReason.WrongType : begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Push, 1);
        if (begin != WireReason.None)
        {
            return begin;
        }

        var jsonStart = json.Position;
        begin = json.SkipValue();
        if (begin != WireReason.None)
        {
            return begin;
        }

        var jsonRaw = payload.Slice(jsonStart, json.Position - jsonStart).ToArray();
        begin = json.ReadObjectEnd(ProtocolShapes.Push);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Push(jsonOperation, jsonRaw);
        return WireReason.None;
    }
}
