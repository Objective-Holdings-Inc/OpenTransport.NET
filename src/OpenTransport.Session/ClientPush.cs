// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>Writes one client-channel value in the session codec. A refusal is not queued (OT-SES-613).</summary>
/// <param name="codec">The session codec.</param>
/// <param name="output">The buffer for the encoded response value, not the <c>PUSH</c> envelope.</param>
/// <returns><see cref="WireReason.None"/>, or the reason the value cannot be written.</returns>
public delegate WireReason ClientPushWrite(SessionCodecKind codec, IBufferWriter<byte> output);

/// <summary>What <see cref="SessionServer.PushAsync"/> did with one server-to-client call.</summary>
public enum ClientPushResult
{
    /// <summary>The call is queued and will be sent while the channel stays open.</summary>
    Queued = 0,

    /// <summary>The call is above the message limit or the codec refused it. It was not queued (OT-SES-613).</summary>
    Refused = 1,

    /// <summary>No open channel took the call. A call that would pass the queue cap is this, and the channel ends without it.</summary>
    Closed = 2,
}
