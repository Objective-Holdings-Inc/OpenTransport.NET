using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-930: every frame a side holds, received or to send, counts its payload plus 64 bytes against the per-session
/// byte budget, from its first byte until it is handed on or written. The tests set a budget that holds a number of frames
/// exactly, so one byte less closes the session <c>overloaded</c>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class HeldFrameChargeTests
{
    private const int Overhead = 64;

    private static byte[] Message(int payload) =>
        FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[payload]));

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(20000)]
    public async Task OtSes930_AQueuedFrameIsChargedItsPayloadPlusSixtyFourUntilItIsRead(
        int payload
    )
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var budget = new SessionByteBudget(1024 * 1024);
        var stream = new WebSocketDuplex.WebSocketMuxStream(duplex, 1UL, budget);

        var accepted = await stream
            .EnqueueAsync(Message(payload), isReset: false, resetCode: null)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(accepted, "the frame was refused");
        Expect.That(
            budget.Held == payload + Overhead,
            $"{budget.Held} bytes held for a payload of {payload}"
        );

        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(budget.Held == 0, $"{budget.Held} bytes held after the read");
    }

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(20000)]
    public async Task OtSes930_ABudgetOfThreeFramesHoldsThreeAndTheFourthClosesOverloaded(
        int payload
    )
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var budget = new SessionByteBudget(3 * (payload + Overhead));
        var stream = new WebSocketDuplex.WebSocketMuxStream(duplex, 1UL, budget);

        for (var i = 0; i < 3; i++)
        {
            var accepted = await stream
                .EnqueueAsync(Message(payload), isReset: false, resetCode: null)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(accepted, $"frame {i} was refused");
        }

        var fourth = await stream
            .EnqueueAsync(Message(payload), isReset: false, resetCode: null)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(!fourth, "the fourth frame was held");
        Expect.That(
            duplex.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {duplex.CloseCode}"
        );
    }

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(20000)]
    public async Task OtSes930_AFrameToSendIsChargedItsPayloadPlusSixtyFour(int payload)
    {
        // Exactly the room the frame needs: it is written.
        await using (
            var fits = await RawPeer.StartAsync(subjectIsServer: true).ConfigureAwait(false)
        )
        {
            Leave(fits.Subject, payload + Overhead);
            var stream = new WebSocketDuplex.WebSocketMuxStream(fits.Subject, 1UL);
            await fits
                .Subject.SendFrameAsync(
                    stream,
                    Message(payload),
                    charged: 0,
                    bound: false,
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            var read = await fits.ReceiveAsync().ConfigureAwait(false);
            Expect.That(
                read is { Frame.Type: FrameType.Message },
                $"the peer read {read?.Frame.Type}"
            );
            Expect.That(fits.Subject.CloseCode is null, $"closed {fits.Subject.CloseCode}");
        }

        // One byte less: the session closes overloaded and the frame is not written.
        await using var tight = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        Leave(tight.Subject, payload + Overhead - 1);
        var shortStream = new WebSocketDuplex.WebSocketMuxStream(tight.Subject, 1UL);
        OperationCanceledException? refused = null;
        try
        {
            await tight
                .Subject.SendFrameAsync(
                    shortStream,
                    Message(payload),
                    charged: 0,
                    bound: false,
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a frame that did not fit was written");
        Expect.That(
            tight.Subject.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {tight.Subject.CloseCode}"
        );
    }

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Arguments(20000)]
    public async Task OtSes930_AFrameBeingReadIsChargedItsPayloadPlusSixtyFour(int payload)
    {
        // Exactly the room the frame needs, while it is read and when it is queued: it is held.
        await using (
            var fits = await RawPeer.StartAsync(subjectIsServer: true).ConfigureAwait(false)
        )
        {
            var stream = await AcceptAsync(fits, 1).ConfigureAwait(false);
            _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            Leave(fits.Subject, payload + Overhead);
            await fits.SendAsync(1, Message(payload)).ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(
                    () => fits.Subject.BufferedBytes == SessionLimits.SessionBufferedBytes,
                    "the frame is queued"
                )
                .ConfigureAwait(false);
            Expect.That(fits.Subject.CloseCode is null, $"closed {fits.Subject.CloseCode}");
        }

        // One byte less: the session closes overloaded.
        await using var shortPeer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var shortStream = await AcceptAsync(shortPeer, 1).ConfigureAwait(false);
        _ = await shortStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Leave(shortPeer.Subject, payload + Overhead - 1);
        await shortPeer.SendAsync(1, Message(payload)).ConfigureAwait(false);
        await shortPeer.Subject.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            shortPeer.Subject.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {shortPeer.Subject.CloseCode}"
        );
    }

    /// <summary>
    /// ws-small-frames-are-charged-their-overhead: a session budget of 4,096 bytes and a call that reads nothing. 64
    /// messages of 20 bytes are about 1,300 bytes of payload, and 5,400 bytes with the 64 each frame counts: the session
    /// closes <c>overloaded</c>, not the stream reset, so a peer that sends many small frames is bounded in objects.
    /// </summary>
    [Test]
    public async Task OtSes930_SmallFramesAreChargedTheirOverheadAndTheSessionClosesOverloaded()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true, sessionBufferBytes: 4096)
            .ConfigureAwait(false);
        _ = await AcceptAsync(peer, 1).ConfigureAwait(false);
        for (var i = 0; i < 64; i++)
        {
            await peer.SendAsync(1, Message(20)).ConfigureAwait(false);
        }

        await peer.Subject.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            peer.Subject.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {peer.Subject.CloseCode}"
        );
    }

    /// <summary>
    /// ws-control-queue-over-cap-closes-overloaded, with the REFRESH frames of the scenario (8,192 bytes of token each)
    /// against the duplex: the first is read and judged (the validator does not return), the second waits in the queue of
    /// the control stream, and the third would make it hold more than 16 KiB of payload.
    /// </summary>
    [Test]
    public async Task OtSes930_ARefreshThatMakesTheControlQueueHoldOver16KiBClosesOverloaded()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteRefresh(
                    codec,
                    output,
                    new Refresh(new string('a', SessionLimits.TokenUtf8Bytes))
                )
        );
        await peer.SendAsync(0, refresh).ConfigureAwait(false);
        var judged = await peer
            .Subject.Control.ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(judged.Length == refresh.Length, "the first REFRESH was not read");

        await peer.SendAsync(0, refresh).ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () => peer.Subject.BufferedBytes == SessionLimits.HeldFrameCharge(refresh),
                "the second REFRESH is queued"
            )
            .ConfigureAwait(false);
        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");

        await peer.SendAsync(0, refresh).ConfigureAwait(false);
        await peer.Subject.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            peer.Subject.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {peer.Subject.CloseCode}"
        );
    }

    /// <summary>
    /// A write the session already charged (the push and the record message hold payload plus 64 before they write): the
    /// transport holds nothing more for it, and refuses a charge above the frame's.
    /// </summary>
    [Test]
    public async Task OtSes930_AWriteTheSessionChargedIsNotChargedAgainAndNotMoreThanItsFrame()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var frame = Message(100);
        var charge = SessionLimits.HeldFrameCharge(frame);

        // The session holds the charge, and no room is left: the write holds nothing and goes.
        Leave(peer.Subject, 0);
        Expect.That(
            peer.Subject.Budget.Held == SessionLimits.SessionBufferedBytes,
            "the budget is not full"
        );
        var stream = new WebSocketDuplex.WebSocketMuxStream(peer.Subject, 1UL);
        await stream
            .WriteChargedAsync(frame, charge, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var read = await peer.ReceiveAsync().ConfigureAwait(false);
        Expect.That(read is { Frame.Type: FrameType.Message }, $"the peer read {read?.Frame.Type}");
        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
        Expect.That(
            peer.Subject.Budget.Held == SessionLimits.SessionBufferedBytes,
            "the write released what the session holds"
        );

        ArgumentOutOfRangeException? refused = null;
        try
        {
            await stream
                .WriteChargedAsync(frame, charge + 1, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a charge above the frame's was taken");
    }

    /// <summary>
    /// The frames the call has not read when the peer resets its stream are dropped with the budget they were charged:
    /// neither the budget nor the memory is held for a stream the peer abandoned.
    /// </summary>
    [Test]
    public async Task OtSes930_TheFramesOfAStreamThePeerResetAreDroppedWithTheirCharge()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        var idle = peer.Subject.BufferedBytes;
        for (var i = 0; i < 3; i++)
        {
            await peer.SendAsync(1, Message(100)).ConfigureAwait(false);
        }

        await peer.SendAsync(1, Frames.Reset(StreamResetCode.Cancel)).ConfigureAwait(false);
        var answer = await peer.ReceiveAsync().ConfigureAwait(false);
        Expect.That(
            answer is { Frame.Type: FrameType.Reset },
            $"the peer read {answer?.Frame.Type}"
        );
        await BudgetTests
            .WaitUntil(
                () => peer.Subject.BufferedBytes == idle,
                "the frames of the reset stream are released"
            )
            .ConfigureAwait(false);

        var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(read.Length == 0, $"the stream held {read.Length} bytes");
    }

    /// <summary>
    /// After the peer's terminal frame a RESET only ends the id: the frames up to it are the call's to read, and stay charged
    /// until it reads them.
    /// </summary>
    [Test]
    public async Task OtSes930_TheFramesBeforeThePeersEndStayChargedUntilTheCallReadsThemWhenAResetFollows()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        var idle = peer.Subject.BufferedBytes;
        var frame = Message(100);
        await peer.SendAsync(1, frame).ConfigureAwait(false);
        await peer.SendAsync(1, frame).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.Reset(StreamResetCode.Cancel)).ConfigureAwait(false);

        // The next OPEN is accepted only after the receive loop has judged the RESET.
        _ = await AcceptAsync(peer, 2).ConfigureAwait(false);
        var held =
            2 * SessionLimits.HeldFrameCharge(frame) + SessionLimits.HeldFrameCharge(Frames.End());
        Expect.That(
            peer.Subject.BufferedBytes
                == idle + held + SessionLimits.HeldFrameCharge(Frames.Chat()),
            $"{peer.Subject.BufferedBytes} bytes held, {idle} before the frames"
        );
        for (var i = 0; i < 3; i++)
        {
            var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            Expect.That(read.Length > 0, $"frame {i} was empty");
        }

        var end = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(end.Length == 0, "the stream did not end");
        Expect.That(
            peer.Subject.BufferedBytes == idle + SessionLimits.HeldFrameCharge(Frames.Chat()),
            $"{peer.Subject.BufferedBytes} bytes held after the reads"
        );
    }

    /// <summary>
    /// A call that is over reads no more of what the peer sent: the session drops the frames it kept for it, with their
    /// charge. The client ends its direction, sends frames the held call never reads and resets: the frames stay readable
    /// and charged at the RESET (the peer's terminal frame came first) and go when the call ends.
    /// </summary>
    [Test]
    public async Task OtSes930_TheFramesAnEndedCallDidNotReadAreDroppedWhenTheCallEnds()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await BudgetTests.WaitAtRest(connected.Server).ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        for (var i = 0; i < 3; i++)
        {
            await stream
                .WriteAsync(Message(100), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(
                () =>
                    connected.Server.BufferedBytes
                    >= 3 * SessionLimits.HeldFrameCharge(Message(100)),
                "the frames are queued"
            )
            .ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await hold.Cancelled.Bound().ConfigureAwait(false);
        await BudgetTests.WaitAtRest(connected.Server).ConfigureAwait(false);
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    /// <summary>The call that resets its stream reads no more: what it had not read goes with its charge.</summary>
    [Test]
    public async Task OtSes930_AResetOfTheCallDropsTheFramesItDidNotRead()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        var idle = peer.Subject.BufferedBytes;
        await peer.SendAsync(1, Message(100)).ConfigureAwait(false);
        await peer.SendAsync(1, Message(100)).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);

        // The peer's direction has ended: the RESET of the call holds no id, and used to leave the frames queued.
        await BudgetTests
            .WaitUntil(
                () =>
                    peer.Subject.BufferedBytes
                    > idle + 2 * SessionLimits.HeldFrameCharge(Message(100)),
                "the frames are queued"
            )
            .ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            peer.Subject.BufferedBytes == idle,
            $"{peer.Subject.BufferedBytes} bytes held after the reset"
        );
        var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(read.Length == 0, $"the stream held {read.Length} bytes");
    }

    /// <summary>
    /// What the peer still sends for a call that is over is read off the wire and discarded, held by no one: no charge, and
    /// no <c>overloaded</c> reset for a frame that is no load. Its terminal frame ends the id.
    /// </summary>
    [Test]
    public async Task OtSes930_AFrameForACallThatIsOverIsDiscardedAndHeldByNoOne()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = (WebSocketDuplex.WebSocketMuxStream)
            await AcceptAsync(peer, 1).ConfigureAwait(false);
        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        var idle = peer.Subject.BufferedBytes;
        stream.DropUnread();

        await peer.SendAsync(1, Message(100)).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);

        // The next OPEN is accepted only after the receive loop has judged the frames before it.
        _ = await AcceptAsync(peer, 2).ConfigureAwait(false);
        Expect.That(
            !stream.ResetSent,
            "the frames of a call that is over were answered with a RESET"
        );
        Expect.That(
            peer.Subject.BufferedBytes == idle + SessionLimits.HeldFrameCharge(Frames.Chat()),
            $"{peer.Subject.BufferedBytes} bytes held, {idle} before the frames"
        );
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
    }

    /// <summary>
    /// A frame after the peer's terminal frame closes the session <c>protocol-violation</c> (OT-SES-910), whether or not the
    /// call that is over dropped the frames of its stream.
    /// </summary>
    [Test]
    public async Task OtSes910_AFrameAfterThePeersEndOnADroppedStreamClosesProtocolViolation()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = (WebSocketDuplex.WebSocketMuxStream)
            await AcceptAsync(peer, 1).ConfigureAwait(false);
        stream.DropUnread();
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);
        await peer.SendAsync(1, Message(10)).ConfigureAwait(false);

        await peer.Subject.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            peer.Subject.CloseCode == SessionCloseCode.ProtocolViolation,
            $"the session closed with {peer.Subject.CloseCode}"
        );
    }

    /// <summary>
    /// A RESET the budget has no room for (65 bytes: its payload and 64) closes the session overloaded with its close
    /// frame; the transport is not aborted.
    /// </summary>
    [Test]
    public async Task OtSes930_AResetTheBudgetHasNoRoomForClosesOverloadedWithItsCloseFrame()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = (WebSocketDuplex.WebSocketMuxStream)
            await AcceptAsync(peer, 1).ConfigureAwait(false);
        _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Leave(
            peer.Subject,
            SessionLimits.HeldFrameCharge(Frames.Reset(StreamResetCode.Overloaded)) - 1
        );

        await peer
            .Subject.ResetStreamAsync(
                stream,
                StreamResetCode.Overloaded,
                bound: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var closed = await peer.ReceiveAsync().ConfigureAwait(false);
        Expect.That(closed is null, $"the peer read {closed?.Frame.Type} and not the close frame");
        Expect.That(
            peer.Subject.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {peer.Subject.CloseCode}"
        );
    }

    /// <summary>Holds the session's budget so that exactly <paramref name="room"/> bytes are free.</summary>
    private static void Leave(WebSocketDuplex duplex, int room) =>
        Expect.That(
            duplex.Budget.TryHold(SessionLimits.SessionBufferedBytes - duplex.BufferedBytes - room),
            "the budget could not be held down to the room"
        );

    private static async Task<IDuplexStream> AcceptAsync(RawPeer peer, ulong id)
    {
        await peer.SendAsync(id, Frames.Chat()).ConfigureAwait(false);
        await foreach (
            var stream in peer
                .Subject.AcceptStreamsAsync(CancellationToken.None)
                .WithCancellation(CancellationToken.None)
        )
        {
            return stream;
        }

        throw new InvalidOperationException("The duplex accepted no stream.");
    }
}
