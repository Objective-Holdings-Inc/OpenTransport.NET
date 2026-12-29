// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket;

/// <summary>The session buffer budget and the server read clock shared by every stream of one session.</summary>
internal sealed class BindingLimits
{
    private readonly Func<SessionCloseCode, CancellationToken, ValueTask> _close;

    internal BindingLimits(
        TimeProvider clock,
        TimeSpan resetDisposeTimeout,
        bool armFrameDeadlines,
        int sessionBufferBytes,
        Func<SessionCloseCode, CancellationToken, ValueTask> close
    )
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resetDisposeTimeout, TimeSpan.Zero);
        Clock = clock;
        ResetDisposeTimeout = resetDisposeTimeout;
        Deadlines = armFrameDeadlines ? clock : null;
        _close = close;
        Budget = new SessionByteBudget(sessionBufferBytes);
    }

    internal SessionByteBudget Budget { get; }

    internal TimeProvider Clock { get; }

    internal TimeSpan ResetDisposeTimeout { get; }

    internal TimeProvider? Deadlines { get; }

    internal ValueTask Close(SessionCloseCode code) => _close(code, CancellationToken.None);
}
