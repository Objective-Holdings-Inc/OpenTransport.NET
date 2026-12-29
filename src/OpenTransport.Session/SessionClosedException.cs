// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// The session ended while a client call waited on it: a pending <see cref="SessionClient.RefreshAuthenticationAsync"/>
/// fails with the session's close code instead of waiting for an answer that cannot come (OpenTransport.NET-archive#176). The server may close
/// right after its <c>PROBLEM</c> (OT-SES-252 to OT-SES-254), and on WebTransport the close can arrive first.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The exception has no meaning without the close code of the session."
)]
public sealed class SessionClosedException : InvalidOperationException
{
    /// <summary>Builds the exception around the session's close code.</summary>
    /// <param name="closeCode">The close code the session ended with; null when it ended with none.</param>
    public SessionClosedException(SessionCloseCode? closeCode)
        : base(
            "The session ended ("
                + (closeCode?.ToReason() ?? "no close code")
                + ") before the call was answered."
        ) => CloseCode = closeCode;

    /// <summary>Builds the exception around the session's close code and the failure the end caused.</summary>
    /// <param name="closeCode">The close code the session ended with; null when it ended with none.</param>
    /// <param name="innerException">The transport's failure the end of the session caused.</param>
    public SessionClosedException(SessionCloseCode? closeCode, Exception? innerException)
        : base(
            "The session ended ("
                + (closeCode?.ToReason() ?? "no close code")
                + ") before the call was answered.",
            innerException
        ) => CloseCode = closeCode;

    /// <summary>The close code the session ended with; null when it ended with none.</summary>
    public SessionCloseCode? CloseCode { get; }
}
