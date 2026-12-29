// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-950. A queued frame's session budget is released exactly once, whichever step of the
/// charge a close (<c>Abandon</c>) lands on. The test budget runs <c>Abandon</c> at one named step
/// of <c>TryHold</c> on the calling thread, so each interleaving is ordered, not timed.
/// What this proves: the charge is robust to a close that re-enters it at that step (the frame is
/// counted only after the write succeeds, and a failed write releases once). That the charge and a
/// close on ANOTHER thread exclude each other comes from <c>lock (_queue)</c> in <c>Charge</c>
/// and is checked by inspection, not by these tests (a deterministic cross-thread test is not
/// practical); removing the lock would leave them green.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class BudgetReleaseTests
{
    private const int FrameLength = 1024;

    private const int Cap = 1024 * 1024;

    [Test]
    public async Task OtSes950_CloseBeforeTheHoldReleasesOnlyWhatWasHeld()
    {
        await AssertSettledAsync(Step.BeforeHold).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_CloseAfterTheHoldAndBeforeTheWriteReleasesTheFrameOnce()
    {
        await AssertSettledAsync(Step.AfterHold).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_AReadFrameIsReleasedOnce()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var budget = new SteppedBudget(Step.None);
        var stream = new WebSocketDuplex.WebSocketMuxStream(duplex, id: null, budget);
        var frame = new byte[FrameLength];

        var accepted = await stream
            .EnqueueAsync(frame, isReset: false, resetCode: null)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(accepted, "the frame was refused");
        Expect.That(budget.Held == FrameLength - 2 + 64, $"held {budget.Held} after the enqueue");

        var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(read.Length == FrameLength, $"read {read.Length} bytes");
        stream.Abandon();
        Expect.That(budget.Held == 0, $"held {budget.Held} after the read and the close");
        Expect.That(
            budget.Ledger.Balanced,
            $"held {budget.Ledger.HeldTotal}, released {budget.Ledger.ReleasedTotal}"
        );
    }

    [Test]
    public async Task OtSes920_AResetThatLandsBetweenTheCheckAndTheChargeTakesTheFrameAsTheAnswer()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var budget = new SteppedBudget(Step.BeforeHold);
        var stream = new WebSocketDuplex.WebSocketMuxStream(duplex, id: null, budget);

        // The receive loop found the stream not awaiting an answer; the call resets it before the charge. The terminal
        // frame of the peer, which sent its END before it saw the RESET, is the answer to it (OT-SES-920): no second
        // RESET, and the stream does not wait for one.
        budget.Close = () =>
        {
            stream.MarkResetSent();
            stream.ResetSentFinished();
        };
        var goesOn = await stream
            .EnqueueAsync(FrameBytes.Encode(SessionFrame.End), isReset: false, resetCode: null)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(goesOn, "the frame ended the receive loop");
        Expect.That(budget.ClosedAt is not null, "the reset never ran at the named step");
        Expect.That(!stream.AwaitingResetAnswer, "the stream still waits for an answer");
        Expect.That(
            stream.PeerReset == StreamResetCode.Cancel,
            $"the answer was read as {stream.PeerReset}"
        );
        Expect.That(budget.Held == 0, $"held {budget.Held}");
        Expect.That(
            budget.Ledger.Balanced,
            $"held {budget.Ledger.HeldTotal}, released {budget.Ledger.ReleasedTotal}"
        );
    }

    private static async Task AssertSettledAsync(Step step)
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var budget = new SteppedBudget(step);
        var stream = new WebSocketDuplex.WebSocketMuxStream(duplex, id: null, budget);
        budget.Close = stream.Abandon;
        var frame = new byte[FrameLength];

        // The closed stream refuses the frame and the receive loop goes on (OpenTransport.NET-archive#125): no session close.
        var goesOn = await stream
            .EnqueueAsync(frame, isReset: false, resetCode: null)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(goesOn, "a frame refused by a closed stream ended the receive loop");

        Expect.That(budget.ClosedAt is not null, "the close never ran at the named step");
        Expect.That(budget.Held == 0, $"held {budget.Held} after the close");
        Expect.That(
            budget.Ledger.Balanced,
            $"held {budget.Ledger.HeldTotal}, released {budget.Ledger.ReleasedTotal}"
        );
        Expect.That(budget.Ledger.NeverOverReleased, "a release returned bytes that were not held");
    }

    private enum Step
    {
        None,
        BeforeHold,
        AfterHold,
    }

    /// <summary>What a stream held and released, as a stream saw it.</summary>
    private sealed class BudgetLedger
    {
        internal long HeldTotal { get; set; }

        internal long ReleasedTotal { get; set; }

        internal bool NeverOverReleased { get; set; } = true;

        internal bool Balanced => HeldTotal == ReleasedTotal;
    }

    /// <summary>A real budget that runs <see cref="Close"/> once, at the named step of the first hold.</summary>
    private sealed class SteppedBudget : ISessionBuffer
    {
        private readonly SessionByteBudget _inner = new(Cap);
        private readonly Step _step;
        private bool _closed;

        internal SteppedBudget(Step step) => _step = step;

        internal Action? Close { get; set; }

        internal Step? ClosedAt { get; private set; }

        internal BudgetLedger Ledger { get; } = new();

        public int Held => _inner.Held;

        public bool TryHold(int bytes)
        {
            RunCloseAt(Step.BeforeHold);
            var held = _inner.TryHold(bytes);
            if (held)
            {
                Ledger.HeldTotal += bytes;
            }

            RunCloseAt(Step.AfterHold);
            return held;
        }

        public void Release(int bytes)
        {
            Ledger.ReleasedTotal += bytes;
            if (Ledger.ReleasedTotal > Ledger.HeldTotal)
            {
                Ledger.NeverOverReleased = false;
            }

            _inner.Release(bytes);
        }

        private void RunCloseAt(Step step)
        {
            if (_closed || _step != step)
            {
                return;
            }

            _closed = true;
            ClosedAt = step;
            Close!();
        }
    }
}
