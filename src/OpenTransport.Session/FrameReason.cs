// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>
/// The frame-layer refusal reasons of spec/session.md section 16. A reader reports the first fault of OT-SES-106.
/// </summary>
public enum FrameReason
{
    /// <summary>The read or write succeeded.</summary>
    None = 0,

    /// <summary><c>non-shortest</c>: a QUIC varint longer than the shortest form that holds it (OT-SES-100).</summary>
    NonShortest,

    /// <summary><c>under-read</c>: the input ends inside the type, length or payload (OT-SES-102).</summary>
    UnderRead,

    /// <summary><c>frame-too-large</c>: the length is above the frame's limit, judged before the payload is buffered (OT-SES-101).</summary>
    FrameTooLarge,

    /// <summary><c>frame-length</c>: <c>END</c> or <c>DRAIN</c> with a non-zero length, <c>RESET</c> with a length other than 1, or bytes after a WebSocket frame (OT-SES-103, OT-SES-900).</summary>
    FrameLength,

    /// <summary><c>unknown-frame</c>: a type byte section 3.2 does not define (OT-SES-104).</summary>
    UnknownFrame,

    /// <summary><c>frame-order</c>: a type this transport does not carry, such as <c>RESET</c> on WebTransport (OT-SES-105).</summary>
    FrameOrder,
}

/// <summary>The reason codes as the vector files spell them.</summary>
public static class FrameReasonExtensions
{
    /// <summary>The code of the reason, such as <c>non-shortest</c>; <c>none</c> for <see cref="FrameReason.None"/>.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The code, a constant string.</returns>
    public static string ToCode(this FrameReason reason) =>
        reason switch
        {
            FrameReason.None => "none",
            FrameReason.NonShortest => "non-shortest",
            FrameReason.UnderRead => "under-read",
            FrameReason.FrameTooLarge => "frame-too-large",
            FrameReason.FrameLength => "frame-length",
            FrameReason.UnknownFrame => "unknown-frame",
            FrameReason.FrameOrder => "frame-order",
            _ => "none",
        };
}
