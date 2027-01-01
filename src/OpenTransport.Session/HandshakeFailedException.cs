// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// The handshake failed before the session was ready (OT-SES-228). Either the server refused
/// <c>AUTHENTICATE</c> with a <c>PROBLEM</c>, or the session ended with a close code before the
/// handshake completed.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The exception has no meaning without the refusing PROBLEM or the close code of the session."
)]
public sealed class HandshakeFailedException : Exception
{
    /// <summary>Builds the exception around the refusing <c>PROBLEM</c> the server sent (OT-SES-221).</summary>
    /// <param name="problem">The 401 <c>unauthenticated</c> problem that refused <c>AUTHENTICATE</c>.</param>
    public HandshakeFailedException(Problem problem)
        : base(Describe(problem)) => Problem = problem;

    /// <summary>Builds the exception around the close code that ended the handshake.</summary>
    /// <param name="closeCode">The close code the session ended with; null when it ended with none.</param>
    public HandshakeFailedException(SessionCloseCode? closeCode)
        : base("HandshakeFailed: " + (closeCode?.ToReason() ?? "no close code")) =>
        CloseCode = closeCode;

    internal HandshakeFailedException(SessionCloseCode? closeCode, Exception? innerException)
        : base("HandshakeFailed: " + (closeCode?.ToReason() ?? "no close code"), innerException) =>
        CloseCode = closeCode;

    /// <summary>
    /// The refusing <c>PROBLEM</c> read during the handshake, or <see langword="null"/> when the session
    /// closed without one.
    /// </summary>
    public Problem? Problem { get; }

    /// <summary>The close code when the session closed without a refusing <c>PROBLEM</c>.</summary>
    public SessionCloseCode? CloseCode { get; }

    private static string Describe(Problem problem) =>
        "HandshakeFailed: " + ProblemCodes.Describe(problem);
}
