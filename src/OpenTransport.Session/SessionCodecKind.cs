// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>The session codec named by the protocol token (OT-SES-011).</summary>
public enum SessionCodecKind
{
    /// <summary><c>opentransport.1.msgpack</c>.</summary>
    MessagePack = 0,

    /// <summary><c>opentransport.1.json</c>.</summary>
    Json = 1,
}
