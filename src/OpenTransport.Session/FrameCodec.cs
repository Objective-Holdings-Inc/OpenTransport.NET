// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;

namespace OpenTransport.Session;

/// <summary>
/// The frame layout of spec/session.md section 3.1: one type byte, a shortest QUIC varint length, then that many
/// payload bytes. A reader judges faults in the order of OT-SES-106 and never buffers a payload above the limit.
/// </summary>
public static class FrameCodec
{
    /// <summary>Reads one frame from the start of <paramref name="input"/>.</summary>
    /// <param name="input">The bytes of one direction of a stream, or of one WebSocket message after the stream id.</param>
    /// <param name="transport">The session transport; <c>RESET</c> is <see cref="FrameReason.FrameOrder"/> on WebTransport.</param>
    /// <param name="messageLimit">The payload limit of <c>MESSAGE</c>, <c>DATA</c> and <c>PUSH</c>; at most <see cref="SessionLimits.MessagePayload"/>.</param>
    /// <param name="frame">The frame when the read succeeds.</param>
    /// <param name="consumed">The bytes of the frame when the read succeeds; 0 on a refusal.</param>
    /// <returns>The first fault of OT-SES-106, or <see cref="FrameReason.None"/>.</returns>
    public static FrameReason TryRead(
        ReadOnlySpan<byte> input,
        SessionTransportKind transport,
        int messageLimit,
        out SessionFrame? frame,
        out int consumed
    )
    {
        frame = null;
        consumed = 0;
        if (input.Length == 0)
        {
            return FrameReason.UnderRead;
        }

        if (!TryMapType(input[0], out var type))
        {
            return FrameReason.UnknownFrame;
        }

        if (type == FrameType.Reset && transport == SessionTransportKind.WebTransport)
        {
            return FrameReason.FrameOrder;
        }

        var offset = 1;
        var lengthReason = SessionVarint.TryRead(input, ref offset, out var length);
        if (lengthReason != FrameReason.None)
        {
            return lengthReason;
        }

        if (type is FrameType.End or FrameType.Drain)
        {
            if (length != 0)
            {
                return FrameReason.FrameLength;
            }
        }
        else if (type == FrameType.Reset && length != 1)
        {
            return FrameReason.FrameLength;
        }

        var limit = SessionLimits.PayloadLimit(type, messageLimit);
        if (length > (ulong)limit || length > (ulong)SessionLimits.FrameCeiling)
        {
            return FrameReason.FrameTooLarge;
        }

        var payloadLength = (int)length;
        if (offset > input.Length - payloadLength)
        {
            return FrameReason.UnderRead;
        }

        var payload = input.Slice(offset, payloadLength);
        byte? resetCode = type == FrameType.Reset ? payload[0] : null;
        frame = new SessionFrame(type, payload.ToArray(), resetCode);
        consumed = offset + payloadLength;
        return FrameReason.None;
    }

    /// <summary>Writes <paramref name="frame"/> as type, shortest length, payload.</summary>
    /// <param name="output">The buffer the bytes go to.</param>
    /// <param name="frame">The frame.</param>
    /// <exception cref="ArgumentNullException"><paramref name="output"/> or <paramref name="frame"/> is <see langword="null"/>.</exception>
    public static void Write(IBufferWriter<byte> output, SessionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(frame);
        var payload = frame.Payload.Span;
        var head = output.GetSpan(1);
        head[0] = (byte)frame.Type;
        output.Advance(1);
        SessionVarint.Write(output, (ulong)payload.Length);
        if (payload.Length == 0)
        {
            return;
        }

        var dest = output.GetSpan(payload.Length);
        payload.CopyTo(dest);
        output.Advance(payload.Length);
    }

    private static bool TryMapType(byte value, out FrameType type)
    {
        switch (value)
        {
            case 0x01:
                type = FrameType.Hello;
                return true;
            case 0x02:
                type = FrameType.Authenticate;
                return true;
            case 0x03:
                type = FrameType.Authenticated;
                return true;
            case 0x04:
                type = FrameType.Drain;
                return true;
            case 0x05:
                type = FrameType.Refresh;
                return true;
            case 0x06:
                type = FrameType.Refreshed;
                return true;
            case 0x10:
                type = FrameType.Open;
                return true;
            case 0x11:
                type = FrameType.Message;
                return true;
            case 0x12:
                type = FrameType.End;
                return true;
            case 0x13:
                type = FrameType.Problem;
                return true;
            case 0x14:
                type = FrameType.Push;
                return true;
            case 0x15:
                type = FrameType.Data;
                return true;
            case 0x20:
                type = FrameType.Reset;
                return true;
            default:
                type = default;
                return false;
        }
    }
}
