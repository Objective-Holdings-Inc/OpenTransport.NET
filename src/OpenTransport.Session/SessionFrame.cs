// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>
/// One frame of spec/session.md section 3: a type, a bounded payload, and the reset code when the type is <c>RESET</c>.
/// Immutable; the payload is a copy so the caller may reuse the input buffer.
/// </summary>
public sealed class SessionFrame
{
    /// <summary>Builds a frame whose payload is copied.</summary>
    /// <param name="type">The frame type.</param>
    /// <param name="payload">The payload bytes; empty for <c>END</c> and <c>DRAIN</c>.</param>
    /// <param name="resetCode">The one-byte reset code when <paramref name="type"/> is <see cref="FrameType.Reset"/>.</param>
    public SessionFrame(FrameType type, ReadOnlyMemory<byte> payload, byte? resetCode = null)
    {
        Type = type;
        Payload = payload.ToArray();
        ResetCode = resetCode;
    }

    /// <summary>The frame type.</summary>
    public FrameType Type { get; }

    /// <summary>The payload bytes, copied from the input.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>The reset code when <see cref="Type"/> is <see cref="FrameType.Reset"/>.</summary>
    public byte? ResetCode { get; }

    /// <summary>An <c>END</c> frame.</summary>
    public static SessionFrame End { get; } = new(FrameType.End, ReadOnlyMemory<byte>.Empty);

    /// <summary>A <c>DRAIN</c> frame.</summary>
    public static SessionFrame Drain { get; } = new(FrameType.Drain, ReadOnlyMemory<byte>.Empty);

    /// <summary>A <c>RESET</c> frame with <paramref name="code"/> as its one-byte payload.</summary>
    /// <param name="code">The stream reset code.</param>
    /// <returns>The frame.</returns>
    public static SessionFrame Reset(StreamResetCode code) =>
        new(FrameType.Reset, new byte[] { (byte)code }, (byte)code);
}
