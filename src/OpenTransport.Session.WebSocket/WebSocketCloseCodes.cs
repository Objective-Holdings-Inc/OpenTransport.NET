// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net.WebSockets;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket;

/// <summary>Maps a WebSocket close onto a session close code (OT-SES-240, OT-SES-242, OT-SES-941).</summary>
internal static class WebSocketCloseCodes
{
    internal const int ProtocolViolation = 4001;

    internal static WebSocketCloseStatus ToSocket(SessionCloseCode code) =>
        code == SessionCloseCode.Done
            ? WebSocketCloseStatus.NormalClosure
            : (WebSocketCloseStatus)(4000 + (int)code);

    internal static SessionCloseCode Map(
        WebSocketCloseStatus? status,
        string? reason,
        int? closePayloadLength = null
    )
    {
        if (closePayloadLength == 0)
        {
            // A close frame with no payload is not a session close (OT-SES-940, OT-SES-941).
            return SessionCloseCode.GoingAway;
        }

        if (
            status is null
            || status == WebSocketCloseStatus.Empty
            || status == (WebSocketCloseStatus)1006
        )
        {
            // 1005 is never on the wire (OT-SES-940). An abort (1006) or a missing status is
            // going-away (OT-SES-242).
            return SessionCloseCode.GoingAway;
        }

        if (status == WebSocketCloseStatus.NormalClosure)
        {
            // The close code 1000 with an empty reason is what a stack writes when it is given no code, not a `done` close
            // (whose reason is `done`, OT-SES-240): the session ends with no code, going-away (OT-SES-242).
            if (string.IsNullOrEmpty(reason))
            {
                return SessionCloseCode.GoingAway;
            }

            return ReasonIs(reason, SessionCloseCode.Done)
                ? SessionCloseCode.Done
                : SessionCloseCode.ProtocolViolation;
        }

        var value = (int)status.Value;
        if (value is >= ProtocolViolation and <= 4009)
        {
            var code = (SessionCloseCode)(value - 4000);
            return ReasonIs(reason, code) ? code : SessionCloseCode.ProtocolViolation;
        }

        return SessionCloseCode.ProtocolViolation;
    }

    private static bool ReasonIs(string? reason, SessionCloseCode code) =>
        string.Equals(reason, code.ToReason(), StringComparison.Ordinal);
}
