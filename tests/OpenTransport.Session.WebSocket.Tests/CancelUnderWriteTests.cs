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
/// A stream that is cancelled while one of its frames is on the transport ends with a RESET of that stream,
/// never with the connection (OT-SES-253, OT-SES-501, OT-SES-920). A <see cref="TransportGate"/> holds the
/// frame in the Kestrel transport, so the cancel always lands on a write in flight.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class CancelUnderWriteTests
{
    /// <summary>The bound on a frame the peer does not take, counted from the start of its write: the 30 s ceiling (OT-SES-943).</summary>
    private static readonly TimeSpan StuckFrameBound = TimeSpan.FromSeconds(
        SessionLimits.StartedFrameSeconds
    );

    // The receive side arms its own 30 s started-frame deadline on the same clock; only the send-side bound
    // carries the duplex and its frame as the timer state (OpenTransport.NET-archive#147).
    private static bool IsStuckFrameBound(object? state) =>
        state is ValueTuple<WebSocketDuplex, long>;

    [Test]
    public async Task OtSes920_PeerResetUnderAnInFlightFrameIsAnsweredAndTheSessionGoesOn()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);
            gate.Arm();
            paced.Next();
            await gate.Holding.Bound().ConfigureAwait(false);

            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await Task.WhenAny(paced.CallCancelled, connected.Server.Transport.WhenClosed)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at the cancel"
            );
            gate.Release();
            await paced.Returned.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () =>
                        stream.PeerReset is not null
                        || connected.Client.Client.CloseCode is not null,
                    "reset answer or close"
                )
                .ConfigureAwait(false);

            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode}"
            );
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode}"
            );
            Expect.That(stream.PeerReset == StreamResetCode.Cancel, $"answer {stream.PeerReset}");
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    public async Task OtSes253_DemoteUnderAnInFlightFrameEndsOnlyThatStream()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        var holdOnRefresh = false;
        await using var loop = await Loopback
            .StartAsync(
                paced,
                gate: gate,
                onCredentialRefreshed: _ =>
                {
                    // REFRESHED is written; the re-judge has not started. Put a frame of the stream on the
                    // transport now, so the demote cancels the call while that frame is in flight.
                    if (!Volatile.Read(ref holdOnRefresh))
                    {
                        return;
                    }

                    gate.Arm();
                    paced.Next();
                    if (!gate.Holding.Wait(TestBounds.Limit))
                    {
                        throw new TimeoutException("the frame write did not reach the transport");
                    }
                }
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var waiting = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var finished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            connected.Server.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
            connected.Server.Server.OnRejudgeFinished = () => finished.TrySetResult();
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);
            Volatile.Write(ref holdOnRefresh, true);
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var lifetime = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");

            // The demote cancelled the call (OT-SES-253) while the frame is held on the transport.
            await waiting.Task.Bound().ConfigureAwait(false);
            Expect.That(paced.CallCancelled.IsCompleted, "the demote did not cancel the call");
            gate.Release();
            await finished.Task.Bound().ConfigureAwait(false);

            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode}"
            );
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode}"
            );
            var message = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(message.Type == FrameType.Message, $"got {message.Type}");
            Expect.That(
                message.Payload.Length == PacedHandler.PayloadBytes,
                $"payload {message.Payload.Length}"
            );
            var problem = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(problem.Type == FrameType.Problem, $"got {problem.Type}");
            var value = Frames.ReadProblem(problem);
            Expect.That(
                value.Status == 403 && value.Type == ProblemCodes.Forbidden.Type,
                $"{value.Status} {value.Type}"
            );
            Volatile.Write(ref holdOnRefresh, false);
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-renewed";
            _ = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    public async Task OtSes920_AFrameThePeerTakesLateAfterTheCancelKeepsTheSession()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var (stream, armed) = await HoldBoardFrameAsync(loop, connected, paced, gate)
                .ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await armed.Bound().ConfigureAwait(false);

            // A slow but reading peer takes the frame 2.5 s after the cancel: the stream ends, the session stays.
            loop.Time.Advance(TimeSpan.FromMilliseconds(2_500));
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} before the frame was taken"
            );
            gate.Release();
            await paced.Returned.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () =>
                        stream.PeerReset is not null
                        || connected.Client.Client.CloseCode is not null,
                    "reset answer or close"
                )
                .ConfigureAwait(false);
            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode}"
            );
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode}"
            );
            Expect.That(stream.PeerReset == StreamResetCode.Cancel, $"answer {stream.PeerReset}");
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    public async Task OtSes259_DemoteUnderAFrameThePeerHoldsPastTheDeadlineResetsAndTheSessionGoesOn()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        var holdOnRefresh = false;
        await using var loop = await Loopback
            .StartAsync(
                paced,
                gate: gate,
                onCredentialRefreshed: _ =>
                {
                    if (!Volatile.Read(ref holdOnRefresh))
                    {
                        return;
                    }

                    gate.Arm();
                    paced.Next();
                    if (!gate.Holding.Wait(TestBounds.Limit))
                    {
                        throw new TimeoutException("the frame write did not reach the transport");
                    }
                }
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var waiting = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var finished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            connected.Server.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
            connected.Server.Server.OnRejudgeFinished = () => finished.TrySetResult();
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);
            Volatile.Write(ref holdOnRefresh, true);
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var armed = loop.Time.WhenTimerArmed(StuckFrameBound, IsStuckFrameBound);
            await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await waiting.Task.Bound().ConfigureAwait(false);
            await armed.Bound().ConfigureAwait(false);

            // The frame is still held when the 5 s re-judge deadline passes: the re-judge resets the stream
            // and goes back to the control loop (OT-SES-259). Nothing closes.
            loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds));
            await finished.Task.Bound().ConfigureAwait(false);
            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode} at the deadline"
            );
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at the deadline"
            );

            // The peer takes the frame: the whole MESSAGE arrives, then the RESET internal-error.
            gate.Release();
            var message = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(message.Type == FrameType.Message, $"got {message.Type}");
            Expect.That(
                message.Payload.Length == PacedHandler.PayloadBytes,
                $"payload {message.Payload.Length}"
            );
            var after = await stream
                .ReadAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(after.IsEmpty, $"a frame of {after.Length} bytes after the MESSAGE");
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                $"reset {stream.PeerReset}"
            );
            Expect.That(connected.Client.Client.CloseCode is null, "client closed");
            Expect.That(connected.Server.Server.CloseCode is null, "server closed");
            Volatile.Write(ref holdOnRefresh, false);
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-renewed";
            _ = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    public async Task OtSes510_AFrameThePeerNeverTakesClosesTheSessionAtTheStartedFrameCeiling()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var (stream, armed) = await HoldBoardFrameAsync(loop, connected, paced, gate)
                .ConfigureAwait(false);

            // The peer cancels and then never takes the held frame: the stream cancel does not cut the
            // frame, and the session's own bound, 30 s from the start of its write, ends the stuck connection.
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await Task.WhenAny(paced.CallCancelled, connected.Server.Transport.WhenClosed)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at the cancel"
            );
            await armed.Bound().ConfigureAwait(false);
            loop.Time.Advance(StuckFrameBound - TimeSpan.FromSeconds(1));
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} before the bound"
            );
            loop.Time.Advance(TimeSpan.FromSeconds(1));
            await LoopbackTests
                .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            await paced.Returned.Bound().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Opens a board stream and holds its next <c>MESSAGE</c> in the Kestrel transport. The task returned with the stream
    /// completes when the 30 s bound of that frame is armed, which its write start does (OT-SES-943).
    /// </summary>
    private static async Task<(IDuplexStream Stream, Task Armed)> HoldBoardFrameAsync(
        Loopback loop,
        Connected connected,
        PacedHandler paced,
        TransportGate gate
    )
    {
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await paced.Started.Bound().ConfigureAwait(false);
        var armed = loop.Time.WhenTimerArmed(StuckFrameBound, IsStuckFrameBound);
        gate.Arm();
        paced.Next();
        await gate.Holding.Bound().ConfigureAwait(false);
        await armed.Bound().ConfigureAwait(false);
        return (stream, armed);
    }

    /// <summary>
    /// ws-frame-the-peer-does-not-take-ends-the-session: the transport takes no byte of the frame of a call, and no cancel
    /// is involved. At 29,999 ms after the start of the write the connection is open; at 30,000 ms the server aborts the
    /// transport with no close frame and reports the session closed overloaded (OT-SES-943).
    /// </summary>
    [Test]
    public async Task OtSes943_AFrameThePeerDoesNotTakeEndsTheSessionAt30SecondsFromTheStartOfItsWrite()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            _ = await HoldBoardFrameAsync(loop, connected, paced, gate).ConfigureAwait(false);
            loop.Time.Advance(StuckFrameBound - TimeSpan.FromMilliseconds(1));
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at 29,999 ms"
            );
            Expect.That(
                !connected.Server.Transport.WhenClosed.IsCompleted,
                "the connection ended before 30 s"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await LoopbackTests
                .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            await paced.Returned.Bound().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// R2.2 (OT-SES-943): a cross-stream bounded RESET (answering a peer RESET on stream A while stream B's frame is held
    /// on the wire) waits past 2 s on the session clock and delivers its RESET answer when released, keeping the session open.
    /// </summary>
    [Test]
    public async Task OtSes943_ABoundResetBehindAnotherStreamsHeldFrameWaitsPast2SecondsAndSucceedsWhenReleased()
    {
        var handler = new BoardAndChatHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            var chat = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await chat.WriteAsync(Frames.Chat(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.ChatStarted.Bound().ConfigureAwait(false);

            var board = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.BoardStarted.Bound().ConfigureAwait(false);

            gate.Arm();
            handler.SendBoard();
            await gate.Holding.Bound().ConfigureAwait(false);

            // Reset stream A while stream B holds the wire: AnswerResetAsync calls ResetStreamAsync(bound: true).
            await chat.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () => duplex.WriteUsers == 2,
                    "the bounded RESET waits behind stream B's held frame"
                )
                .ConfigureAwait(false);

            // Past 2 s (the old close/reset bound): the session stays open.
            loop.Time.Advance(TimeSpan.FromSeconds(5));
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at 5 s"
            );

            gate.Release();
            await BudgetTests
                .WaitUntil(
                    () =>
                        chat.PeerReset is not null || connected.Client.Client.CloseCode is not null,
                    "stream A received its RESET answer"
                )
                .ConfigureAwait(false);
            Expect.That(chat.PeerReset == StreamResetCode.Cancel, $"answer {chat.PeerReset}");
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode}"
            );
            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// R2.1 &amp; R2.2 (OT-SES-943): a cross-stream bounded RESET waiting behind queued frames stays open past 2 s up to
    /// 29,999 ms of its own 30 s wait, and at 30,000 ms claims <c>overloaded</c> before aborting and completes
    /// <see cref="IDuplexSession.WhenClosed"/> immediately without entering <c>SendCloseAsync</c> after the abort.
    /// </summary>
    [Test]
    public async Task OtSes943_ABoundResetWaitTimeoutClaimsOverloadedAt30Seconds()
    {
        var handler = new BoardAndChatHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            var chat = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await chat.WriteAsync(Frames.Chat(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.ChatStarted.Bound().ConfigureAwait(false);

            var board1 = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board1
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.BoardStarted.Bound().ConfigureAwait(false);

            var board2 = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board2
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.SecondBoardStarted.Bound().ConfigureAwait(false);

            // Frame 1 on board1 starts at t = 0 (30 s frame bound at t = 30 s), and frame 2 on board2 queues behind it on _write.
            gate.Arm();
            handler.SendBoard();
            await gate.Holding.Bound().ConfigureAwait(false);
            handler.SendSecondBoard();
            await BudgetTests
                .WaitUntil(() => duplex.WriteUsers == 2, "frame 2 queued behind frame 1")
                .ConfigureAwait(false);

            // At t = 10 s, reset stream A: its bounded RESET arms a 30 s wait timer for t = 40 s behind frame 2.
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            var resetBoundArmed = loop.Time.WhenTimerArmed(
                StuckFrameBound,
                state => !IsStuckFrameBound(state)
            );
            await chat.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await resetBoundArmed.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => duplex.WriteUsers == 3, "bounded RESET queued behind frame 2")
                .ConfigureAwait(false);

            // At t = 20 s, release frame 1 so all of its flushes complete and it disarms its t = 30 s bound;
            // arm the gate synchronously when frame 2 arms its own 30 s bound (t = 50 s) before frame 2 writes.
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            var sawFrame2 = false;
            var frame2BoundArmed = loop.Time.WhenTimerArmed(
                StuckFrameBound,
                state =>
                {
                    if (!IsStuckFrameBound(state))
                    {
                        return false;
                    }

                    Volatile.Write(ref sawFrame2, true);
                    return true;
                }
            );
            var armFrame2 = 1;
            loop.Time.AfterTimerArmed = () =>
            {
                if (Volatile.Read(ref sawFrame2) && Interlocked.Exchange(ref armFrame2, 0) == 1)
                {
                    gate.Arm();
                }
            };
            gate.Release();
            await frame2BoundArmed.Bound().ConfigureAwait(false);
            loop.Time.AfterTimerArmed = null;
            await gate.Holding.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () => duplex.WriteUsers == 2,
                    "frame 1 released _write; frame 2 and bounded RESET remain"
                )
                .ConfigureAwait(false);

            // At t = 39,999 ms (29,999 ms of the bounded RESET's wait, 19,999 ms of frame 2): still open.
            loop.Time.Advance(TimeSpan.FromMilliseconds(19_999));
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at 29,999 ms of bound reset wait"
            );

            // At t = 40,000 ms (30,000 ms of the bounded RESET's wait; frame 2 still has 10 s left):
            // SendResetAsync's bound timeout fires, claims Overloaded before aborting, and completes WhenClosed without waiting 2 s.
            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await LoopbackTests
                .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
        }
        finally
        {
            loop.Time.AfterTimerArmed = null;
            gate.Release();
        }
    }

    /// <summary>
    /// Blocker 2 (OT-SES-241): disposing a duplex while <c>ReceiveLoopAsync</c> waits in bounded
    /// <c>SendFrameAsync</c> (answering a peer RESET) behind a write that ignores abort cancels the bounded wait via
    /// <c>_run.Token</c> so <c>DisposeAsync</c> finishes immediately instead of stalling 30 s on <c>Join(_receive)</c>.
    /// </summary>
    [Test]
    public async Task OtSes241_DisposeWhileReceiveLoopAwaitsBoundedResetCompletesImmediately()
    {
        var handler = new BoardAndChatHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            var chat = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await chat.WriteAsync(Frames.Chat(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.ChatStarted.Bound().ConfigureAwait(false);

            var board = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.BoardStarted.Bound().ConfigureAwait(false);

            gate.Arm(holdPastCancel: true);
            handler.SendBoard();
            await gate.Holding.Bound().ConfigureAwait(false);

            await chat.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () => duplex.WriteUsers == 2,
                    "receive loop waits in bounded SendFrameAsync behind held write"
                )
                .ConfigureAwait(false);

            // Do not advance the 30 s manual clock: DisposeAsync must cancel the bounded wait via _run.Token immediately.
            await duplex
                .DisposeAsync()
                .Within("dispose while receive loop awaits bounded reset")
                .ConfigureAwait(false);
            Expect.That(duplex.WhenClosed.IsCompleted, "WhenClosed did not complete on dispose");
            Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Should 1 (OT-SES-241): when a local close already claimed the close code and waits behind a held wire frame
    /// whose transport ignores abort, <c>DisposeAsync</c> still completes <c>WhenClosed</c> and fires the host's
    /// closed callback immediately.
    /// </summary>
    [Test]
    public async Task OtSes241_DisposeAfterLocalCloseClaimedWhileWriteIgnoresAbortCompletesWhenClosed()
    {
        var paced = new PacedHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(paced, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            var board = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await paced.Started.Bound().ConfigureAwait(false);

            gate.Arm(holdPastCancel: true);
            paced.Next();
            await gate.Holding.Bound().ConfigureAwait(false);

            var closing = duplex
                .CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                .AsTask();
            await BudgetTests
                .WaitUntil(
                    () => duplex.CloseCode == SessionCloseCode.GoingAway && duplex.WriteUsers == 2,
                    "local close claimed GoingAway and waits behind held write"
                )
                .ConfigureAwait(false);

            await duplex
                .DisposeAsync()
                .Within("dispose after local close while write ignores abort")
                .ConfigureAwait(false);
            Expect.That(duplex.WhenClosed.IsCompleted, "WhenClosed did not complete on dispose");
            Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
            await closing.Bound().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Should 4 (OT-SES-241): when an unbounded reset (<c>ResetAbandonedAsync</c> -> detached <c>SendResetAsync</c>
    /// with <c>bound: false</c>) waits on <c>_write</c> behind an in-flight write whose transport ignores abort,
    /// <c>DisposeAsync</c> cancels the wait via <c>_run.Token</c>, releases the reset budget charge, and frees the
    /// host session slot promptly without hanging.
    /// </summary>
    [Test]
    public async Task OtSes241_DisposeWhileUnboundedResetWaitsBehindHeldWriteCompletesImmediately()
    {
        var handler = new HeldBoardAndHungBoardHandler();
        var gate = new TransportGate();
        var rejudgeDeadline = TimeSpan.FromSeconds(5);
        var holdOnRefresh = false;
        await using var loop = await Loopback
            .StartAsync(
                handler,
                gate: gate,
                rejudgeDeadline: rejudgeDeadline,
                onCredentialRefreshed: _ =>
                {
                    if (!Volatile.Read(ref holdOnRefresh))
                    {
                        return;
                    }

                    // REFRESHED has already been written; hold stream 1's frame ignoring abort before RejudgeLiveAsync runs.
                    gate.Arm(holdPastCancel: true);
                    handler.SendChat();
                    if (!gate.Holding.Wait(TestBounds.Limit))
                    {
                        throw new TimeoutException(
                            "the chat frame write did not reach the transport"
                        );
                    }
                }
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var rejudgeWaiting = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
        try
        {
            // Stream 1 (feed, roles: null): ready to send a frame held on the wire ignoring abort (not demoted by refresh).
            var chat = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await chat.WriteAsync(Frames.Open("v1/public/feed"), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.ChatStarted.Bound().ConfigureAwait(false);

            // Stream 2 (board): hangs ignoring cancellation so demoting REFRESH times out into ResetAbandonedAsync (bound: false).
            var board = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await board
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.BoardStarted.Bound().ConfigureAwait(false);

            Volatile.Write(ref holdOnRefresh, true);
            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var deadlineArmed = loop.Time.WhenTimerArmed(rejudgeDeadline);
            await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await rejudgeWaiting.Task.Bound().ConfigureAwait(false);
            await deadlineArmed.Bound().ConfigureAwait(false);
            var heldBeforeReset = duplex.BufferedBytes;

            loop.Time.Advance(rejudgeDeadline);
            await BudgetTests
                .WaitUntil(
                    () => duplex.WriteUsers == 2 && duplex.BufferedBytes > heldBeforeReset,
                    "unbounded reset waits behind held write and holds its budget charge"
                )
                .ConfigureAwait(false);

            await connected
                .Server.DisposeAsync()
                .Within("dispose session while unbounded reset waits behind held write")
                .ConfigureAwait(false);
            Expect.That(duplex.WhenClosed.IsCompleted, "WhenClosed did not complete on dispose");
            Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
            await BudgetTests
                .WaitUntil(
                    () => duplex.BufferedBytes <= heldBeforeReset,
                    "unbounded reset released its budget charge on dispose"
                )
                .ConfigureAwait(false);
        }
        finally
        {
            handler.Release();
            gate.Release();
        }
    }

    private sealed class HeldBoardAndHungBoardHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _chatStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _chatSend = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _boardStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task ChatStarted => _chatStarted.Task;

        internal Task BoardStarted => _boardStarted.Task;

        internal void SendChat() => _chatSend.TrySetResult();

        internal void Release() => _release.TrySetResult();

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (operation.Operation.Key == "v1/public/feed")
            {
                _chatStarted.TrySetResult();
                await _chatSend.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                await operation
                    .WriteMessageAsync(new byte[PacedHandler.PayloadBytes], cancellationToken)
                    .ConfigureAwait(false);
                await _release.Task.ConfigureAwait(false);
                return;
            }

            _boardStarted.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }
    }

    private sealed class BoardAndChatHandler : IOperationHandler
    {
        private readonly HoldHandler _chat = new();
        private readonly TaskCompletionSource _boardStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _secondBoardStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _boardSend = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _secondBoardSend = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _boards;

        internal Task ChatStarted => _chat.Started;

        internal Task BoardStarted => _boardStarted.Task;

        internal Task SecondBoardStarted => _secondBoardStarted.Task;

        internal void SendBoard() => _boardSend.TrySetResult();

        internal void SendSecondBoard() => _secondBoardSend.TrySetResult();

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (operation.Operation.Key == "v1/items/chat/{id}")
            {
                await _chat.HandleAsync(operation, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (operation.Operation.Key != "v1/boards/open/{id}")
            {
                await new ItemHandler()
                    .HandleAsync(operation, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var index = Interlocked.Increment(ref _boards);
            if (index == 1)
            {
                _boardStarted.TrySetResult();
                await _boardSend.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _secondBoardStarted.TrySetResult();
                await _secondBoardSend.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var payload = new byte[PacedHandler.PayloadBytes];
            await operation.WriteMessageAsync(payload, cancellationToken).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
    }
}
