// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.WebTransport;

/// <summary>The session buffer budget and the server read clock shared by every stream of one session.</summary>
internal sealed class BindingLimits
{
    private readonly Func<SessionCloseCode, CancellationToken, ValueTask> _close;

    internal BindingLimits(
        TimeProvider clock,
        TimeSpan resetDisposeTimeout,
        bool armFrameDeadlines,
        Func<SessionCloseCode, CancellationToken, ValueTask> close
    )
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resetDisposeTimeout, TimeSpan.Zero);
        Clock = clock;
        ResetDisposeTimeout = resetDisposeTimeout;
        Deadlines = armFrameDeadlines ? clock : null;
        _close = close;
        Budget = new SessionByteBudget(SessionLimits.SessionBufferedBytes);
    }

    internal SessionByteBudget Budget { get; }

    /// <summary>The clock for the dispose bound after an abort. Frame deadlines use <see cref="Deadlines"/>.</summary>
    internal TimeProvider Clock { get; }

    /// <summary>
    /// How long disposal may wait after the abort. The specification does not set this
    /// (<see cref="SessionOptions.StreamResetDisposeTimeout"/>).
    /// </summary>
    internal TimeSpan ResetDisposeTimeout { get; }

    /// <summary>The server clock for OT-SES-510. Null on a client stream.</summary>
    internal TimeProvider? Deadlines { get; }

    /// <summary>Tests observe that a started frame armed its deadline. Production leaves it null.</summary>
    internal Action? FrameDeadlineArmed { get; set; }

    /// <summary>
    /// Tests hold the reset watches of the streams that subscribe while this is set, until it completes, so only a
    /// read or a write can observe a peer abort first. Production leaves it null.
    /// </summary>
    internal Task? ResetWatchHeld { get; set; }

    internal ValueTask Close(SessionCloseCode code) => _close(code, CancellationToken.None);
}
