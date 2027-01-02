// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Writes one control-stream frame with an explicit OT-SES-943 stuck-frame policy for that write only on a transport
/// that arms that bound itself (the WebSocket). Memory and WebTransport writes are bounded in
/// <see cref="SessionServer"/> / <see cref="SessionClient"/> instead.
/// </summary>
internal interface IControlStreamWriteBound
{
    /// <summary>
    /// Writes one control-stream frame. The stuck-frame policy applies only to this write: it is never stored for a
    /// later frame, so a concurrent ping or operation-stream <c>RESET</c> cannot steal or inherit it. When
    /// <paramref name="suppressBound"/> is true, no OT-SES-943 timer is armed (answering / client handshake
    /// <c>HELLO</c> / <c>AUTHENTICATE</c>). When false, <paramref name="stuckFrameBound"/> arms that duration (or the
    /// default 30 s when null) and expiry closes <paramref name="closeCode"/>.
    /// </summary>
    ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        TimeSpan? stuckFrameBound,
        bool suppressBound,
        SessionCloseCode closeCode,
        CancellationToken cancellationToken
    );
}
