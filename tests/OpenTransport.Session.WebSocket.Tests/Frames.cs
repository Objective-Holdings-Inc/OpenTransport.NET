// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket.Tests;

internal static class Frames
{
    internal static readonly Guid ItemId = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");

    internal static byte[] Open(string operation, params OpenParameter[] parameters) =>
        FrameBytes.Encode(
            FrameType.Open,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteOpen(codec, output, new Open(operation, parameters))
        );

    internal static byte[] Welcome() => Open("v1/public/welcome");

    internal static byte[] Get() =>
        Open("v1/items/get/{id}", new OpenParameter("id", new SlotValue.UuidValue(ItemId)));

    internal static byte[] Remove() =>
        Open("v1/items/remove/{id}", new OpenParameter("id", new SlotValue.UuidValue(ItemId)));

    internal static byte[] Board() =>
        Open("v1/boards/open/{id}", new OpenParameter("id", new SlotValue.UuidValue(ItemId)));

    internal static byte[] Chat() =>
        Open("v1/items/chat/{id}", new OpenParameter("id", new SlotValue.UuidValue(ItemId)));

    internal static byte[] Hello(string version) =>
        FrameBytes.Encode(
            FrameType.Hello,
            SessionCodecKind.MessagePack,
            (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello(version))
        );

    internal static byte[] Authenticate(string token) =>
        FrameBytes.Encode(
            FrameType.Authenticate,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
        );

    internal static byte[] End() => FrameBytes.Encode(SessionFrame.End);

    internal static byte[] Reset(StreamResetCode code) =>
        FrameBytes.Encode(SessionFrame.Reset(code));

    internal static byte[] SocketMessage(ulong streamId, ReadOnlySpan<byte> frame)
    {
        var output = new ArrayBufferWriter<byte>(SessionVarint.Size(streamId) + frame.Length);
        SessionVarint.Write(output, streamId);
        output.Write(frame);
        return output.WrittenSpan.ToArray();
    }

    internal static SessionFrame Read(ReadOnlyMemory<byte> raw)
    {
        var reason = FrameCodec.TryRead(
            raw.Span,
            SessionTransportKind.WebSocket,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        Expect.That(
            reason == FrameReason.None && frame is not null && consumed == raw.Length,
            $"frame {reason}"
        );
        return frame!;
    }

    internal static Problem ReadProblem(SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadProblem(
            SessionCodecKind.MessagePack,
            frame.Payload.Span,
            out var value
        );
        Expect.That(reason == WireReason.None && value is not null, $"PROBLEM {reason}");
        return value!;
    }
}
