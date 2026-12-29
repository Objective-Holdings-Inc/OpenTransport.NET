// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// A stream that can tell the session layer a <c>RESET</c> arrived without the handler reading
/// (OT-SES-920, OT-SES-501). WebSocket delivers reset as a multiplexed frame; WebTransport observes a peer abort of
/// either side of the stream. A subscriber must not throw and must not block: it runs on the WebSocket receive loop,
/// on a thread-pool continuation for a WebTransport watch, or inline on the caller's thread when a WebTransport read
/// or write fails on the abort.
/// </summary>
internal interface IResetObservable
{
    /// <summary>Raised when the peer resets this stream.</summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "The session layer takes the reset code, not EventArgs."
    )]
    event Action<StreamResetCode> ResetObserved;
}
