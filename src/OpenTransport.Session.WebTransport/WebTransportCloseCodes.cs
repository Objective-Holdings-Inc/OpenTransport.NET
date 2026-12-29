// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>Maps a WebTransport close onto a session close code (OT-SES-242).</summary>
internal static class WebTransportCloseCodes
{
    internal static SessionCloseCode Map(WebTransportCloseInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.ErrorCode == 0 && info.Reason.Length == 0)
        {
            return SessionCloseCode.GoingAway;
        }

        if (info.ErrorCode <= (uint)SessionCloseCode.SubjectChanged)
        {
            var code = (SessionCloseCode)info.ErrorCode;
            if (string.Equals(info.Reason, code.ToReason(), StringComparison.Ordinal))
            {
                return code;
            }
        }

        return SessionCloseCode.ProtocolViolation;
    }
}
