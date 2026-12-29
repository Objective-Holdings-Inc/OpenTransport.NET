// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The protocol tokens of spec/session.md section 2.3 (OT-SES-010).</summary>
public static class ProtocolTokens
{
    /// <summary><c>opentransport.1.msgpack</c>.</summary>
    public const string MessagePack = "opentransport.1.msgpack";

    /// <summary><c>opentransport.1.json</c>.</summary>
    public const string Json = "opentransport.1.json";

    /// <summary>The codec the token names, or <see langword="null"/> when the token is not of protocol 1.</summary>
    /// <param name="token">The offered or chosen token.</param>
    /// <returns>The codec, or <see langword="null"/>.</returns>
    public static SessionCodecKind? CodecOf(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token == MessagePack)
        {
            return SessionCodecKind.MessagePack;
        }

        return token == Json ? SessionCodecKind.Json : null;
    }

    /// <summary>The token of <paramref name="codec"/>.</summary>
    /// <param name="codec">The session codec.</param>
    /// <returns>The token.</returns>
    public static string Of(SessionCodecKind codec) =>
        codec == SessionCodecKind.Json ? Json : MessagePack;
}
