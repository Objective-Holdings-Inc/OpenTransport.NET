// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>The one-byte frame types of spec/session.md section 3.2.</summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "Type byte 0 is unknown-frame (OT-SES-104), not a declared member."
)]
[SuppressMessage(
    "Design",
    "CA1027:Mark enums with FlagsAttribute",
    Justification = "Frame types are a closed list of bytes, not a bit field."
)]
[SuppressMessage(
    "Design",
    "CA1028:Enum storage should be Int32",
    Justification = "The wire type is one byte (OT-SES-100)."
)]
public enum FrameType : byte
{
    /// <summary><c>HELLO</c> (01), control stream, first frame of each direction.</summary>
    Hello = 0x01,

    /// <summary><c>AUTHENTICATE</c> (02), client, control stream, after <see cref="Hello"/>, once.</summary>
    Authenticate = 0x02,

    /// <summary><c>AUTHENTICATED</c> (03), server, control stream, after <see cref="Hello"/>, once.</summary>
    Authenticated = 0x03,

    /// <summary><c>DRAIN</c> (04), server, control stream, at most once, no payload.</summary>
    Drain = 0x04,

    /// <summary><c>REFRESH</c> (05), client, control stream, after readiness.</summary>
    Refresh = 0x05,

    /// <summary><c>REFRESHED</c> (06), server, the answer to an accepted <see cref="Refresh"/>.</summary>
    Refreshed = 0x06,

    /// <summary><c>OPEN</c> (10), client, first frame of an operation stream.</summary>
    Open = 0x10,

    /// <summary><c>MESSAGE</c> (11), either side, an operation stream.</summary>
    Message = 0x11,

    /// <summary><c>END</c> (12), either side, terminal, no payload.</summary>
    End = 0x12,

    /// <summary><c>PROBLEM</c> (13), server, terminal on an operation stream or before an authentication close.</summary>
    Problem = 0x13,

    /// <summary><c>PUSH</c> (14), server, a client channel.</summary>
    Push = 0x14,

    /// <summary>
    /// <c>DATA</c> (15), client on a file-upload, server on a file-download, after the <c>head</c> of its file, the raw bytes
    /// of the file.
    /// </summary>
    Data = 0x15,

    /// <summary><c>RESET</c> (20), WebSocket only, one-byte payload.</summary>
    Reset = 0x20,
}
