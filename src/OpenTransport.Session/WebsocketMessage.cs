// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;

namespace OpenTransport.Session;

/// <summary>
/// A WebSocket session message (OT-SES-900): a shortest QUIC varint stream id and exactly one frame. Extra bytes
/// after the frame are <see cref="FrameReason.FrameLength"/>.
/// </summary>
public static class WebsocketMessage
{
    /// <summary>Reads one message.</summary>
    /// <param name="input">The binary WebSocket message.</param>
    /// <param name="messageLimit">The payload limit of <c>MESSAGE</c> and <c>PUSH</c>.</param>
    /// <param name="streamId">The stream id when the read succeeds.</param>
    /// <param name="frame">The frame when the read succeeds.</param>
    /// <returns>The first fault, or <see cref="FrameReason.None"/>.</returns>
    public static FrameReason TryRead(
        ReadOnlySpan<byte> input,
        int messageLimit,
        out ulong streamId,
        out SessionFrame? frame
    )
    {
        streamId = 0;
        frame = null;
        var offset = 0;
        var idReason = SessionVarint.TryRead(input, ref offset, out streamId);
        if (idReason != FrameReason.None)
        {
            return idReason;
        }

        var frameReason = FrameCodec.TryRead(
            input[offset..],
            SessionTransportKind.WebSocket,
            messageLimit,
            out frame,
            out var consumed
        );
        if (frameReason != FrameReason.None)
        {
            return frameReason;
        }

        return offset + consumed == input.Length ? FrameReason.None : FrameReason.FrameLength;
    }

    /// <summary>Writes a stream id and one frame.</summary>
    /// <param name="output">The buffer the bytes go to.</param>
    /// <param name="streamId">The stream id.</param>
    /// <param name="frame">The frame.</param>
    public static void Write(IBufferWriter<byte> output, ulong streamId, SessionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(frame);
        SessionVarint.Write(output, streamId);
        FrameCodec.Write(output, frame);
    }
}
