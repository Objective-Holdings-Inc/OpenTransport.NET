// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>The session close codes of spec/session.md section 4.7 (OT-SES-240).</summary>
[SuppressMessage(
    "Design",
    "CA1028:Enum storage should be Int32",
    Justification = "The WebTransport close code is one byte (OT-SES-240)."
)]
public enum SessionCloseCode : byte
{
    /// <summary><c>done</c> (0).</summary>
    Done = 0,

    /// <summary><c>protocol-violation</c> (1).</summary>
    ProtocolViolation = 1,

    /// <summary><c>version-mismatch</c> (2).</summary>
    VersionMismatch = 2,

    /// <summary><c>unauthenticated</c> (3).</summary>
    Unauthenticated = 3,

    /// <summary><c>auth-expired</c> (4).</summary>
    AuthExpired = 4,

    /// <summary><c>going-away</c> (5).</summary>
    GoingAway = 5,

    /// <summary><c>handshake-timeout</c> (6).</summary>
    HandshakeTimeout = 6,

    /// <summary><c>overloaded</c> (7).</summary>
    Overloaded = 7,

    /// <summary><c>internal-error</c> (8).</summary>
    InternalError = 8,

    /// <summary><c>subject-changed</c> (9).</summary>
    SubjectChanged = 9,
}

/// <summary>The close code names as the specification spells them (OT-SES-240).</summary>
public static class SessionCloseCodeExtensions
{
    /// <summary>The ASCII reason of the code, such as <c>protocol-violation</c>.</summary>
    /// <param name="code">The code.</param>
    /// <returns>The name, or <c>protocol-violation</c> for a value the table does not hold (OT-SES-242).</returns>
    public static string ToReason(this SessionCloseCode code) =>
        code switch
        {
            SessionCloseCode.Done => "done",
            SessionCloseCode.ProtocolViolation => "protocol-violation",
            SessionCloseCode.VersionMismatch => "version-mismatch",
            SessionCloseCode.Unauthenticated => "unauthenticated",
            SessionCloseCode.AuthExpired => "auth-expired",
            SessionCloseCode.GoingAway => "going-away",
            SessionCloseCode.HandshakeTimeout => "handshake-timeout",
            SessionCloseCode.Overloaded => "overloaded",
            SessionCloseCode.InternalError => "internal-error",
            SessionCloseCode.SubjectChanged => "subject-changed",
            _ => "protocol-violation",
        };

    /// <summary>Whether <paramref name="code"/> is a code of the table.</summary>
    /// <param name="code">The candidate.</param>
    /// <returns><see langword="true"/> for 0 through 9.</returns>
    public static bool IsDefined(this SessionCloseCode code) => (byte)code <= 9;
}
