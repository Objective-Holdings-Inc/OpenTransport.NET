using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// The scenarios of <c>websocket.json</c> for the server side of OT-SES-922 and OT-SES-923: a RESET is answered at most
/// once and an answer is never answered, a RESET for an id that is over is dropped, one for an id never opened closes the
/// session, and the ids that wait for an answer are at most 1,024. A raw client plays the peer against the whole server.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class ResetRuleTests
{
    private const int Held = SessionLimits.OperationStreams;

    private const int Awaiting = 1024;

    private const ulong RefusedEnds = 6;

    private static readonly byte[] Cancel = Frames.Reset(StreamResetCode.Cancel);

    [Test]
    public async Task OtSes922_AResetForAStreamThatWasResetAndAnsweredIsDropped()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await SendAsync(raw, 1, Frames.Chat()).ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        await SendAsync(raw, 1, Cancel).ConfigureAwait(false);
        var answer = await ReceiveAsync(raw).ConfigureAwait(false);
        Expect.That(
            answer.Id == 1 && answer.Frame is { Type: FrameType.Reset },
            $"the answer was {answer.Frame.Type} on {answer.Id}"
        );
        await hold.Cancelled.Bound().ConfigureAwait(false);

        // The stream was reset and answered: a second RESET is dropped, not answered, and the session goes on.
        await SendAsync(raw, 1, Cancel).ConfigureAwait(false);
        await ExpectServedAsync(raw, 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes922_AResetThatCrossesTheEndOfACallIsDroppedAndTheSessionGoesOn()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await ExpectServedAsync(raw, 1).ConfigureAwait(false);

        await SendAsync(raw, 1, Cancel).ConfigureAwait(false);
        await ExpectServedAsync(raw, 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes922_AResetForAnIdTheClientNeverOpenedClosesTheServer()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await SendAsync(raw, 1, Cancel).ConfigureAwait(false);

        var close = await raw.ReceiveCloseAsync(CancellationToken.None)
            .Within("the close frame")
            .ConfigureAwait(false);
        Expect.That(
            close.Code == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.ProtocolViolation),
            $"close code {close.Code}"
        );
    }

    [Test]
    public async Task OtSes923_TheResetThatWouldMakeThe1025thIdAwaitingAnAnswerClosesOverloadedInsteadOfBeingSent()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await FillOperationCapAsync(raw, hold).ConfigureAwait(false);

        var next = Held + 1UL;
        next = await RefuseBatchesAsync(raw, next, Awaiting, answer: false).ConfigureAwait(false);
        Expect.That(next == Held + 1 + Awaiting, $"next id {next}");

        await SendAsync(raw, next, Frames.Get()).ConfigureAwait(false);
        var (messages, close) = await raw.ReceiveToCloseAsync(CancellationToken.None)
            .Within("the close frame")
            .ConfigureAwait(false);
        Expect.That(
            close.Code == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.Overloaded),
            $"close code {close.Code}"
        );
        foreach (var message in messages)
        {
            _ = WebsocketMessage.TryRead(
                message,
                SessionLimits.MessagePayload,
                out var sent,
                out _
            );
            Expect.That(sent != next, "a RESET was sent for the 1,025th id");
        }
    }

    [Test]
    public async Task OtSes923_TheAnswerToAResetFreesAPlaceInTheCount()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await FillOperationCapAsync(raw, hold).ConfigureAwait(false);
        var next = await RefuseBatchesAsync(raw, Held + 1UL, Awaiting, answer: false)
            .ConfigureAwait(false);

        // The client answers the RESET of stream 99: the count is 1,023, the next refused OPEN is reset and the count is
        // 1,024 again, and the OPEN after that, which would make the 1,025th, closes the session.
        await SendAsync(raw, Held + 1UL, Cancel).ConfigureAwait(false);
        await SendAsync(raw, next, Frames.Get()).ConfigureAwait(false);
        var refused = await ReceiveAsync(raw).ConfigureAwait(false);
        Expect.That(
            refused.Id == next && refused.Frame is { Type: FrameType.Reset },
            $"the next OPEN got {refused.Frame.Type} on {refused.Id}"
        );

        await SendAsync(raw, next + 1, Frames.Get()).ConfigureAwait(false);
        var close = await raw.ReceiveCloseAsync(CancellationToken.None)
            .Within("the close frame")
            .ConfigureAwait(false);
        Expect.That(
            close.Code == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.Overloaded),
            $"close code {close.Code}"
        );
    }

    [Test]
    public async Task OtSes923_ResetsThatTheClientAnswersHoldNoIdBeyondTheOnesWaiting()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await FillOperationCapAsync(raw, hold).ConfigureAwait(false);

        // 1,100 refused streams in all, more than the 1,024, never more than 100 waiting at once.
        var next = await RefuseBatchesAsync(raw, Held + 1UL, 1100, answer: true)
            .ConfigureAwait(false);
        await SendAsync(raw, next, Frames.Get()).ConfigureAwait(false);
        var refused = await ReceiveAsync(raw).ConfigureAwait(false);
        Expect.That(
            refused.Id == next && refused.Frame is { Type: FrameType.Reset },
            $"the next OPEN got {refused.Frame.Type} on {refused.Id}"
        );
    }

    [Test]
    public async Task OtSes923_TheAnswerOfTheServerToAResetHoldsNoId()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);

        // 1,100 held calls, 50 at a time: the client resets each, the server answers each, and the answers wait for nothing.
        ulong id = 1;
        for (var batch = 0; batch < 22; batch++)
        {
            var first = id;
            for (var i = 0; i < 50; i++)
            {
                await SendAsync(raw, first + (ulong)i, Frames.Chat()).ConfigureAwait(false);
            }

            for (var i = 0; i < 50; i++)
            {
                await SendAsync(raw, first + (ulong)i, Cancel).ConfigureAwait(false);
            }

            var answered = new HashSet<ulong>();
            for (var i = 0; i < 50; i++)
            {
                var answer = await ReceiveAsync(raw).ConfigureAwait(false);
                Expect.That(
                    answer.Frame is { Type: FrameType.Reset },
                    $"the server sent {answer.Frame.Type} on {answer.Id}"
                );
                answered.Add(answer.Id);
            }

            Expect.That(answered.Count == 50, $"{answered.Count} answers in batch {batch}");
            id += 50;
        }

        // The held calls end when their streams are reset; the cap of 98 is free again before the next call.
        await BudgetTests
            .WaitUntil(() => hold.Ended == 1100, "the 1,100 held calls ended")
            .ConfigureAwait(false);
        await ExpectServedAsync(raw, id).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes923_ATerminalFrameTheQueueRefusedEndsThePeersDirectionSoItsResetHoldsNoId()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);

        // A call that reads nothing: the OPEN and a MESSAGE fill the 4 MiB cap of its queue, and the END that follows is
        // refused, so the stream is reset overloaded. The END was the client's last frame, so the client answers nothing
        // and the RESET holds no id: a refused END that held its id would leave one for each call. Each call moves the
        // whole cap, so the calls are few; the bound of 1,024 ids that wait is run in the tests above. The call is over when
        // its stream is reset: the session drops what it did not read, and the budget is at rest after every call, so the
        // calls hold no more than the 16 MiB of the budget between them.
        for (ulong id = 1; id <= RefusedEnds; id++)
        {
            var stream = await AcceptAsync(peer, id).ConfigureAwait(false);
            await peer.SendAsync(id, FillingMessage()).ConfigureAwait(false);
            await peer.SendAsync(id, Frames.End()).ConfigureAwait(false);
            var reset = await peer.ReceiveAsync().ConfigureAwait(false);
            Expect.That(
                reset is { Frame.Type: FrameType.Reset } && reset.Value.StreamId == id,
                $"call {id} got {reset?.Frame.Type} on {reset?.StreamId}"
            );
            Expect.That(
                StreamResetCodeExtensions.FromByte(reset!.Value.Frame.ResetCode ?? 0)
                    == StreamResetCode.Overloaded,
                $"call {id} was reset {reset.Value.Frame.ResetCode}"
            );
            ((IDroppableStream)stream).DropUnread();
            Expect.That(
                peer.Subject.BufferedBytes == 0,
                $"{peer.Subject.BufferedBytes} bytes held after call {id}"
            );
        }

        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
    }

    [Test]
    public async Task OtSes923_AResetKeepsNoFrameOfTheStreamAndHoldsOnlyItsNumber()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);

        // 3 MiB are queued and unread; 2 MiB more pass the 4 MiB cap of the stream: it is reset overloaded.
        await peer.SendAsync(1, Message(3 * 1024 * 1024)).ConfigureAwait(false);
        await peer.SendAsync(1, Message(2 * 1024 * 1024)).ConfigureAwait(false);
        var reset = await peer.ReceiveAsync().ConfigureAwait(false);
        Expect.That(reset is { Frame.Type: FrameType.Reset }, $"the peer read {reset?.Frame.Type}");

        // What the call had not read is gone with the budget it was charged, and the id waits for the answer.
        var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(read.Length == 0, $"the stream still held {read.Length} bytes");
        // The RESET frame itself is charged until its write ends, a moment after the peer has read it.
        await BudgetTests
            .WaitUntil(() => peer.Subject.BufferedBytes == 0, "the budget is at rest")
            .ConfigureAwait(false);
        Expect.That(
            peer.Subject.AwaitingResetIds == 1,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
        Expect.That(
            peer.Subject.RoutedStreams == 0,
            $"{peer.Subject.RoutedStreams} streams are routed"
        );
    }

    [Test]
    public async Task OtSes920_TheFramesOfAnIdThatWaitsForAnAnswerAreDiscardedUntilThePeersTerminalFrame()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            peer.Subject.AwaitingResetIds == 1,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );

        // The peer's frames before it reads the RESET are discarded, and its terminal frame is the answer: the number goes.
        await peer.SendAsync(1, Message(10)).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);
        _ = await AcceptAsync(peer, 2).ConfigureAwait(false);
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
    }

    [Test]
    public async Task OtSes923_ATerminalFrameTheQueueRefusedEndsACallThatHadEndedItsOwnDirection()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        // The OPEN and a MESSAGE fill the 4 MiB cap of the queue, and the END that follows is refused. Both directions have
        // ended, so no RESET is owed; the call must see the stream end and not wait for ever, and what it did not read is
        // released.
        await peer.SendAsync(1, FillingMessage()).ConfigureAwait(false);
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);

        // The next OPEN is accepted only after the receive loop has judged the END; the call reads after that.
        _ = await AcceptAsync(peer, 2).ConfigureAwait(false);
        for (var i = 0; i < 2; i++)
        {
            var frame = await stream
                .ReadAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(frame.Length > 0, $"frame {i} was empty");
        }

        var end = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(end.Length == 0, "the call did not see the stream end");
        Expect.That(stream.PeerReset == StreamResetCode.Overloaded, $"reset {stream.PeerReset}");
        Expect.That(
            peer.Subject.RoutedStreams == 1,
            $"{peer.Subject.RoutedStreams} streams are routed, the one of the next call expected"
        );
        Expect.That(
            peer.Subject.BufferedBytes == SessionLimits.HeldFrameCharge(Frames.Chat()),
            $"{peer.Subject.BufferedBytes} bytes are held, the OPEN of the next call expected"
        );
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
    }

    [Test]
    public async Task OtSes923_AResetThatNeverReachedTheWireStillWaitsForThePeersTerminalFrame()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync().ConfigureAwait(false);

        Exception? failure = null;
        try
        {
            await stream.ResetAsync(StreamResetCode.Cancel, cancelled.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            failure = ex;
        }

        Expect.That(failure is OperationCanceledException, $"the reset ended with {failure}");

        // The id is discarded and counted until the peer's terminal frame, so the bound covers it.
        Expect.That(
            peer.Subject.AwaitingResetIds == 1,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
        await peer.SendAsync(1, Frames.End()).ConfigureAwait(false);
        _ = await AcceptAsync(peer, 2).ConfigureAwait(false);
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait after the peer's END"
        );
    }

    [Test]
    public async Task OtSes920_AResetThatIsAlreadyOnItsWayIsNotSentTwice()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        var muxStream = (WebSocketDuplex.WebSocketMuxStream)stream;

        // Another RESET of the stream, such as the answer to one that crossed it, claimed the stream first.
        Expect.That(muxStream.TryClaimReset(), "the first claim");
        Expect.That(!muxStream.TryClaimReset(), "the second claim");
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await peer
            .Subject.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        while (await peer.ReceiveAsync().ConfigureAwait(false) is not null) { }

        Expect.That(peer.Resets.Count == 0, $"{peer.Resets.Count} RESET frames");
    }

    [Test]
    public async Task OtSes241_ASessionThatIsClosingOwesNoReset()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);
        var stream = await AcceptAsync(peer, 1).ConfigureAwait(false);
        await peer
            .Subject.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await stream
            .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        while (await peer.ReceiveAsync().ConfigureAwait(false) is not null) { }

        Expect.That(peer.Resets.Count == 0, $"{peer.Resets.Count} RESET frames after the close");
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
    }

    [Test]
    public async Task OtSes923_ACallResetWhileThePeerStillSendsFramesNeverClosesTheSession()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: true)
            .ConfigureAwait(false);

        // The application resets each call as the peer is sending its frames: a frame of the call finds its id with the
        // stream or in the set of ids that wait, never in neither, and the peer's END answers the RESET (OT-SES-920).
        // A race here would close the session protocol-violation.
        const int calls = 1500;
        var resets = new List<Task>();
        for (ulong id = 1; id <= calls; id++)
        {
            var stream = await AcceptAsync(peer, id).ConfigureAwait(false);
            resets.Add(
                Task.Run(async () =>
                    await stream.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                )
            );
            for (var i = 0; i < 3; i++)
            {
                await peer.SendAsync(id, Message(1)).ConfigureAwait(false);
            }

            await peer.SendAsync(id, Frames.End()).ConfigureAwait(false);
        }

        await Task.WhenAll(resets).Within("the resets").ConfigureAwait(false);
        await peer.SendAsync(calls + 1, Frames.Chat()).ConfigureAwait(false);
        _ = await AcceptAsync(peer, calls + 1).ConfigureAwait(false);
        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
    }

    /// <summary>The peer opens call <paramref name="id"/> and the duplex hands the stream over.</summary>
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

    private static byte[] Message(int payload) =>
        FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[payload]));

    /// <summary>
    /// The MESSAGE that, behind the OPEN of <see cref="AcceptAsync"/> that is queued unread, fills the cap of a stream's
    /// queue exactly (the payload limit of the operation, 4 MiB): it fits, and the next frame does not. Its header is the
    /// type byte and a four-byte length.
    /// </summary>
    private static byte[] FillingMessage() =>
        Message(SessionLimits.MessagePayload - Frames.Chat().Length - 5);

    private static async Task FillOperationCapAsync(Rfc6455Client raw, HoldHandler hold)
    {
        for (ulong id = 1; id <= Held; id++)
        {
            await SendAsync(raw, id, Frames.Chat()).ConfigureAwait(false);
        }

        await BudgetTests
            .WaitUntil(() => hold.Holds == Held, "98 calls are held")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sends <paramref name="count"/> OPEN frames of a call the server refuses (the cap holds), at most 100 at a time (the
    /// accept queue), reads a RESET <c>refused</c> for each, and answers each when asked. Returns the next id.
    /// </summary>
    private static async Task<ulong> RefuseBatchesAsync(
        Rfc6455Client raw,
        ulong first,
        int count,
        bool answer
    )
    {
        var next = first;
        var left = count;
        while (left > 0)
        {
            var batch = Math.Min(left, 100);
            for (var i = 0; i < batch; i++)
            {
                await SendAsync(raw, next + (ulong)i, Frames.Get()).ConfigureAwait(false);
            }

            var seen = new HashSet<ulong>();
            for (var i = 0; i < batch; i++)
            {
                var reset = await ReceiveAsync(raw).ConfigureAwait(false);
                Expect.That(
                    reset.Frame is { Type: FrameType.Reset },
                    $"stream {reset.Id} got {reset.Frame.Type}"
                );
                Expect.That(
                    StreamResetCodeExtensions.FromByte(reset.Frame.ResetCode ?? 0)
                        == StreamResetCode.Refused,
                    $"stream {reset.Id} was reset {reset.Frame.ResetCode}"
                );
                seen.Add(reset.Id);
            }

            Expect.That(seen.Count == batch, $"{seen.Count} resets for {batch} streams");
            if (answer)
            {
                foreach (var id in seen)
                {
                    await SendAsync(raw, id, Cancel).ConfigureAwait(false);
                }
            }

            next += (ulong)batch;
            left -= batch;
        }

        return next;
    }

    /// <summary>A unary call on <paramref name="id"/> is served: its MESSAGE and END come back.</summary>
    private static async Task ExpectServedAsync(Rfc6455Client raw, ulong id)
    {
        await SendAsync(raw, id, Frames.Get()).ConfigureAwait(false);
        await SendAsync(raw, id, Frames.End()).ConfigureAwait(false);
        var message = await ReceiveAsync(raw).ConfigureAwait(false);
        var end = await ReceiveAsync(raw).ConfigureAwait(false);
        Expect.That(
            message.Id == id
                && message.Frame.Type == FrameType.Message
                && end.Id == id
                && end.Frame.Type == FrameType.End,
            $"stream {id} got {message.Frame.Type} on {message.Id}, then {end.Frame.Type} on {end.Id}"
        );
    }

    private static Task SendAsync(Rfc6455Client raw, ulong id, byte[] frame) =>
        raw.SendBinaryAsync(Frames.SocketMessage(id, frame), CancellationToken.None);

    private static async Task<(ulong Id, SessionFrame Frame)> ReceiveAsync(Rfc6455Client raw)
    {
        var message = await raw.ReceiveBinaryAsync(CancellationToken.None)
            .Within("a message of the server")
            .ConfigureAwait(false);
        var reason = WebsocketMessage.TryRead(
            message,
            SessionLimits.MessagePayload,
            out var id,
            out var frame
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"message {reason}");
        return (id, frame!);
    }
}
