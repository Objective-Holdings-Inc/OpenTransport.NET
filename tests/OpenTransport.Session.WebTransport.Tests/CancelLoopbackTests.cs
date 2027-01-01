// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-501 over a real WebTransport loopback: a client <c>cancel</c> stops a handler, whichever path sees the
/// peer abort (the watch of the reading side, the watch of the writing side, a read, a write), a graceful
/// half-close does not, and a reset after the handler returned or racing its return ends the call once. A code
/// the table does not hold is <c>internal-error</c> (OT-SES-500).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class CancelLoopbackTests
{
    private const int ControlReadHold = 1;
    private const int RaceCalls = 30;

    /// <summary>A <c>cancel</c> stops a handler that waits without reading, with the code, for each call shape.</summary>
    [Test]
    [Arguments("v1/items/get/{id}")]
    [Arguments("v1/items/watch")]
    [Arguments("v1/items/sync")]
    public async Task OtSes501_ClientCancelStopsAGatedHandler(string operation)
    {
        var handler = new GateHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var stream = await OpenAsync(connected, operation).ConfigureAwait(false);
            await handler.Entered.Task.Bound().ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await ExpectCancelledAsync(handler, StreamResetCode.Cancel).ConfigureAwait(false);
            Expect.That(!handler.Gate.Task.IsCompleted, "the gate was released");
            await ExpectReleasedAsync(connected).ConfigureAwait(false);
        }
        finally
        {
            handler.Gate.TrySetResult();
        }
    }

    /// <summary>
    /// <c>RESET_STREAM</c> alone (the client aborts only its sending side, so no <c>STOP_SENDING</c>) stops a
    /// handler that neither reads nor writes: only the watch of the reading side can see it. The second
    /// <c>MESSAGE</c> went in the same write as the first, which the handler read, so it reached the server and is
    /// still unread when the reset arrives. A code the table does not hold is <c>internal-error</c>.
    /// </summary>
    [Test]
    [Arguments(0u, StreamResetCode.Cancel)]
    [Arguments(200u, StreamResetCode.InternalError)]
    [Arguments(300u, StreamResetCode.InternalError)]
    public async Task OtSes501_ResetStreamAloneStopsAHandlerWithDataUnread(
        uint code,
        StreamResetCode expected
    )
    {
        var handler = new GateHandler(readFrames: 1);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var message = FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64]));
            await using var raw = await OpenRawAsync(
                    connected,
                    [.. Frames.Open("v1/items/sync"), .. message, .. message]
                )
                .ConfigureAwait(false);
            await handler.Entered.Task.Bound().ConfigureAwait(false);
            raw.Abort(QuicAbortDirection.Write, code);
            await ExpectCancelledAsync(handler, expected).ConfigureAwait(false);
            await ExpectReleasedAsync(connected).ConfigureAwait(false);
        }
        finally
        {
            handler.Gate.TrySetResult();
        }
    }

    /// <summary>
    /// With the reset watches held, a write that fails on the client's <c>STOP_SENDING</c> is the first to see
    /// the abort. Peer reset is observed on the failing write before <c>CancelCall</c> cancels the call token
    /// (async cancel); the handler treats that OCE as owner cancel, not a handler fault answered with a 500
    /// (OT-SES-410). An unmapped code is <c>internal-error</c>.
    /// </summary>
    [Test]
    [Arguments(0u, StreamResetCode.Cancel)]
    [Arguments(300u, StreamResetCode.InternalError)]
    public async Task OtSes501_AbortSeenByAWriteCancelsTheCall(uint code, StreamResetCode expected)
    {
        var mapped = 0;
        var handler = new GateHandler(writeUntilRefused: true);
        await using var loop = await Loopback
            .StartAsync(handler, onExceptionMapped: (_, _, _) => Interlocked.Increment(ref mapped))
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.ResetWatchHeld = hold.Task;
        try
        {
            await using var raw = await OpenRawAsync(connected, Frames.Get()).ConfigureAwait(false);
            await handler.Entered.Task.Bound().ConfigureAwait(false);
            raw.Abort(QuicAbortDirection.Read, code);
            handler.Gate.TrySetResult();
            await ExpectCancelledAsync(handler, expected).ConfigureAwait(false);
            await ExpectReleasedAsync(connected).ConfigureAwait(false);
            Expect.That(mapped == 0, $"OnExceptionMapped invoked {mapped} time(s) for write abort");
        }
        finally
        {
            hold.TrySetResult();
            handler.Gate.TrySetResult();
        }
    }

    /// <summary>
    /// With the reset watches held, a read that fails on the client's <c>RESET_STREAM</c> is the first to see the
    /// abort. Peer reset is observed on the failing read before <c>CancelCall</c> cancels the call token
    /// (async cancel); the handler does not take the end of the read for a FIN and go on. An unmapped code is
    /// <c>internal-error</c>.
    /// </summary>
    [Test]
    [Arguments(0u, StreamResetCode.Cancel)]
    [Arguments(300u, StreamResetCode.InternalError)]
    public async Task OtSes501_AbortSeenByAReadCancelsTheCall(uint code, StreamResetCode expected)
    {
        var mapped = 0;
        var handler = new GateHandler(readFrames: GateHandler.ToEnd);
        await using var loop = await Loopback
            .StartAsync(handler, onExceptionMapped: (_, _, _) => Interlocked.Increment(ref mapped))
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.ResetWatchHeld = hold.Task;
        try
        {
            await using var raw = await OpenRawAsync(connected, Frames.Open("v1/items/sync"))
                .ConfigureAwait(false);
            await handler.Started.Task.Bound().ConfigureAwait(false);
            raw.Abort(QuicAbortDirection.Write, code);
            await ExpectCancelledAsync(handler, expected).ConfigureAwait(false);
            Expect.That(!handler.Gate.Task.IsCompleted, "the gate was released");
            await ExpectReleasedAsync(connected).ConfigureAwait(false);
            Expect.That(mapped == 0, $"OnExceptionMapped invoked {mapped} time(s) for read abort");
        }
        finally
        {
            hold.TrySetResult();
            handler.Gate.TrySetResult();
        }
    }

    /// <summary>A client that ends its direction with a FIN is not cancelling: the handler answers.</summary>
    [Test]
    [Arguments("v1/items/upload")]
    [Arguments("v1/items/sync")]
    public async Task OtSes501_HalfCloseDoesNotCancel(string operation)
    {
        var handler = new GateHandler(readFrames: GateHandler.ToEnd);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenAsync(connected, operation).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await handler.Entered.Task.Bound().ConfigureAwait(false);
        handler.Gate.TrySetResult();
        await ExpectEndAsync(stream).ConfigureAwait(false);
        await handler.Completed.Task.Bound().ConfigureAwait(false);
        Expect.That(!handler.Cancelled.Task.IsCompleted, "the half-close cancelled the handler");
        await LoopbackTests
            .WaitForSlotsAsync(connected.Server.Server, 0)
            .Bound()
            .ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>
    /// A client that already sent its FIN cancels with <c>STOP_SENDING</c> alone: the server has read the client
    /// direction to its end, and the cancel still stops the handler.
    /// </summary>
    [Test]
    [Arguments("v1/items/upload")]
    [Arguments("v1/items/sync")]
    public async Task OtSes501_CancelAfterHalfCloseStopsTheHandler(string operation)
    {
        var handler = new GateHandler(readFrames: GateHandler.ToEnd);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var stream = await OpenAsync(connected, operation).ConfigureAwait(false);
            await stream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            await handler.Entered.Task.Bound().ConfigureAwait(false);
            await stream
                .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await ExpectCancelledAsync(handler, StreamResetCode.Cancel).ConfigureAwait(false);
            await ExpectReleasedAsync(connected).ConfigureAwait(false);
        }
        finally
        {
            handler.Gate.TrySetResult();
        }
    }

    /// <summary>A reset after the handler returned changes nothing, and the session serves the next call.</summary>
    [Test]
    public async Task OtSes501_ResetAfterTheHandlerReturnedIsANoOp()
    {
        var handler = new GateHandler();
        handler.Gate.TrySetResult();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenAsync(connected, "v1/items/get/{id}").ConfigureAwait(false);
        await ExpectEndAsync(stream).ConfigureAwait(false);
        await handler.Completed.Task.Bound().ConfigureAwait(false);
        await LoopbackTests
            .WaitForSlotsAsync(connected.Server.Server, 0)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var next = await OpenAsync(connected, "v1/items/get/{id}").ConfigureAwait(false);
        await ExpectEndAsync(next).ConfigureAwait(false);
        Expect.That(handler.Calls == 2, $"calls {handler.Calls}");
        Expect.That(!handler.Cancelled.Task.IsCompleted, "a finished call was cancelled");
        await LoopbackTests
            .WaitForSlotsAsync(connected.Server.Server, 0)
            .Bound()
            .ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>
    /// A reset racing the handler's own return ends the call once: the handler either answered or was cancelled,
    /// never failed. The interleaving is probabilistic by design, so one session runs it <see cref="RaceCalls"/>
    /// times; the deterministic orderings are <see cref="OtSes501_AbortSeenByAWriteCancelsTheCall"/> and
    /// <see cref="OtSes501_AbortSeenByAReadCancelsTheCall"/>.
    /// </summary>
    [Test]
    public async Task OtSes501_ResetRacingTheReturnEndsTheCallOnce()
    {
        var handler = new RaceHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var i = 0; i < RaceCalls; i++)
        {
            var stream = await OpenAsync(connected, "v1/items/get/{id}").ConfigureAwait(false);
            var call = await handler.Calls.ReadAsync().Bound().ConfigureAwait(false);
            var reset = Task.Run(async () =>
                await stream.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            );
            call.Gate.TrySetResult();
            await reset.Bound().ConfigureAwait(false);
            var end = await call.Ended.Task.Bound().ConfigureAwait(false);
            if (end == RaceEnd.Failed)
            {
                throw new InvalidOperationException($"Call {i} failed.", call.Failure);
            }

            await LoopbackTests
                .WaitForSlotsAsync(connected.Server.Server, 0)
                .Bound()
                .ConfigureAwait(false);
            // OpenTransport.NET-archive#178: the call object is new for each run of the handler, so its own count cannot see a second
            // run; the handler counts its runs, one per call.
            Expect.That(call.Ends == 1, $"call {i} ended {call.Ends} times");
            Expect.That(
                handler.Invocations == i + 1,
                $"the handler ran {handler.Invocations} times for {i + 1} calls"
            );
        }

        Expect.That(connected.Server.Server.LiveCount == 0, "the streams are released");
        await WaitAtRestAsync(connected.Server.Server).Bound().ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>
    /// Waits until the session holds only what an idle WebTransport session holds: the one byte its control stream
    /// read holds while it waits for the next frame (OT-SES-950). Bytes a call kept would hold it above that.
    /// </summary>
    internal static async Task WaitAtRestAsync(SessionServer server)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        while (server.QueuedBytes != ControlReadHold)
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Queued bytes stayed at {server.QueuedBytes}; wanted {ControlReadHold}."
                );
            }

            await Task.Yield();
        }
    }

    private static async Task ExpectCancelledAsync(GateHandler handler, StreamResetCode expected)
    {
        await handler.Ended.Bound().ConfigureAwait(false);
        if (handler.Failed.Task.IsCompleted)
        {
            var failure = await handler.Failed.Task.ConfigureAwait(false);
            throw new InvalidOperationException("The handler failed.", failure);
        }

        Expect.That(handler.Cancelled.Task.IsCompleted, "the handler was not cancelled");
        Expect.That(
            handler.ResetSeen == expected,
            $"reset {handler.ResetSeen?.ToString() ?? "null"}, wanted {expected}"
        );
    }

    private static async Task ExpectReleasedAsync(Connected connected)
    {
        await LoopbackTests
            .WaitForSlotsAsync(connected.Server.Server, 0)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(connected.Server.Server.LiveCount == 0, "the stream is released");
        await WaitAtRestAsync(connected.Server.Server).Bound().ConfigureAwait(false);
        ExpectOpen(connected);
    }

    private static async Task<IDuplexStream> OpenAsync(Connected connected, string operation)
    {
        var parameters = operation.EndsWith("{id}", StringComparison.Ordinal)
            ? new[] { new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId)) }
            : [];
        return await connected
            .Client.Client.OpenCallAsync(new Open(operation, parameters), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A reset inside a frame is not a clean end (OT-SES-102): the read returns the bytes of the frame so far, which the
    /// codec refuses as <c>under-read</c>, and only the next read is the empty end. The peer's reset is seen.
    /// </summary>
    [Test]
    public async Task OtSes102_AResetInsideAFrameSurfacesTheBytesSoFarBeforeTheEnd()
    {
        var handler = new ReadTwiceHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        // The first arming is the read of OPEN; the second is the read of the MESSAGE whose bytes are buffered.
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armedCount = 0;
        connected.Server.FrameDeadlineArmed = () =>
        {
            if (Interlocked.Increment(ref armedCount) == 2)
            {
                armed.TrySetResult();
            }
        };
        var whole = FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64]));
        await using var raw = await OpenRawAsync(
                connected,
                [.. Frames.Open("v1/items/sync"), .. whole.AsSpan(0, 13).ToArray()]
            )
            .ConfigureAwait(false);
        await armed.Task.Bound().ConfigureAwait(false);
        raw.Abort(QuicAbortDirection.Write, 0);

        var first = await handler.First.Task.Bound().ConfigureAwait(false);
        Expect.That(first.Length is > 0 and < 67, $"the first read returned {first.Length} bytes");
        var reason = FrameCodec.TryRead(
            first,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.UnderRead, $"the codec said {reason}");
        var second = await handler.Second.Task.Bound().ConfigureAwait(false);
        Expect.That(second.Length == 0, $"the second read returned {second.Length} bytes");
        var seen = await handler.ResetSeen.Task.Bound().ConfigureAwait(false);
        Expect.That(
            seen == StreamResetCode.Cancel,
            $"the peer's reset was {seen?.ToString() ?? "none"}"
        );
    }

    /// <summary>A stream the test aborts one side of at a time, written in one write.</summary>
    private static async Task<WebTransportStream> OpenRawAsync(Connected connected, byte[] bytes)
    {
        var raw = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await raw.WriteAsync(bytes, CancellationToken.None).Bound().ConfigureAwait(false);
        return raw;
    }

    private static async Task ExpectEndAsync(IDuplexStream stream)
    {
        var end = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"got {end.Type}");
    }

    private static void ExpectOpen(Connected connected)
    {
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }
}
