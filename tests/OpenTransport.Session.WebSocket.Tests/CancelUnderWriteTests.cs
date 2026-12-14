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
    /// <summary>The bound on a frame the peer does not take, counted from the cancel: the 30 s ceiling.</summary>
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
            var stream = await HoldBoardFrameAsync(connected, paced, gate).ConfigureAwait(false);
            var armed = loop.Time.WhenTimerArmed(StuckFrameBound, IsStuckFrameBound);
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
            var stream = await HoldBoardFrameAsync(connected, paced, gate).ConfigureAwait(false);
            var armed = loop.Time.WhenTimerArmed(StuckFrameBound, IsStuckFrameBound);

            // The peer cancels and then never takes the held frame: the stream cancel does not cut the
            // frame, and the session's own bound ends the stuck connection.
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

    /// <summary>Opens a board stream and holds its next <c>MESSAGE</c> in the Kestrel transport.</summary>
    private static async Task<IDuplexStream> HoldBoardFrameAsync(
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
        gate.Arm();
        paced.Next();
        await gate.Holding.Bound().ConfigureAwait(false);
        return stream;
    }
}
