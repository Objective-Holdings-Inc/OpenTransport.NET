// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// Strict codecs of the protocol objects of spec/session.md section 3.3. Payloads are one value in the session codec
/// (OT-SES-103); bytes after the value are <see cref="WireReason.TrailingBytes"/> on MessagePack and
/// <see cref="WireReason.Syntax"/> on JSON.
/// </summary>
public static partial class ProtocolCodec
{
    /// <summary>Writes a <see cref="Hello"/>.</summary>
    public static WireReason WriteHello(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Hello value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Hello);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(value.Version);
            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Hello, 0);
        var written = json.WriteString(value.Version);
        json.WriteObjectEnd();
        return written;
    }

    /// <summary>Reads a <see cref="Hello"/>.</summary>
    public static WireReason ReadHello(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Hello? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Hello);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var version);
            reader.EndContainer();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Hello(version!);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Hello, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonVersion);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(ProtocolShapes.Hello);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Hello(jsonVersion!);
        return WireReason.None;
    }

    /// <summary>Writes an <see cref="Authenticate"/>.</summary>
    public static WireReason WriteAuthenticate(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Authenticate value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Authenticate);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (value.Token is null)
            {
                writer.WriteNull();
            }
            else
            {
                reason = writer.WriteString(value.Token);
            }

            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Authenticate, 0);
        WireReason tokenReason;
        if (value.Token is null)
        {
            json.WriteNull();
            tokenReason = WireReason.None;
        }
        else
        {
            tokenReason = json.WriteString(value.Token);
        }

        json.WriteObjectEnd();
        return tokenReason;
    }

    /// <summary>Reads an <see cref="Authenticate"/>.</summary>
    public static WireReason ReadAuthenticate(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Authenticate? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Authenticate);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadNullable(out var isNull);
            string? token = null;
            if (reason == WireReason.None && !isNull)
            {
                reason = ProtocolText.ReadString(ref reader, out token);
            }

            reader.EndContainer();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Authenticate(token);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Authenticate, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadNullable(out var jsonNull);
        string? jsonToken = null;
        if (begin == WireReason.None && !jsonNull)
        {
            begin = ProtocolText.ReadString(ref json, out jsonToken);
        }

        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(ProtocolShapes.Authenticate);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Authenticate(jsonToken);
        return WireReason.None;
    }

    /// <summary>Writes an <see cref="Authenticated"/>.</summary>
    public static WireReason WriteAuthenticated(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Authenticated value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        return WriteDurationObject(
            codec,
            output,
            ProtocolShapes.Authenticated,
            value.ExpiresInMicroseconds
        );
    }

    /// <summary>Reads an <see cref="Authenticated"/>.</summary>
    public static WireReason ReadAuthenticated(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Authenticated? value
    )
    {
        value = null;
        var reason = ReadDurationObject(
            codec,
            payload,
            ProtocolShapes.Authenticated,
            out var microseconds
        );
        if (reason != WireReason.None)
        {
            return reason;
        }

        value = new Authenticated(microseconds);
        return WireReason.None;
    }

    /// <summary>Writes a <see cref="Refresh"/>.</summary>
    public static WireReason WriteRefresh(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Refresh value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Refresh);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(value.Token);
            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Refresh, 0);
        var written = json.WriteString(value.Token);
        json.WriteObjectEnd();
        return written;
    }

    /// <summary>Reads a <see cref="Refresh"/>.</summary>
    public static WireReason ReadRefresh(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Refresh? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Refresh);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var token);
            reader.EndContainer();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Refresh(token!);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Refresh, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonToken);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(ProtocolShapes.Refresh);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Refresh(jsonToken!);
        return WireReason.None;
    }

    /// <summary>Writes a <see cref="Refreshed"/>.</summary>
    public static WireReason WriteRefreshed(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Refreshed value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        return WriteDurationObject(
            codec,
            output,
            ProtocolShapes.Refreshed,
            value.ExpiresInMicroseconds
        );
    }

    /// <summary>Reads a <see cref="Refreshed"/>.</summary>
    public static WireReason ReadRefreshed(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Refreshed? value
    )
    {
        value = null;
        var reason = ReadDurationObject(
            codec,
            payload,
            ProtocolShapes.Refreshed,
            out var microseconds
        );
        if (reason != WireReason.None)
        {
            return reason;
        }

        value = new Refreshed(microseconds);
        return WireReason.None;
    }

    /// <summary>Writes a <see cref="Problem"/>.</summary>
    /// <remarks>
    /// The writer is a codec and judges nothing: a server writes the problem of a handler through
    /// <see cref="OperationCall.WriteProblemAsync"/>, which answers one whose type OT-SES-412 reserves or whose status
    /// is outside OT-SES-401 with 500 <c>internal-error</c>; a server never sends the two local types.
    /// </remarks>
    public static WireReason WriteProblem(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Problem value
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(ProtocolShapes.Problem);
            if (reason != WireReason.None)
            {
                return reason;
            }

            if (value.Detail is null)
            {
                writer.WriteNull();
            }
            else
            {
                reason = writer.WriteString(value.Detail);
                if (reason != WireReason.None)
                {
                    return reason;
                }
            }

            reason = writer.WriteArrayHeader(value.Errors.Count);
            if (reason != WireReason.None)
            {
                return reason;
            }

            foreach (var error in value.Errors)
            {
                reason = writer.WriteObjectBegin(ProtocolShapes.ProblemError);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                reason = writer.WriteString(error.Message);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                reason = writer.WriteString(error.Path);
                writer.EndContainer();
                if (reason != WireReason.None)
                {
                    return reason;
                }
            }

            writer.EndContainer();
            writer.WriteInt32(value.Status);
            reason = writer.WriteString(value.Title);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = writer.WriteString(value.Type);
            writer.EndContainer();
            return reason;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Problem, 0);
        if (value.Detail is null)
        {
            json.WriteNull();
        }
        else
        {
            start = json.WriteString(value.Detail);
            if (start != WireReason.None)
            {
                return start;
            }
        }

        json.WriteMemberName(ProtocolShapes.Problem, 1);
        start = json.WriteArrayStart();
        if (start != WireReason.None)
        {
            return start;
        }

        foreach (var error in value.Errors)
        {
            start = json.WriteObjectStart();
            if (start != WireReason.None)
            {
                return start;
            }

            json.WriteMemberName(ProtocolShapes.ProblemError, 0);
            start = json.WriteString(error.Message);
            if (start != WireReason.None)
            {
                return start;
            }

            json.WriteMemberName(ProtocolShapes.ProblemError, 1);
            start = json.WriteString(error.Path);
            if (start != WireReason.None)
            {
                return start;
            }

            json.WriteObjectEnd();
        }

        json.WriteArrayEnd();
        json.WriteMemberName(ProtocolShapes.Problem, 2);
        json.WriteInt32(value.Status);
        json.WriteMemberName(ProtocolShapes.Problem, 3);
        start = json.WriteString(value.Title);
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(ProtocolShapes.Problem, 4);
        start = json.WriteString(value.Type);
        json.WriteObjectEnd();
        return start;
    }

    /// <summary>Reads a <see cref="Problem"/>.</summary>
    /// <remarks>
    /// The reader is a codec and judges nothing about the meaning: a client that reads a problem a peer wrote keeps it only
    /// when <see cref="Problem.HasAllowedStatus"/> is true, as a status outside OT-SES-401 or a reserved local type
    /// (OT-SES-412) is refused with the reason <c>range</c> (OT-SES-403).
    /// </remarks>
    public static WireReason ReadProblem(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        out Problem? value
    )
    {
        value = null;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(ProtocolShapes.Problem);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadNullable(out var detailNull);
            string? detail = null;
            if (reason == WireReason.None && !detailNull)
            {
                reason = ProtocolText.ReadString(ref reader, out detail);
            }

            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadArrayHeader(out var errorCount);
            if (reason != WireReason.None)
            {
                return reason;
            }

            var errors = new ProblemError[errorCount];
            for (var i = 0; i < errorCount; i++)
            {
                reason = reader.ReadObjectBegin(ProtocolShapes.ProblemError);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                reason = ProtocolText.ReadString(ref reader, out var message);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                reason = ProtocolText.ReadString(ref reader, out var path);
                reader.EndContainer();
                if (reason != WireReason.None)
                {
                    return reason;
                }

                errors[i] = new ProblemError(message!, path!);
            }

            reader.EndContainer();
            reason = reader.ReadInt32(out var status);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var title);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = ProtocolText.ReadString(ref reader, out var type);
            reader.EndContainer();
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                return reason;
            }

            value = new Problem(detail, errors, status, title!, type!);
            return WireReason.None;
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Problem, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadNullable(out var jsonDetailNull);
        string? jsonDetail = null;
        if (begin == WireReason.None && !jsonDetailNull)
        {
            begin = ProtocolText.ReadString(ref json, out jsonDetail);
        }

        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Problem, 1);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadArrayStart(out var hasItems);
        if (begin != WireReason.None)
        {
            return begin;
        }

        var jsonErrors = new List<ProblemError>();
        var more = hasItems;
        while (more)
        {
            begin = json.ReadObjectBegin();
            if (begin != WireReason.None)
            {
                return begin;
            }

            begin = json.ReadMemberName(ProtocolShapes.ProblemError, 0);
            if (begin != WireReason.None)
            {
                return begin;
            }

            begin = ProtocolText.ReadString(ref json, out var message);
            if (begin != WireReason.None)
            {
                return begin;
            }

            begin = json.ReadMemberName(ProtocolShapes.ProblemError, 1);
            if (begin != WireReason.None)
            {
                return begin;
            }

            begin = ProtocolText.ReadString(ref json, out var path);
            if (begin != WireReason.None)
            {
                return begin;
            }

            begin = json.ReadObjectEnd(ProtocolShapes.ProblemError);
            if (begin != WireReason.None)
            {
                return begin;
            }

            jsonErrors.Add(new ProblemError(message!, path!));
            begin = json.ReadArrayNext(out more);
            if (begin != WireReason.None)
            {
                return begin;
            }
        }

        begin = json.ReadMemberName(ProtocolShapes.Problem, 2);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadInt32(out var jsonStatus);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Problem, 3);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonTitle);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(ProtocolShapes.Problem, 4);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = ProtocolText.ReadString(ref json, out var jsonType);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(ProtocolShapes.Problem);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.Finish();
        if (begin != WireReason.None)
        {
            return begin;
        }

        value = new Problem(jsonDetail, jsonErrors, jsonStatus, jsonTitle!, jsonType!);
        return WireReason.None;
    }

    private static WireReason WriteDurationObject(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        ObjectShape shape,
        long microseconds
    )
    {
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            var reason = writer.WriteObjectBegin(shape);
            if (reason != WireReason.None)
            {
                return reason;
            }

            writer.WriteInt64(microseconds);
            writer.EndContainer();
            return WireReason.None;
        }

        var json = new JsonWriter(output);
        var start = json.WriteObjectStart();
        if (start != WireReason.None)
        {
            return start;
        }

        json.WriteMemberName(shape, 0);
        json.WriteInt64(microseconds);
        json.WriteObjectEnd();
        return WireReason.None;
    }

    private static WireReason ReadDurationObject(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        ObjectShape shape,
        out long microseconds
    )
    {
        microseconds = 0;
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            var reason = reader.ReadObjectBegin(shape);
            if (reason != WireReason.None)
            {
                return reason;
            }

            reason = reader.ReadInt64(out microseconds);
            reader.EndContainer();
            return reason != WireReason.None ? reason : reader.Finish();
        }

        var json = new JsonReader(payload);
        var begin = json.ReadObjectBegin();
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadMemberName(shape, 0);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadInt64(out microseconds);
        if (begin != WireReason.None)
        {
            return begin;
        }

        begin = json.ReadObjectEnd(shape);
        return begin != WireReason.None ? begin : json.Finish();
    }
}
