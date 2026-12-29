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

    private readonly Func<bool> _withholds;

    internal BindingLimits(
        TimeProvider clock,
        TimeSpan resetDisposeTimeout,
        bool armFrameDeadlines,
        int sessionBufferBytes,
        Func<SessionCloseCode, CancellationToken, ValueTask> close,
        Func<bool> withholds
    )
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resetDisposeTimeout, TimeSpan.Zero);
        Clock = clock;
        ResetDisposeTimeout = resetDisposeTimeout;
        Deadlines = armFrameDeadlines ? clock : null;
        _close = close;
        _withholds = withholds;
        Budget = new SessionByteBudget(sessionBufferBytes);
    }

    internal SessionByteBudget Budget { get; }

    /// <summary>
    /// True once the session ended in a way that delivers nothing: this side closed it, or the peer closed it with
    /// protocol-violation (OT-SES-266).
    /// </summary>
    internal bool Withholds => _withholds();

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

    /// <summary>Tests count the streams that were released. Production leaves it null.</summary>
    internal Action? StreamReleased { get; set; }

    /// <summary>Tests observe that a release armed its dispose bound. Production leaves it null.</summary>
    internal Action? ReleaseBoundArmed { get; set; }

    /// <summary>Tests observe that a stream began its session-close wait. Production leaves it null.</summary>
    internal Action? SessionCloseWaitArmed { get; set; }

    /// <summary>Tests observe the bytes a stream has buffered after a read. Production leaves it null.</summary>
    internal Action<int>? StreamBytesBuffered { get; set; }

    /// <summary>
    /// Tests hold the reset watches of the streams that subscribe while this is set, until it completes, so only a
    /// read or a write can observe a peer abort first. Production leaves it null.
    /// </summary>
    internal Task? ResetWatchHeld { get; set; }

    internal ValueTask Close(SessionCloseCode code) => _close(code, CancellationToken.None);
}
