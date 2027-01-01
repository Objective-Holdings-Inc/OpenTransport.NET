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
    /// Writes the payload of the frame that carries <paramref name="value"/> (spec/session.md OT-SES-113, OT-SES-114).
    /// A <see cref="FilePart.Head"/> is the <c>FileHead</c> object of a <c>MESSAGE</c> in <paramref name="codec"/>. A
    /// <see cref="FilePart.Chunk"/> is its bytes unchanged, the payload of a <c>DATA</c>, the same in both codecs. The
    /// caller writes the frame: <c>DATA</c> for a chunk, <c>MESSAGE</c> for a head.
    /// Callers enforce semantic rules (non-empty chunk, non-negative length, allowed media type, valid file name).
    /// </summary>
    /// <param name="codec">The session codec.</param>
    /// <param name="output">The buffer writer.</param>
    /// <param name="value">The <see cref="FilePart"/> value to write.</param>
    /// <returns><see cref="WireReason.None"/> or a write refusal reason.</returns>
    public static WireReason WriteFilePart(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        FilePart value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);

        if (value is FilePart.Chunk chunk)
        {
            if (!chunk.Data.IsEmpty)
            {
                chunk.Data.Span.CopyTo(output.GetSpan(chunk.Data.Length));
                output.Advance(chunk.Data.Length);
            }

            return WireReason.None;
        }

        if (value is not FilePart.Head head)
        {
            return WireReason.WrongType;
        }

        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.FileHead);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (head.ContentLength is { } length)
            {
                writer.WriteInt64(length);
            }
            else
            {
                writer.WriteNull();
            }

            reason = writer.WriteString(head.ContentType);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (head.FileName is { } fileName)
            {
                reason = writer.WriteString(fileName);
                if (reason != WireReason.None)
                {
                    return reason;
                }
            }
            else
            {
                writer.WriteNull();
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

        json.WriteMemberName(ProtocolShapes.FileHead, 0);
        if (head.ContentLength is { } jsonLength)
        {
            json.WriteInt64(jsonLength);
        }
        else
        {
            json.WriteNull();
        }

        json.WriteMemberName(ProtocolShapes.FileHead, 1);
        start = json.WriteString(head.ContentType);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.FileHead, 2);
        if (head.FileName is { } jsonFileName)
        {
            start = json.WriteString(jsonFileName);
            if (start != WireReason.None)
            {
                return start;
            }
        }
        else
        {
            json.WriteNull();
        }

        json.WriteObjectEnd();
        return WireReason.None;
    }

    /// <summary>
    /// Reads the <c>FileHead</c> object of a <c>MESSAGE</c> payload as a <see cref="FilePart.Head"/> in
    /// <paramref name="codec"/> (spec/session.md OT-SES-113). Wire shape only; callers enforce OT-SES-325 semantic checks
    /// (<c>file-name</c>, media type allowlist, byte and count limits). A <c>DATA</c> payload is not read here: it is the raw
    /// bytes of a chunk (OT-SES-114), and the caller makes the <see cref="FilePart.Chunk"/> from it.
    /// </summary>
    /// <param name="codec">The session codec.</param>
    /// <param name="payload">The frame payload bytes.</param>
    /// <param name="value">The decoded <see cref="FilePart.Head"/> on success.</param>
    /// <returns><see cref="WireReason.None"/> or the reason the wire value is refused.</returns>
    public static WireReason ReadFilePart(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out FilePart? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.FileHead);
            if (reason != WireReason.None)
            {
                return reason;
            }

            long? contentLength = null;
            reason = reader.ReadNullable(out var lengthIsNull);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (!lengthIsNull)
            {
                reason = reader.ReadInt64(out var parsedLength);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                contentLength = parsedLength;
            }

            reason = ProtocolText.ReadString(ref reader, out var contentType);
            if (reason != WireReason.None || contentType is null)
            {
                return reason == WireReason.None ? WireReason.WrongType : reason;
            }

            string? fileName = null;
            reason = reader.ReadNullable(out var nameIsNull);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (!nameIsNull)
            {
                reason = ProtocolText.ReadString(ref reader, out fileName);
                if (reason != WireReason.None || fileName is null)
                {
                    return reason == WireReason.None ? WireReason.WrongType : reason;
                }
            }

            reader.EndContainer();
            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new FilePart.Head(contentLength, contentType, fileName);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.FileHead, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        long? jsonLength = null;
        begin = json.ReadNullable(out var jsonLengthIsNull);
        if (begin != WireReason.None)
        {
            return begin;
        }

        if (!jsonLengthIsNull)
        {
            begin = json.ReadInt64(out var parsedJsonLength);
            if (begin != WireReason.None)
            {
                return begin;
            }

            jsonLength = parsedJsonLength;
        }

        begin = json.ReadMemberName(ProtocolShapes.FileHead, 1);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonContentType);
        if (begin != WireReason.None || jsonContentType is null)
        {
            return begin == WireReason.None ? WireReason.WrongType : begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.FileHead, 2);
        if (begin != WireReason.None)
        {
            return begin;
        }

        string? jsonFileName = null;
        begin = json.ReadNullable(out var jsonNameIsNull);
        if (begin != WireReason.None)
        {
            return begin;
        }

        if (!jsonNameIsNull)
        {
            begin = ProtocolText.ReadString(ref json, out jsonFileName);
            if (begin != WireReason.None || jsonFileName is null)
            {
                return begin == WireReason.None ? WireReason.WrongType : begin;
            }
        }

        begin = json.ReadObjectEnd(ProtocolShapes.FileHead);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new FilePart.Head(jsonLength, jsonContentType, jsonFileName);
        return WireReason.None;
    }
}
