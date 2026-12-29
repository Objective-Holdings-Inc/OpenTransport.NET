// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>Encodes one frame into a buffer the duplex stream writes as one message.</summary>
internal static class FrameBytes
{
    internal static byte[] Encode(SessionFrame frame)
    {
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(output, frame);
        return output.WrittenSpan.ToArray();
    }

    internal static byte[] Encode(
        FrameType type,
        SessionCodecKind codec,
        Func<SessionCodecKind, IBufferWriter<byte>, WireReason> writePayload
    )
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason = writePayload(codec, payload);
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"The payload of {type} did not encode: {reason.ToCode()}."
            );
        }

        return Encode(new SessionFrame(type, payload.WrittenMemory));
    }
}
