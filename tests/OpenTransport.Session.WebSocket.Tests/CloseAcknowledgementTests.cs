// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;
using NetWebSocket = System.Net.WebSockets.WebSocket;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-241, OT-SES-930. A peer close is acknowledged and the duplex disposes while one of our
/// frame writes is stuck on the transport (OpenTransport.NET-archive#140). The client's transport is a
/// <see cref="HeldStream"/>: it holds the first binary frame write until that write is cancelled,
/// the peer that stopped reading after it closed <c>overloaded</c>, without kernel buffer sizes.
/// No step waits on time; every bound is a failure limit.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class CloseAcknowledgementTests
{
    [Test]
    public async Task OtSes241_APeerCloseIsAcknowledgedWhileAFrameWriteIsStuck()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        var closeBoundArmed = pair.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await closeBoundArmed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client close {pair.Client.CloseCode}"
        );

        // The frame being written is not cut for the close (OT-SES-942): the close that answers goes after it, and 2 s on the
        // session clock after the close was received the connection ends without a close frame.
        Expect.That(!write.IsCompleted, "the close cut the frame on the wire");
        pair.Time.Advance(WebSocketDuplex.CloseSendTimeout - TimeSpan.FromMilliseconds(1));
        Expect.That(!write.IsCompleted, "the connection ended before 2 s");
        pair.Time.Advance(TimeSpan.FromMilliseconds(1));
        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await ExpectNothingAfterTheCutAsync(pair).ConfigureAwait(false);
        await pair.Client.DisposeAsync().Bound().ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
    }

    /// <summary>
    /// ws-close-answered-while-a-frame-write-is-held: the transport of the client takes no byte, so the frame of its call is
    /// on the wire. The server closes the session overloaded. The client does not cut its frame for the close (OT-SES-942):
    /// a transport that takes the frame late finds it whole, and the close that answers goes after it. The code the client read
    /// stands.
    /// </summary>
    [Test]
    public async Task OtSes942_ACloseDoesNotCutTheFrameOnTheWireAndIsAnsweredAfterIt()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        var closeBoundArmed = pair.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await closeBoundArmed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client close {pair.Client.CloseCode}"
        );

        pair.Held.Release();
        await write.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => pair.Held.CloseFramesStarted == 1,
                "the answering close frame reached the transport"
            )
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"the code became {pair.Client.CloseCode}"
        );
    }

    /// <summary>
    /// A frame that has not started when the close arrives is abandoned (OT-SES-942, OT-SES-241): the frame on the wire is
    /// finished, and the frame of another stream that waited behind it is never written.
    /// </summary>
    [Test]
    public async Task OtSes942_AFrameThatHasNotStartedWhenTheCloseArrivesIsAbandoned()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var first = await pair.StartHeldWriteAsync().ConfigureAwait(false);
        var other = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var queued = other
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64])),
                CancellationToken.None
            )
            .AsTask();
        Expect.That(!queued.IsCompleted, "the second frame did not wait for the frame on the wire");

        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        pair.Held.Release();
        await first.Bound().ConfigureAwait(false);

        OperationCanceledException? abandoned = null;
        try
        {
            await queued.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            abandoned = ex;
        }

        Expect.That(abandoned is not null, "the frame that had not started was written");
        await BudgetTests
            .WaitUntil(
                () => pair.Held.CloseFramesStarted == 1,
                "the answering close frame reached the transport"
            )
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
        Expect.That(
            pair.Held.BinaryFramesStarted == 1,
            $"{pair.Held.BinaryFramesStarted} binary frames reached the transport"
        );
    }

    /// <summary>
    /// The call that resets a stream while another frame is on the wire waits behind it, and its token ends its wait: the
    /// RESET, claimed by then, goes out when the frame has been taken (OT-SES-920, OT-SES-943). It was never sent when the
    /// caller cancelled while it waited, although the stream was marked reset.
    /// </summary>
    [Test]
    public async Task OtSes920_AResetWhoseCallerCancelsWhileItWaitsBehindAFrameStillGoesOut()
    {
        await using var pair = await DuplexPair.StartAsync(holdOrdinal: 2).ConfigureAwait(false);
        await using var accepted = pair
            .Server.AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);
        var first = await pair.OpenStreamWithOpenAsync().ConfigureAwait(false);
        Expect.That(
            await accepted.MoveNextAsync().Bound().ConfigureAwait(false),
            "the server accepted no stream"
        );
        var server = accepted.Current;

        // The OPEN of a second stream is on the wire and not taken: the RESET of the first waits behind it.
        var second = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var open = second.WriteAsync(Frames.Chat(), CancellationToken.None).AsTask();
        await pair.Held.Holding.Bound().ConfigureAwait(false);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync().ConfigureAwait(false);
        OperationCanceledException? stopped = null;
        try
        {
            await first
                .ResetAsync(StreamResetCode.Cancel, cancelled.Token)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            stopped = ex;
        }

        Expect.That(stopped is not null, "the cancelled caller was not released");

        pair.Held.Release();
        await open.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => server.PeerReset is not null, "the RESET reached the server")
            .ConfigureAwait(false);
        Expect.That(server.PeerReset == StreamResetCode.Cancel, $"reset {server.PeerReset}");
    }

    /// <summary>
    /// The answer to a RESET of the peer waits behind the frame on the wire, and the side decides to close meanwhile: the
    /// answer is owed to nobody (OT-SES-241), and it must not end the connection, because the close frame goes after the frame
    /// on the wire and after no other (OT-SES-942).
    /// </summary>
    [Test]
    public async Task OtSes942_ACloseThatWaitsBehindTheAnswerToAResetStillSendsItsCloseFrame()
    {
        await using var pair = await DuplexPair.StartAsync(holdOrdinal: 2).ConfigureAwait(false);
        await using var accepted = pair
            .Server.AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);
        var first = await pair.OpenStreamWithOpenAsync().ConfigureAwait(false);
        Expect.That(
            await accepted.MoveNextAsync().Bound().ConfigureAwait(false),
            "the server accepted no stream"
        );

        // The OPEN of a second stream is on the wire and not taken. The server resets the first stream: the client reads
        // the RESET, and its answer waits behind that frame.
        var second = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var open = second.WriteAsync(Frames.Chat(), CancellationToken.None).AsTask();
        await pair.Held.Holding.Bound().ConfigureAwait(false);
        await accepted
            .Current.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => first.PeerReset is not null && pair.Client.WriteUsers == 2,
                "the client read the RESET and its answer waits behind the frame"
            )
            .ConfigureAwait(false);

        // The client decides to close while its answer waits: the close queues behind the answer for the writer.
        var closing = pair
            .Client.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
            .AsTask();
        pair.Held.Release();
        await open.Bound().ConfigureAwait(false);
        await closing.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.BinaryFramesStarted == 2,
            $"{pair.Held.BinaryFramesStarted} binary frames reached the transport"
        );
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// R1.1 (OT-SES-942, OT-SES-943): a RESET deferred behind the same stream's in-flight frame is abandoned when the
    /// session closes during that frame; the close frame goes after the in-flight frame and after no other, and the
    /// deferred RESET's budget charge is released.
    /// </summary>
    [Test]
    public async Task OtSes942_ADeferredResetIsAbandonedWhenTheSessionClosesDuringTheFrameOnTheWire()
    {
        await using var pair = await DuplexPair.StartAsync(holdOrdinal: 2).ConfigureAwait(false);
        var first = await pair.OpenStreamWithOpenAsync().ConfigureAwait(false);
        var write = first
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64])),
                CancellationToken.None
            )
            .AsTask();
        await pair.Held.Holding.Bound().ConfigureAwait(false);

        // Reset the same stream while its frame is on the wire: TryDeferReset attaches the RESET to this write.
        await first
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var closeBoundArmed = pair.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await closeBoundArmed.Bound().ConfigureAwait(false);

        pair.Held.Release();
        await write.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => pair.Held.CloseFramesStarted == 1,
                "the answering close frame reached the transport"
            )
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.BinaryFramesStarted == 2,
            $"{pair.Held.BinaryFramesStarted} binary frames reached the transport (deferred RESET was sent after close)"
        );
        Expect.That(
            pair.Client.BufferedBytes == 0,
            $"{pair.Client.BufferedBytes} buffered bytes remained after abandoning deferred RESET"
        );
    }

    /// <summary>
    /// R1.1 (OT-SES-943): a deferred RESET written after the same stream's in-flight frame gets its own 30 s bound from
    /// the start of the RESET's write, rather than sharing the first frame's remaining timer.
    /// </summary>
    [Test]
    public async Task OtSes943_ADeferredResetGetsItsOwn30SecondBound()
    {
        await using var pair = await DuplexPair.StartAsync(holdOrdinal: 2).ConfigureAwait(false);
        var first = await pair.OpenStreamWithOpenAsync().ConfigureAwait(false);
        var write = first
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64])),
                CancellationToken.None
            )
            .AsTask();
        await pair.Held.Holding.Bound().ConfigureAwait(false);

        // 20 s of the first frame pass; reset defers onto this write, and the deferred RESET itself is held on the wire.
        pair.Time.Advance(TimeSpan.FromSeconds(20));
        await first
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var rearmed = pair.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds),
            state =>
                state is ValueTuple<WebSocketDuplex, long> timer
                && ReferenceEquals(timer.Item1, pair.Client)
        );
        pair.Held.ReleaseAndHoldNext();
        await pair.Held.Holding.Bound().ConfigureAwait(false);
        await rearmed.Bound().ConfigureAwait(false);

        // 29,999 ms from the start of the deferred RESET's write (49,999 ms total): still open.
        pair.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds) - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            pair.Client.CloseCode is null,
            $"client closed {pair.Client.CloseCode} at 29,999 ms of the deferred RESET"
        );

        pair.Time.Advance(TimeSpan.FromMilliseconds(1));
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client close {pair.Client.CloseCode}"
        );
        await ExpectCancelledAsync(write).ConfigureAwait(false);
    }

    /// <summary>
    /// R5.1 (OT-SES-942): when a local close already claimed the close code and waits behind a held wire frame, a
    /// concurrent silent close (<see cref="WebSocketDuplex.LoseConnection"/>) must not complete
    /// <see cref="IDuplexSession.WhenClosed"/> early before the winning close frame has been written.
    /// </summary>
    [Test]
    public async Task OtSes942_SilenceCloseWhileAnotherCloseWaitsDoesNotCompleteWhenClosedEarly()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        var closeBoundArmed = pair.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        var closing = pair
            .Client.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
            .AsTask();
        await closeBoundArmed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.GoingAway,
            $"client close {pair.Client.CloseCode}"
        );
        Expect.That(
            !pair.Client.WhenClosed.IsCompleted,
            "WhenClosed completed before the close frame went out"
        );

        // A losing silent close does not complete WhenClosed while SendCloseAsync still waits behind the wire frame.
        pair.Client.LoseConnection();
        Expect.That(
            !pair.Client.WhenClosed.IsCompleted,
            "the losing silent close completed WhenClosed prematurely"
        );
        Expect.That(!closing.IsCompleted, "CloseAsync completed before the held frame finished");

        pair.Held.Release();
        await write.Bound().ConfigureAwait(false);
        await closing.Bound().ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// Dispose after a peer close while a frame is still on the wire aborts the wire immediately rather than waiting
    /// up to 2 s in <c>AcknowledgeCloseAsync</c> inside <c>Join(_receive)</c>.
    /// </summary>
    [Test]
    public async Task OtSes241_DisposeAfterPeerCloseWhileAFrameWriteIsStuckAbortsImmediately()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        var closeBoundArmed = pair.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await closeBoundArmed.Bound().ConfigureAwait(false);

        // Do not advance the 2 s manual clock: DisposeAsync must abort immediately and keep Overloaded.
        await pair.Client.DisposeAsync().Within("dispose after peer close").ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client close {pair.Client.CloseCode}"
        );
        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await ExpectNothingAfterTheCutAsync(pair).ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
    }

    /// <summary>
    /// Blocker 1 (OT-SES-940, OT-SES-942): when the silence timer expires while a frame is on the wire, finishing that
    /// frame claims <c>going-away</c> before releasing the write lock so a queued frame behind it cannot start before
    /// the empty close frame.
    /// </summary>
    [Test]
    public async Task OtSes940_AQueuedFrameDoesNotStartAfterSilenceExpiresDuringTheFrameOnTheWire()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var first = await pair.StartHeldWriteAsync().ConfigureAwait(false);
        var other = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var queued = other
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64])),
                CancellationToken.None
            )
            .AsTask();
        await BudgetTests
            .WaitUntil(
                () => pair.Client.WriteUsers == 2,
                "second frame waits behind the wire frame"
            )
            .ConfigureAwait(false);

        // Silence expires while frame 1 is on the wire; frame 2 must be abandoned when frame 1 finishes.
        pair.ClientSilence.Advance(TimeSpan.FromSeconds(SessionLimits.WebSocketSilenceSeconds));
        pair.Held.Release();
        await first.Bound().ConfigureAwait(false);

        OperationCanceledException? abandoned = null;
        try
        {
            await queued.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            abandoned = ex;
        }

        Expect.That(abandoned is not null, "the queued frame started after silence expired");
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => pair.Held.CloseFramesStarted == 1,
                "the silence close frame reached the transport"
            )
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.BinaryFramesStarted == 1,
            $"{pair.Held.BinaryFramesStarted} binary frames reached the transport"
        );
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// Should 4 (OT-SES-941): when a local silent close (<c>WriteEmptyCloseAsync</c>) and a peer close
    /// (<c>AcknowledgeCloseAsync</c>) both queue behind a held wire frame, at most one WebSocket close frame is written.
    /// </summary>
    [Test]
    public async Task OtSes941_RacingLocalSilentCloseAndPeerCloseWritesAtMostOneCloseFrame()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var first = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        pair.Client.LoseConnection();
        await BudgetTests
            .WaitUntil(() => pair.Client.WriteUsers == 2, "local silent close waits behind frame 1")
            .ConfigureAwait(false);

        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => pair.Client.WriteUsers == 3,
                "peer close acknowledgement queues behind local silent close"
            )
            .ConfigureAwait(false);

        pair.Held.Release();
        await first.Bound().ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => pair.Client.WriteUsers == 0, "all close writers finished")
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// Finding 1 (OT-SES-241): when a close without a wire frame has already claimed the close code and its close frame
    /// write is held on a transport that ignores cancellation, <c>DisposeAsync</c> still aborts the wire, completes
    /// <c>WhenClosed</c>, and runs the host's closed callback promptly.
    /// </summary>
    [Test]
    public async Task OtSes241_DisposeWhileCloseFrameWriteIgnoresAbortCompletesImmediately()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            // No binary frame is on the wire (_frameOnWire == false); hold the close frame write itself.
            gate.Arm(holdPastCancel: true);
            var closing = duplex
                .CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                .AsTask();
            await gate.Holding.Bound().ConfigureAwait(false);
            Expect.That(
                duplex.CloseCode == SessionCloseCode.GoingAway,
                $"server close {duplex.CloseCode}"
            );
            Expect.That(!duplex.WhenClosed.IsCompleted, "WhenClosed completed before close write");

            await duplex
                .DisposeAsync()
                .Within("dispose while close frame write is held")
                .ConfigureAwait(false);
            Expect.That(duplex.WhenClosed.IsCompleted, "WhenClosed did not complete on dispose");
            Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
            gate.Release();
            await closing.Bound().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Finding 2 (OT-SES-941): <c>SendCloseAsync</c> must not emit a duplicate close frame when the underlying
    /// <c>WebSocket</c> is already in <c>CloseSent</c> (both pre-check and under <c>_write</c>).
    /// </summary>
    [Test]
    public async Task OtSes941_SendCloseSkipsWriteWhenSocketAlreadySentClose()
    {
        await using var pair = await DuplexPair
            .StartAsync(startServer: false)
            .ConfigureAwait(false);

        // Transition the client socket to CloseSent outside SendCloseAsync (as ManagedWebSocket does on a 1002 protocol error).
        // No server is started: a peer that answers the close would race the socket into Closed.
        await pair
            .Client.Socket.CloseOutputAsync(
                System.Net.WebSockets.WebSocketCloseStatus.ProtocolError,
                string.Empty,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            pair.Client.Socket.State == System.Net.WebSockets.WebSocketState.CloseSent,
            $"socket state {pair.Client.Socket.State}"
        );
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames before CloseAsync"
        );

        pair.Client.LoseConnection();
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// Blocker 1a (OT-SES-941): a malformed RFC 6455 frame arriving from the peer after a local silent close
    /// (<c>WriteEmptyCloseAsync</c>, which bypasses <c>ManagedWebSocket</c>) must not emit a second close frame
    /// (<c>1002</c>) on the wire.
    /// </summary>
    [Test]
    public async Task OtSes941_MalformedPeerFrameAfterEmptyCloseWritesAtMostOneCloseFrame()
    {
        await using var pair = await DuplexPair
            .StartAsync(startServer: false)
            .ConfigureAwait(false);

        pair.Client.LoseConnection();
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames after LoseConnection"
        );

        // RSV1 set + masked from server: forces ManagedWebSocket.ReceiveAsync to attempt a 1002 close frame.
        await pair
            .ServerRaw.WriteAsync(new byte[] { 0xC2, 0x80, 0x00, 0x00, 0x00, 0x00 })
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await pair.ServerRaw.FlushAsync().Bound().ConfigureAwait(false);

        await BudgetTests
            .WaitUntil(
                () => pair.Client.Socket.State != System.Net.WebSockets.WebSocketState.Open,
                "ManagedWebSocket processed malformed peer frame"
            )
            .ConfigureAwait(false);
        Expect.That(
            pair.Held.CloseFramesStarted == 1,
            $"{pair.Held.CloseFramesStarted} close frames reached the transport"
        );
    }

    /// <summary>
    /// Blocker 1b (OT-SES-941): when <c>SendCloseAsync(Empty)</c> races with <c>ManagedWebSocket</c>'s <c>1002</c>
    /// protocol-error close behind a held frame (so <c>_socket.State</c> is still <c>Open</c> when
    /// <c>WriteEmptyCloseAsync</c> enters), <c>ConnectionStream._send</c> still allows at most one close frame.
    /// </summary>
    [Test]
    public async Task OtSes941_RacingEmptyCloseAndMalformedPeerFrameWritesAtMostOneCloseFrame()
    {
        await using var pair = await DuplexPair
            .StartAsync(holdOrdinal: 1, holdFirstClose: true, startServer: false)
            .ConfigureAwait(false);
        try
        {
            var first = await pair.StartHeldWriteAsync().ConfigureAwait(false);

            pair.Client.LoseConnection();
            await BudgetTests
                .WaitUntil(
                    () => pair.Client.WriteUsers == 2,
                    "local silent close waits behind held binary frame"
                )
                .ConfigureAwait(false);

            // Trigger ManagedWebSocket's 1002 close directly onto ConnectionStream._send while frame 1 is held.
            await pair
                .ServerRaw.WriteAsync(new byte[] { 0xC2, 0x80, 0x00, 0x00, 0x00, 0x00 })
                .AsTask()
                .Bound()
                .ConfigureAwait(false);
            await pair.ServerRaw.FlushAsync().Bound().ConfigureAwait(false);

            // Release frame 1 so the first close frame enters HeldStream and holds while the other queues behind _send.
            pair.Held.Release();
            await first.Bound().ConfigureAwait(false);
            await pair.Held.CloseHolding.Bound().ConfigureAwait(false);

            pair.Held.ReleaseClose();
            await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () =>
                        pair.Client.WriteUsers == 0
                        && pair.Client.Socket.State != System.Net.WebSockets.WebSocketState.Open,
                    "both close paths finished"
                )
                .ConfigureAwait(false);
            Expect.That(
                pair.Held.CloseFramesStarted == 1,
                $"{pair.Held.CloseFramesStarted} close frames reached the transport"
            );
        }
        finally
        {
            pair.Held.Release();
            pair.Held.ReleaseClose();
        }
    }

    /// <summary>
    /// Round-6 Quality Should #2 (OT-SES-242): when the peer drops TCP abruptly while <c>AnswerResetAsync</c> writes
    /// its bounded <c>RESET</c> answer (wrapping <c>WebSocketException</c> inside <c>OperationCanceledException</c>),
    /// <c>SendResetAsync</c> must classify the close as <c>GoingAway</c> (not <c>Overloaded</c>).
    /// </summary>
    [Test]
    public async Task OtSes242_AbruptPeerDisconnectDuringAnswerResetReportsGoingAwayNotOverloaded()
    {
        await using var pair = await DuplexPair
            .StartAsync(holdOrdinal: 0, failBinaryOrdinal: 2, startServer: false)
            .ConfigureAwait(false);

        // Open stream 1 (binary frame #1) so stream 1 is routed on the client duplex.
        var stream = await pair.OpenStreamWithOpenAsync().ConfigureAwait(false);
        _ = stream;

        // Peer sends RESET cancel on stream 1; client's ReceiveLoopAsync calls AnswerResetAsync (binary frame #2),
        // which hits an abrupt TCP failure before ReceiveLoopAsync reads EOF (CloseCode is still null).
        var resetMsg = Frames.SocketMessage(1, Frames.Reset(StreamResetCode.Cancel));
        var header = new byte[2 + resetMsg.Length];
        header[0] = 0x82;
        header[1] = (byte)resetMsg.Length;
        resetMsg.CopyTo(header.AsSpan(2));
        await pair.ServerRaw.WriteAsync(header).AsTask().Bound().ConfigureAwait(false);
        await pair.ServerRaw.FlushAsync().Bound().ConfigureAwait(false);

        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.GoingAway,
            $"expected GoingAway on abrupt disconnect during AnswerResetAsync, got {pair.Client.CloseCode}"
        );
    }

    /// <summary>
    /// Round-8 Security Nit #1 (OT-SES-240, OT-SES-941): a second empty close frame (<c>88 00</c>) packed in the
    /// same TCP write / <c>ReadAsync</c> chunk immediately after a non-empty close frame (<c>4001</c> +
    /// <c>protocol-violation</c>) must not overwrite <c>ConnectionStream.ClosePayloadLength</c> to <c>0</c> and
    /// misclassify the close as <c>GoingAway</c>.
    /// </summary>
    [Test]
    public async Task OtSes240_SecondEmptyCloseFrameInSameChunkDoesNotOverwriteFirstCloseCode()
    {
        await using var pair = await DuplexPair
            .StartAsync(holdOrdinal: 0, startServer: false)
            .ConfigureAwait(false);

        var reason = Encoding.UTF8.GetBytes("protocol-violation");
        var firstPayloadLen = 2 + reason.Length;
        var packed = new byte[2 + firstPayloadLen + 2];
        packed[0] = 0x88;
        packed[1] = (byte)firstPayloadLen;
        BinaryPrimitives.WriteUInt16BigEndian(
            packed.AsSpan(2, 2),
            WebSocketCloseCodes.ProtocolViolation
        );
        reason.CopyTo(packed.AsSpan(4));
        // Second empty close frame immediately following in the same ReadAsync chunk.
        packed[2 + firstPayloadLen] = 0x88;
        packed[2 + firstPayloadLen + 1] = 0x00;

        await pair.ServerRaw.WriteAsync(packed).AsTask().Bound().ConfigureAwait(false);
        await pair.ServerRaw.FlushAsync().Bound().ConfigureAwait(false);

        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation from first close frame, got {pair.Client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes241_DisposeEndsAStuckFrameWrite()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        await pair.Client.DisposeAsync().Bound().ConfigureAwait(false);

        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.GoingAway,
            $"client close {pair.Client.CloseCode}"
        );
        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await ExpectNothingAfterTheCutAsync(pair).ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
    }

    /// <summary>
    /// OT-SES-228: the token provider throws while the transport of the client holds the close frame. The dispose of the
    /// client session waits for that frame and does not end the connection under it, so the peer reads
    /// <c>internal-error</c> (4008).
    /// </summary>
    [Test]
    public async Task OtSes228_TheDisposeOfTheClientSessionWaitsForTheCloseOfAFailedProvider()
    {
        await using var pair = await DuplexPair
            .StartAsync(holdOrdinal: 0, holdFirstClose: true, startServer: false)
            .ConfigureAwait(false);
        using var peer = NetWebSocket.CreateFromStream(
            pair.ServerRaw,
            new WebSocketCreationOptions
            {
                IsServer = true,
                SubProtocol = ProtocolTokens.MessagePack,
                KeepAliveInterval = Timeout.InfiniteTimeSpan,
            }
        );
        var failure = new InvalidOperationException("the token source is down");
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions { TimeProvider = pair.Time, CatalogVersion = "2.1" },
            (_, _) => ValueTask.FromException<string?>(failure)
        );
        await using var session = new WebSocketClientSession(client, pair.Client);
        try
        {
            Exception? thrown = null;
            try
            {
                await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
            }

            Expect.That(ReferenceEquals(thrown, failure), $"the handshake threw {thrown}");
            await pair.Held.CloseHolding.Bound().ConfigureAwait(false);

            // A dispose that does not wait ends the connection before it first yields, so both checks are exact.
            var dispose = session.DisposeAsync().AsTask();
            Expect.That(!pair.Held.Ended.IsCompleted, "the dispose ended the connection");
            Expect.That(!dispose.IsCompleted, "the dispose did not wait for the close frame");

            pair.Held.ReleaseClose();
            await dispose.Bound().ConfigureAwait(false);
        }
        finally
        {
            // The clock of the pair stands still: a close still held would hold the disposes below for ever.
            pair.Held.ReleaseClose();
        }

        var buffer = new byte[1024];
        var hello = await peer.ReceiveAsync(buffer.AsMemory(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            hello.MessageType == WebSocketMessageType.Binary && hello.EndOfMessage,
            $"got {hello.MessageType} before the close"
        );
        var close = await peer.ReceiveAsync(buffer.AsMemory(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(close.MessageType == WebSocketMessageType.Close, $"got {close.MessageType}");
        Expect.That((int?)peer.CloseStatus == 4008, $"close status {peer.CloseStatus}");
        Expect.That(
            peer.CloseStatusDescription == "internal-error",
            $"close reason {peer.CloseStatusDescription}"
        );
    }

    // OpenTransport.NET-archive#151: the cut frame is half on the wire, so no byte may follow it (a close frame would be read as its
    // payload). The transport ends instead, and the peer sees the connection end.
    private static async Task ExpectNothingAfterTheCutAsync(DuplexPair pair)
    {
        await pair.Held.Ended.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.WrittenAfterCut == 0,
            $"{pair.Held.WrittenAfterCut} bytes followed the cut frame"
        );
        await pair.Server.WhenClosed.Bound().ConfigureAwait(false);
    }

    private static async Task ExpectCancelledAsync(Task write)
    {
        try
        {
            await write.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidOperationException("the stuck frame write completed instead of ending");
    }

    /// <summary>A server and a client duplex over one loopback TCP connection.</summary>
    private sealed class DuplexPair : IAsyncDisposable
    {
        private readonly WebSocketDuplex? _server;
        private readonly TcpClient? _rawServerTcp;

        private DuplexPair(
            WebSocketDuplex? server,
            TcpClient? rawServerTcp,
            WebSocketDuplex client,
            HeldStream held,
            Stream serverRaw,
            ManualTimeProvider time,
            ManualTimeProvider clientSilence
        )
        {
            _server = server;
            _rawServerTcp = rawServerTcp;
            Client = client;
            Held = held;
            ServerRaw = serverRaw;
            Time = time;
            ClientSilence = clientSilence;
        }

        internal ManualTimeProvider Time { get; }

        internal ManualTimeProvider ClientSilence { get; }

        internal WebSocketDuplex Server =>
            _server ?? throw new InvalidOperationException("No server duplex was started.");

        internal WebSocketDuplex Client { get; }

        internal HeldStream Held { get; }

        internal Stream ServerRaw { get; }

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Each TCP client is owned by its wire, each wire by its duplex, and DisposeAsync disposes both duplexes."
        )]
        internal static async Task<DuplexPair> StartAsync(
            int holdOrdinal = 1,
            bool holdFirstClose = false,
            bool startServer = true,
            int failBinaryOrdinal = 0
        )
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient? serverTcp = null;
            var clientTcp = new TcpClient();
            try
            {
                var accept = listener.AcceptTcpClientAsync();
                await clientTcp
                    .ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)
                    .Bound()
                    .ConfigureAwait(false);
                serverTcp = await accept.Bound().ConfigureAwait(false);
            }
            catch
            {
                serverTcp?.Dispose();
                clientTcp.Dispose();
                throw;
            }

            var time = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var serverTime = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var clientSilence = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var serverSilence = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var serverRaw = serverTcp.GetStream();
            var held = new HeldStream(
                clientTcp.GetStream(),
                holdOrdinal,
                holdFirstClose,
                failBinaryOrdinal
            );
            var server = startServer
                ? WebSocketDuplex.ForServer(
                    WebSocketWire.Create(
                        serverRaw,
                        isServer: true,
                        ProtocolTokens.MessagePack,
                        serverTcp
                    ),
                    SessionCodecKind.MessagePack,
                    serverTime,
                    TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                    serverSilence,
                    pingInterval: null,
                    SessionLimits.SessionBufferedBytes
                )
                : null;
            var client = WebSocketDuplex.ForClient(
                WebSocketWire.Create(held, isServer: false, ProtocolTokens.MessagePack, clientTcp),
                SessionCodecKind.MessagePack,
                time,
                clientSilence
            );
            return new DuplexPair(
                server,
                startServer ? null : serverTcp,
                client,
                held,
                serverRaw,
                time,
                clientSilence
            );
        }

        /// <summary>Starts a client frame write and returns once the transport holds it.</summary>
        internal async Task<Task> StartHeldWriteAsync()
        {
            var stream = await Client
                .OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            var frame = FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64]));
            var write = stream.WriteAsync(frame, CancellationToken.None).AsTask();
            await Held.Holding.Bound().ConfigureAwait(false);
            return write;
        }

        /// <summary>Opens a stream with an OPEN written whole, when the transport holds the frame after the first.</summary>
        internal async Task<IDuplexStream> OpenStreamWithOpenAsync()
        {
            var stream = await Client
                .OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Chat(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            return stream;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            if (_server is not null)
            {
                await _server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
            }

            _rawServerTcp?.Dispose();
        }
    }

    /// <summary>
    /// A client transport that writes half of its first binary frame (opcode 2 with FIN, byte
    /// <c>0x82</c>) and holds the rest until the write's token is cancelled or the stream is disposed,
    /// as a TCP send to a peer that reads nothing does once the kernel took part of it. Other writes
    /// pass; it counts the bytes written after the cut and signals when it is disposed.
    /// </summary>
    private sealed class HeldStream : Stream
    {
        private const byte BinaryFinal = 0x82;
        private const byte CloseFinal = 0x88;
        private readonly object _sync = new();
        private readonly Stream _inner;
        private readonly int _holdOrdinal;
        private readonly bool _holdFirstClose;
        private readonly int _failBinaryOrdinal;
        private readonly TaskCompletionSource _closeHolding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _closeReleased = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private TaskCompletionSource _holding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _ended = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private bool _holdNext;
        private int _held;
        private int _cut;
        private int _writtenAfterCut;
        private int _binaryStarts;
        private int _closeStarts;

        /// <param name="inner">The connection.</param>
        /// <param name="holdOrdinal">The binary frame that is held: the first by default.</param>
        /// <param name="holdFirstClose">When true, holds the first outgoing close frame until <see cref="ReleaseClose"/>.</param>
        internal HeldStream(
            Stream inner,
            int holdOrdinal = 1,
            bool holdFirstClose = false,
            int failBinaryOrdinal = 0
        )
        {
            _inner = inner;
            _holdOrdinal = holdOrdinal;
            _holdFirstClose = holdFirstClose;
            _failBinaryOrdinal = failBinaryOrdinal;
        }

        internal Task CloseHolding => _closeHolding.Task;

        internal void ReleaseClose() => _closeReleased.TrySetResult();

        internal Task Holding
        {
            get
            {
                lock (_sync)
                {
                    return _holding.Task;
                }
            }
        }

        internal Task Ended => _ended.Task;

        /// <summary>Lets the held write go on: the transport takes the rest of the frame.</summary>
        internal void Release()
        {
            TaskCompletionSource released;
            lock (_sync)
            {
                released = _released;
            }

            released.TrySetResult();
        }

        /// <summary>Arms a hold for the next binary frame and releases the current one with no gap in between.</summary>
        internal void ReleaseAndHoldNext()
        {
            TaskCompletionSource previous;
            lock (_sync)
            {
                previous = _released;
                _holding = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _released = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _holdNext = true;
            }

            previous.TrySetResult();
        }

        internal int WrittenAfterCut => Volatile.Read(ref _writtenAfterCut);

        /// <summary>The close frames (<c>0x88</c>) that reached the transport.</summary>
        internal int CloseFramesStarted => Volatile.Read(ref _closeStarts);

        /// <summary>The binary frames (<c>0x82</c>) that reached the transport, the held one included.</summary>
        internal int BinaryFramesStarted => Volatile.Read(ref _binaryStarts);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Volatile.Read(ref _cut) == 1)
            {
                Interlocked.Add(ref _writtenAfterCut, buffer.Length);
            }

            if (buffer.Length > 0 && buffer.Span[0] == BinaryFinal)
            {
                Interlocked.Increment(ref _binaryStarts);
            }

            if (buffer.Length > 0 && buffer.Span[0] == CloseFinal)
            {
                var closeOrdinal = Interlocked.Increment(ref _closeStarts);
                if (_holdFirstClose && closeOrdinal == 1)
                {
                    _closeHolding.TrySetResult();
                    await _closeReleased.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            TaskCompletionSource? holding = null;
            TaskCompletionSource? released = null;
            if (buffer.Length > 0 && buffer.Span[0] == BinaryFinal)
            {
                var ordinal = Interlocked.Increment(ref _held);
                if (ordinal == _failBinaryOrdinal)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                    throw new IOException("The peer reset the TCP connection.");
                }

                lock (_sync)
                {
                    if (ordinal == _holdOrdinal || _holdNext)
                    {
                        _holdNext = false;
                        holding = _holding;
                        released = _released;
                    }
                }
            }

            if (holding is not null && released is not null)
            {
                var half = buffer.Length / 2;
                await _inner
                    .WriteAsync(buffer[..half], CancellationToken.None)
                    .ConfigureAwait(false);
                holding.TrySetResult();
                try
                {
                    await released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Volatile.Write(ref _cut, 1);
                    throw;
                }

                await _inner.WriteAsync(buffer[half..], cancellationToken).ConfigureAwait(false);
                return;
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => _inner.ReadAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The socket reads asynchronously.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The socket writes asynchronously.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // A write still held ends as cancelled; a fault nobody awaits would go unobserved.
                TaskCompletionSource released;
                lock (_sync)
                {
                    released = _released;
                }

                released.TrySetCanceled();
                _closeReleased.TrySetCanceled();
                _inner.Dispose();
                _ended.TrySetResult();
            }

            base.Dispose(disposing);
        }
    }
}
