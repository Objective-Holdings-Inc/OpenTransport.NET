// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>The session transports of OT-CAT-061. The WebTransport binding itself is a later slice; this names the rules that differ.</summary>
public enum SessionTransportKind
{
    /// <summary>WebTransport: bidirectional client-opened streams, no <c>RESET</c> frame.</summary>
    WebTransport = 0,

    /// <summary>WebSocket fallback: stream id plus one frame per message, <c>RESET</c> allowed.</summary>
    WebSocket = 1,
}
