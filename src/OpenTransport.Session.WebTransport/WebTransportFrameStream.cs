// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>
/// One WebTransport stream as an <see cref="IDuplexStream"/>. One read returns one frame. A session-ending
/// abort on a read or a write waits up to <see cref="SessionCloseWaitTimeout"/> for the session close to become
/// visible; when the session has not ended by then, the abort is a reset of the call, <c>internal-error</c>
/// (OT-SES-266). A claimed length
/// above the frame's section 12 limit is returned as the header alone (OT-SES-101). Bytes enter the shared
/// session budget before they are pulled from QUIC (OT-SES-950). A peer reset is observed without a read or a
/// write (OT-SES-501): <c>RESET_STREAM</c> faults the reading side of the QUIC stream at once, even with data
/// still unread, and <c>STOP_SENDING</c> faults the writing side, the one signal of a client that already sent
/// its FIN. A FIN completes the reading side only after the data is read and does not fault it. The first peer
/// abort, whichever path sees it, is the one reset raised.
/// </summary>
internal sealed class WebTransportFrameStream
    : IDuplexStream,
        IPrechargedWrite,
        IResetObservable,
        IReleasableStream,
        IAtomicFinishStream,
        IPeerEndObservable
{
    private const int StartCapacity = 256;
    private const int CompactAt = 4096;
    private const int Chunk = 16 * 1024;
    private const int FinishedByUs = 1;
    private const int PeerTerminalRead = 2;
    private const int PeerFinSeen = 4;
    private const int SendAborted = 8;
    private const int PeerAborted = 16;

    /// <summary>
    /// How long a side waits for <see cref="WebTransportSession.Closed"/> after it read a <c>WT_SESSION_GONE</c> reset
    /// (<see cref="WebTransportError.SessionClosed"/> or <see cref="WebTransportError.SessionReset"/>), counted on the
    /// session clock. Fixed (OT-SES-266). A genuine session close delivers its close capsule within it; past it the reset
    /// is a reset of the call, read as <c>internal-error</c>.
    /// </summary>
    internal static readonly TimeSpan SessionCloseWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly ReadOnlyMemory<byte> EndFrame = FrameBytes.Encode(SessionFrame.End);
    private readonly WebTransportStream _stream;
    private readonly WebTransportSession _session;
    private readonly Action _publishSessionEnd;
    private readonly BindingLimits _limits;
    private readonly bool _frameDeadlineClosesSession;
    private readonly StreamRole _role;
    private readonly object _resetSync = new();
    private byte[] _buffer = new byte[StartCapacity];
    private int _count;
    private int _offset;

    /// <summary>
    /// Buffered receive bytes (<c>_count - _offset</c>). Updated with a release store on every buffer mutation so
    /// foreign threads (<see cref="StopSendingAsync"/>, <see cref="ResetAsync"/>) can read emptiness without tearing
    /// across <see cref="Compact"/>.
    /// </summary>
    private int _bufferedBytes;

    private readonly object _chargeSync = new();
    private int _charged;

    /// <summary>
    /// Sticky under <see cref="_chargeSync"/>: set by <see cref="DropBuffered"/> (including from
    /// <see cref="ResetAsync"/> on another thread) and never cleared. The <see cref="ReadAsync"/> owner clears the
    /// receive buffer when it observes this; the foreign caller only drains the charge.
    /// </summary>
    private bool _dropped;

    private bool _peerFinished;
    private StreamResetCode? _peerReset;
    private Action<StreamResetCode>? _resetObserved;
    private bool _watchingResets;
    private bool _resetRaised;
    private int _directionsEnded;
    private int _writesCompleted;
    private int _released;
    private int _readWaiting;
    private int _watchingWrites;
    private TaskCompletionSource<Task<bool>>? _sessionGone;
    private TaskCompletionSource<Task<bool>>? _localEnd;
    private readonly TaskCompletionSource _readReturned = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal WebTransportFrameStream(
        WebTransportStream stream,
        WebTransportSession session,
        Action publishSessionEnd,
        BindingLimits limits,
        bool frameDeadlineClosesSession,
        StreamRole role,
        Func<ReadOnlyMemory<byte>, int>? operationMessageLimit = null
    )
    {
        _stream = stream;
        _session = session;
        _publishSessionEnd = publishSessionEnd;
        _limits = limits;
        _frameDeadlineClosesSession = frameDeadlineClosesSession;
        _role = role;
        _operationMessageLimit = operationMessageLimit;
        // Control: START_SENDING / WritesClosed can arrive before anyone subscribes ResetObserved
        // (handshake / refresh / idle control). Watch on construction so the signal is never lost (OT-SES-201 N20).
        if (role == StreamRole.Control)
        {
            Watch(_stream.WritesClosed);
        }
    }

    // OT-SES-950: the message limit of this stream's MESSAGE frames, judged from its OPEN by the duplex (server
    // operation streams only; null keeps MessagePayload). Set in ReadAsync before any byte after the OPEN is read.
    private readonly Func<ReadOnlyMemory<byte>, int>? _operationMessageLimit;
    private int _messageLimit = SessionLimits.MessagePayload;

    internal Task WritesClosed => _stream.WritesClosed;

    public StreamResetCode? PeerReset
    {
        get
        {
            lock (_resetSync)
            {
                return _peerReset;
            }
        }
    }

    // NextReadCount pulls one frame at a time, so after OPEN no subsequent frame has been read from QUIC yet, and
    // under OT-SES-266 bytes not yet read from the transport have not arrived; a bare FIN without END is not END.
    public bool PeerEndArrived => false;

    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "IResetObservable takes the reset code, not EventArgs."
    )]
    public event Action<StreamResetCode>? ResetObserved
    {
        add
        {
            bool watch;
            lock (_resetSync)
            {
                _resetObserved += value;
                watch = !_watchingResets;
                _watchingResets = true;
            }

            // One watch per side, started outside the lock: on a side that already closed the continuation runs
            // here. Each watch ends with its side, which a dispose of the stream ends too.
            if (watch)
            {
                Watch(_stream.ReadsClosed);
                // Control already watches WritesClosed from construction (OT-SES-201 N20).
                if (_role != StreamRole.Control)
                {
                    Watch(_stream.WritesClosed);
                }
            }
        }
        remove
        {
            lock (_resetSync)
            {
                _resetObserved -= value;
            }
        }
    }

    private void Watch(Task side)
    {
        var held = _limits.ResetWatchHeld;
        _ = (held is null ? side : AfterHeldAsync(held, side)).ContinueWith(
            static (closed, state) => ((WebTransportFrameStream)state!).OnSideClosed(closed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static async Task AfterHeldAsync(Task held, Task side)
    {
        await held.ConfigureAwait(false);
        await side.ConfigureAwait(false);
    }

    /// <summary>
    /// A side closed. Only a peer abort is a reset: a FIN, a delivered FIN of ours, a local abort or dispose, and
    /// a session that ended are not. Reading the exception observes it.
    /// </summary>
    private void OnSideClosed(Task closed)
    {
        if (closed.Exception?.InnerException is not WebTransportException aborted)
        {
            return;
        }

        ObservePeerReset(aborted);
        if (
            aborted.Error is WebTransportError.SessionClosed or WebTransportError.SessionReset
            && !_session.Closed.IsCompleted
        )
        {
            // A side that reads nothing still has to end a call the session never ends (OT-SES-266).
            _ = WaitForSessionEndAsync(sessionGone: true, CancellationToken.None).AsTask();
        }
    }

    /// <summary>
    /// The reset a peer abort carries, or null when <paramref name="exception"/> is not a peer abort of this stream
    /// (a session that ended, a local abort). A code the table does not hold, including an abort whose HTTP/3 code
    /// has no WebTransport code (a reserved code point or one outside the range), is <c>internal-error</c>
    /// (OT-SES-500).
    /// </summary>
    internal static StreamResetCode? PeerResetCode(WebTransportException exception) =>
        exception.Error is not WebTransportError.StreamAborted ? null
        : exception.StreamErrorCode is uint code && code <= byte.MaxValue
            ? StreamResetCodeExtensions.FromByte((byte)code)
        : StreamResetCode.InternalError;

    /// <summary>
    /// Records the peer's reset code and raises <see cref="ResetObserved"/> once. A write or a read that fails on
    /// the abort calls this before it returns. <c>CancelCall</c> runs asynchronously afterward, so the handler may
    /// see the OCE before its call token is cancelled; <c>PeerReset</c> still marks the failure as owner cancel
    /// rather than a handler fault (OT-SES-410).
    /// </summary>
    private void ObservePeerReset(WebTransportException aborted)
    {
        if (PeerResetCode(aborted) is StreamResetCode reset)
        {
            RaiseReset(reset);
        }
    }

    private void RaiseReset(StreamResetCode reset)
    {
        Action<StreamResetCode>? observed;
        lock (_resetSync)
        {
            if (_resetRaised)
            {
                return;
            }

            _resetRaised = true;
            _peerReset = reset;
            observed = _resetObserved;
        }

        observed?.Invoke(reset);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken) =>
        WriteCoreAsync(frame, charged: 0, completeWrites: false, cancellationToken);

    public ValueTask WriteAndFinishAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    ) => WriteCoreAsync(frame, charged: 0, completeWrites: true, cancellationToken);

    public ValueTask WriteChargedAsync(
        ReadOnlyMemory<byte> frame,
        int charged,
        CancellationToken cancellationToken
    ) => WriteCoreAsync(frame, charged, completeWrites: false, cancellationToken);

    private async ValueTask WriteCoreAsync(
        ReadOnlyMemory<byte> frame,
        int charged,
        bool completeWrites,
        CancellationToken cancellationToken
    )
    {
        // A frame to send counts its payload plus 64 bytes (OT-SES-930). Bytes already on the session buffer stay
        // there until the caller releases them. Holding them again would be a second cap (OT-SES-950).
        var frameCharge = SessionLimits.HeldFrameCharge(frame.Span);
        if (charged < 0 || charged > frameCharge)
        {
            throw new ArgumentOutOfRangeException(
                nameof(charged),
                "A precharged write cannot exceed the charge of the frame."
            );
        }

        var extra = frameCharge - charged;
        var held = extra > 0 && _limits.Budget.TryHold(extra);
        if (extra > 0 && !held)
        {
            await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
            throw new OperationCanceledException();
        }

        var fin = completeWrites && Interlocked.Exchange(ref _writesCompleted, 1) == 0;
        try
        {
            await _stream.WriteAsync(frame, fin, cancellationToken).ConfigureAwait(false);
        }
        catch (WebTransportException ex) when (StreamIsGone(ex))
        {
            ObservePeerReset(ex);
            if (ex.Error is WebTransportError.SessionClosed or WebTransportError.SessionReset)
            {
                await WaitForSessionEndAsync(sessionGone: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            // The operation task is not observed. A peer abort or a closed session ends the write.
            throw new OperationCanceledException("The stream write ended with the peer.", ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new OperationCanceledException("The stream is closed.", ex);
        }
        finally
        {
            if (held)
            {
                _limits.Budget.Release(extra);
            }
        }

        if (fin)
        {
            DirectionEnded(FinishedByUs);
        }
    }

    private static bool StreamIsGone(WebTransportException exception) =>
        exception.Error
            is WebTransportError.SessionClosed
                or WebTransportError.SessionReset
                or WebTransportError.StreamAborted
                or WebTransportError.OperationAborted;

    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? frameDeadline = null;
        try
        {
            while (true)
            {
                // Looked at again after every QUIC read, so the end of the session while a read waits gives nothing
                // either. The control stream carries the session itself and is not a call's input.
                if (_role != StreamRole.Control && _limits.Withholds)
                {
                    DropBufferedApplied();
                    return ReadOnlyMemory<byte>.Empty;
                }

                // ResetAsync's drop is sticky: do not TryTake or return a remainder from a buffer that a concurrent
                // reset already discarded for budget purposes. Uncharge here so a charge committed after the drop
                // cannot leak for the session lifetime.
                if (IsDropped())
                {
                    DropBufferedApplied();
                    return ReadOnlyMemory<byte>.Empty;
                }

                if (TryTake(out var frame))
                {
                    NotePeerFrame(frame);
                    NoteOperationOpen(frame);
                    return frame;
                }

                // A released stream has nothing more to read: it was released when the call was over.
                // ResetAsync calls DropBuffered before setting _released; re-check the sticky drop after observing
                // release so a concurrent reset cannot slip TakeRemainder through. ReleaseAsync does not drop, so a
                // remainder still surfaces when not dropped.
                if (Volatile.Read(ref _released) != 0)
                {
                    if (IsDropped())
                    {
                        DropBufferedApplied();
                        return ReadOnlyMemory<byte>.Empty;
                    }

                    return _count == _offset ? ReadOnlyMemory<byte>.Empty : TakeRemainder();
                }

                if (Volatile.Read(ref _peerFinished))
                {
                    if (IsDropped())
                    {
                        DropBufferedApplied();
                        return ReadOnlyMemory<byte>.Empty;
                    }

                    return _count == _offset ? ReadOnlyMemory<byte>.Empty : TakeRemainder();
                }

                var want = NextReadCount(out var payloadBytes);
                if (want == 0)
                {
                    if (TryTake(out var header))
                    {
                        return header;
                    }

                    throw new InvalidOperationException(
                        "The frame reader stalled with a complete header."
                    );
                }

                // A frame counts its payload plus 64 bytes from its first byte (OT-SES-930): the first byte is held before
                // it is pulled from QUIC (OT-SES-950), and the rest of the 64 when it has come, so a stream that waits for
                // a frame holds one byte, not 64. The type byte and the length are inside the 64; the payload bytes are
                // held before they are pulled. startsFrame comes from reader-owned buffer state, not unlocked _charged.
                var startsFrame = _count == _offset;
                var charge = payloadBytes + (startsFrame ? 1 : 0);
                if (!_limits.Budget.TryHold(charge))
                {
                    DropBufferedApplied();
                    await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }

                if (!TryCommitCharge(charge))
                {
                    _limits.Budget.Release(charge);
                    DropBufferedApplied();
                    return ReadOnlyMemory<byte>.Empty;
                }

                EnsureRoom(want);
                var readAt = _count;
                if (_count > _offset)
                {
                    ArmFrameDeadline(ref frameDeadline);
                }

                var readToken = cancellationToken;
                CancellationTokenSource? linked = null;
                if (frameDeadline is not null)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        frameDeadline.Token
                    );
                    readToken = linked.Token;
                }

                // The release looks at this flag after it set `_released`, and this read looks at `_released` after it set
                // the flag: one of the two sees the other, so the release never reads beside a read.
                Interlocked.Exchange(ref _readWaiting, 1);
                if (Volatile.Read(ref _released) != 0 || IsDropped())
                {
                    ReadReturned();
                    linked?.Dispose();
                    Uncharge(charge);
                    continue;
                }

                int read;
                try
                {
                    read = await ReadQuicAsync(_buffer.AsMemory(readAt, want), readToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (DeadlineFired(frameDeadline, cancellationToken))
                {
                    DropBufferedApplied();
                    if (_frameDeadlineClosesSession)
                    {
                        // OT-SES-202: a control-stream fault closes the session. The stream is not reset alone.
                        await _limits
                            .Close(SessionCloseCode.ProtocolViolation)
                            .ConfigureAwait(false);
                        throw;
                    }

                    await ResetAsync(StreamResetCode.Timeout, CancellationToken.None)
                        .ConfigureAwait(false);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    DropBufferedApplied();
                    throw;
                }
                catch (WebTransportException ex)
                    when (PeerResetCode(ex) is not null && !_session.Closed.IsCompleted)
                {
                    // OT-SES-102: a reset inside a frame ends it as a FIN does. The bytes of the frame so far go to the
                    // codec, which refuses them (`under-read`); the empty end follows. A concurrent local DropBuffered
                    // (ResetAsync) wins: the local reset discarded the buffer and this read returns the empty end.
                    if (IsDropped())
                    {
                        DropBufferedApplied();
                        ObservePeerReset(ex);
                        DirectionEnded(PeerAborted);
                        ClientStreamStopped();
                        return ReadOnlyMemory<byte>.Empty;
                    }

                    Uncharge(charge);
                    Volatile.Write(ref _peerFinished, true);
                    var buffered = _count == _offset ? ReadOnlyMemory<byte>.Empty : TakeRemainder();
                    ObservePeerReset(ex);
                    DirectionEnded(PeerAborted);
                    ClientStreamStopped();
                    return buffered;
                }
                catch (WebTransportException) when (Volatile.Read(ref _released) != 0)
                {
                    // The call is over and the release stopped this read (STOP_SENDING with cancel, OT-SES-332):
                    // the stream ends here, and the session does not.
                    DropBufferedApplied();
                    return ReadOnlyMemory<byte>.Empty;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _released) != 0)
                {
                    DropBufferedApplied();
                    return ReadOnlyMemory<byte>.Empty;
                }
                catch (WebTransportException ex)
                {
                    DropBufferedApplied();
                    await EndForSessionAsync(SessionIsGone(ex), cancellationToken)
                        .ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }
                catch (ObjectDisposedException)
                {
                    DropBufferedApplied();
                    await EndForSessionAsync(sessionGone: false, cancellationToken)
                        .ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }
                finally
                {
                    linked?.Dispose();
                }

                // ResetAsync may have dropped while this read waited: discard what QUIC wrote into the receive buffer
                // and do not advance _count (that would race Compact / TakeRemainder).
                if (IsDropped())
                {
                    DropBufferedApplied();
                    continue;
                }

                if (read == 0)
                {
                    Uncharge(charge);
                    Volatile.Write(ref _peerFinished, true);
                    DirectionEnded(PeerFinSeen);
                    continue;
                }

                Uncharge(payloadBytes - read);
                _count = readAt + read;
                NoteBufferedBytes();
                _limits.StreamBytesBuffered?.Invoke(_count);
                if (startsFrame)
                {
                    // The frame has its first byte: it counts its 64 bytes now.
                    const int Rest = SessionLimits.HeldFrameOverhead - 1;
                    if (!_limits.Budget.TryHold(Rest))
                    {
                        DropBufferedApplied();
                        await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
                        return ReadOnlyMemory<byte>.Empty;
                    }

                    if (!TryCommitCharge(Rest))
                    {
                        _limits.Budget.Release(Rest);
                        DropBufferedApplied();
                        return ReadOnlyMemory<byte>.Empty;
                    }
                }
            }
        }
        finally
        {
            frameDeadline?.Dispose();
        }
    }

    /// <summary>
    /// The QUIC read, and the word to a release that waits for it that it returned. The error handling of the caller is
    /// no wait for the release.
    /// </summary>
    private async ValueTask<int> ReadQuicAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReadReturned();
        }
    }

    public ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (Volatile.Read(ref _released) != 0 || Interlocked.Exchange(ref _writesCompleted, 1) != 0)
        {
            // The release or an atomic terminal write already finished this direction.
            return ValueTask.CompletedTask;
        }

        try
        {
            _stream.CompleteWrites();
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _released) != 0)
        {
            // The release disposed the stream between the check and the finish.
            return ValueTask.CompletedTask;
        }

        DirectionEnded(FinishedByUs);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Says the read returned, to a release that waits for it. The release sets <c>_released</c> before it looks at
    /// <c>_readWaiting</c>, and this clears <c>_readWaiting</c> before it looks at <c>_released</c>: one of the two sees
    /// the other, and the read never runs beside the drain.
    /// </summary>
    private void ReadReturned()
    {
        Interlocked.Exchange(ref _readWaiting, 0);
        if (Volatile.Read(ref _released) != 0)
        {
            _readReturned.TrySetResult();
        }
    }

    /// <summary>
    /// What the peer's frame means for the call. A client stream is over when both directions have ended (OT-SES-333):
    /// the server's <c>END</c> after the client finished, or a <c>PROBLEM</c>, which ends the stream and stops the
    /// client's own sending (OT-SES-332). Only a whole, valid frame counts: a refused header or a frame the peer may not
    /// send ends nothing. A server stream is never over by what the client sends: its owner releases it.
    /// </summary>
    private void NotePeerFrame(ReadOnlyMemory<byte> frame)
    {
        if (_role != StreamRole.ClientOperation)
        {
            return;
        }

        var bytes = frame.Span;
        var isEnd = bytes.SequenceEqual(EndFrame.Span);
        var isProblem =
            !isEnd
            && bytes.Length > 0
            && bytes[0] == (byte)FrameType.Problem
            && FrameCodec.TryRead(
                bytes,
                SessionTransportKind.WebTransport,
                SessionLimits.MessagePayload,
                out _,
                out var consumed
            ) == FrameReason.None
            && consumed == bytes.Length;
        if (!isEnd && !isProblem)
        {
            return;
        }

        // OT-SES-333, OT-SES-342: check any already-received FIN without blocking. A well-framed terminal without FIN
        // leaves the server direction open until FIN arrives or the caller sends STOP_SENDING.
        var fin =
            Volatile.Read(ref _peerFinished)
            || (_count == _offset && _stream.ReadsClosed.IsCompletedSuccessfully);
        DirectionEnded(PeerTerminalRead | (fin ? PeerFinSeen : 0));
        if (isProblem && fin)
        {
            // The PROBLEM stops the client's own sending, which the server's STOP_SENDING (cancel) reports as the
            // peer's reset (OT-SES-332): the stream is released only when our direction has closed, so the reset is
            // seen before the stream is gone.
            ClientStreamStopped();
        }
    }

    /// <summary>
    /// The server ended a client stream and stops the client's sending: it sent a <c>PROBLEM</c>, or reset the stream.
    /// Our direction is over when its side closes, which the server's STOP_SENDING (reported as the peer's reset,
    /// OT-SES-332), our own finish or the end of the session does; the stream is released then, so the reset is seen
    /// before the stream is gone. One watcher per stream.
    /// </summary>
    private void ClientStreamStopped()
    {
        if (
            _role == StreamRole.ClientOperation
            && Interlocked.Exchange(ref _watchingWrites, 1) == 0
        )
        {
            _ = EndWhenWritesClosedAsync();
        }
    }

    private async Task EndWhenWritesClosedAsync()
    {
        try
        {
            await _stream.WritesClosed.ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The server stopped our sending, or the session ended: either way our direction is over.
        }

        DirectionEnded(SendAborted);
    }

    private static bool IsBothClosed(int bits) =>
        (bits & (FinishedByUs | SendAborted)) != 0 && (bits & (PeerFinSeen | PeerAborted)) != 0;

    /// <summary>
    /// A QUIC stream that is over returns its stream credit and its slot in the session only when it is disposed
    /// (OT-SES-951). The two events of a client stream are the finish of its direction and the end of the peer's; the
    /// second of them releases the stream.
    /// </summary>
    private void DirectionEnded(int direction)
    {
        var before = Interlocked.Or(ref _directionsEnded, direction);
        var after = before | direction;
        if (_role == StreamRole.ClientOperation && !IsBothClosed(before) && IsBothClosed(after))
        {
            _ = ReleaseAsync().AsTask();
        }
    }

    private bool IsPeerFinSeen(bool bufferEmpty) =>
        (Volatile.Read(ref _directionsEnded) & PeerFinSeen) != 0
        || Volatile.Read(ref _peerFinished)
        || (bufferEmpty && _stream.ReadsClosed.IsCompletedSuccessfully);

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        using var bound = new CancellationTokenSource(_limits.ResetDisposeTimeout, _limits.Clock);
        _limits.ReleaseBoundArmed?.Invoke();
        try
        {
            // A read that is waiting cannot share the stream with the drain: it returns first, with the frame or the end
            // the peer sends, and the bound ends the wait by stopping it.
            var drain = true;
            if (Volatile.Read(ref _readWaiting) != 0)
            {
                try
                {
                    await _readReturned.Task.WaitAsync(bound.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (bound.IsCancellationRequested)
                {
                    StopReading(_stream);
                    drain = false;
                }
            }

            // The peer's direction is let end first, up to its FIN: the dispose aborts a read side that is not finished,
            // and a client that is still writing its END would see its write fail (OT-SES-333).
            var ended = Volatile.Read(ref _directionsEnded);
            var peerDone = (ended & (PeerFinSeen | PeerAborted)) != 0;
            var drained = false;
            if (drain && !peerDone && PeerReset is null && !_stream.ReadsClosed.IsCompleted)
            {
                drained = await DrainPeerAsync(bound.Token).ConfigureAwait(false);
            }

            // What the peer still sends is stopped with cancel (OT-SES-332), not with the session-gone code that the
            // dispose would use. Skip STOP_SENDING when the peer's FIN or abort was already observed (OT-SES-342,
            // OT-SES-500). A direction of ours that did not finish is aborted, not finished: a FIN would pass for a
            // stream that ended with no terminal frame (OT-SES-331).
            ended = Volatile.Read(ref _directionsEnded);
            if (
                !peerDone
                && !drained
                && (ended & (PeerFinSeen | PeerAborted)) == 0
                && !_stream.ReadsClosed.IsCompleted
            )
            {
                StopReading(_stream);
            }

            if ((ended & (FinishedByUs | SendAborted)) == 0)
            {
                _stream.Abort(QuicAbortDirection.Write, (uint)StreamResetCode.Cancel);
            }

            // Our direction is delivered, or the bound passes and it is aborted: a peer that does not read must not hold
            // the stream (OT-SES-951).
            if (!await SendSideClosedAsync(bound.Token).ConfigureAwait(false))
            {
                if (!_stream.WritesClosed.IsCompleted)
                {
                    _stream.Abort(QuicAbortDirection.Write, (uint)StreamResetCode.Cancel);
                }

                if (
                    !peerDone
                    && !drained
                    && (Volatile.Read(ref _directionsEnded) & (PeerFinSeen | PeerAborted)) == 0
                    && !_stream.ReadsClosed.IsCompleted
                )
                {
                    _stream.Abort(QuicAbortDirection.Read, (uint)StreamResetCode.Cancel);
                }
            }
        }
        catch (QuicException)
        {
            // The connection is already gone, and the stream with it.
        }
        catch (WebTransportException)
        {
            // The session is already gone, and the stream with it.
        }
        catch (ObjectDisposedException)
        {
            // A reset disposed the stream first.
        }

        await DisposeStreamAsync(bound.Token).ConfigureAwait(false);
        _limits.StreamReleased?.Invoke();
    }

    /// <summary>STOP_SENDING with <c>cancel</c> (OT-SES-332) in place of the session-gone default of the QUIC stream.</summary>
    private static void StopReading(WebTransportStream stream)
    {
        try
        {
            stream.Abort(QuicAbortDirection.Read, (uint)StreamResetCode.Cancel);
        }
        catch (QuicException)
        {
            // The connection is already gone, and the stream with it.
        }
        catch (ObjectDisposedException)
        {
            // A reset disposed the stream first.
        }
    }

    private async ValueTask<bool> DrainPeerAsync(CancellationToken bound)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(Chunk);
        // The bound stops the read with cancel. A cancelled QUIC read would abort with the session-gone default.
        using var stop = bound.Register(
            static state => StopReading((WebTransportStream)state!),
            _stream
        );
        try
        {
            while (
                await _stream
                    .ReadAsync(scratch.AsMemory(0, Chunk), CancellationToken.None)
                    .ConfigureAwait(false) > 0
            )
            {
                // The call is over: what the peer still sends is dropped, not held.
            }

            return true;
        }
        catch (WebTransportException)
        {
            // The peer reset the stream, the bound stopped the read, or the session ended: the direction is over.
            return false;
        }
        catch (ObjectDisposedException)
        {
            // The stream was disposed by a reset.
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        // Snapshot only: this method does not own the receive buffer. _bufferedBytes is updated with a release store.
        var bufferEmpty = Volatile.Read(ref _bufferedBytes) == 0;
        var peerFin = IsPeerFinSeen(bufferEmpty);
        if ((Volatile.Read(ref _directionsEnded) & PeerAborted) != 0 || peerFin)
        {
            if (peerFin)
            {
                DirectionEnded(PeerFinSeen);
            }

            return ValueTask.CompletedTask;
        }

        if (Volatile.Read(ref _released) == 0)
        {
            // Read abort is STOP_SENDING. The send direction, including a FIN already written, stays.
            try
            {
                _stream.Abort(QuicAbortDirection.Read, (uint)code);
            }
            catch (QuicException)
            {
                // The connection is already gone, and the stream with it.
            }
            catch (ObjectDisposedException)
            {
                // The stream was already disposed.
            }
        }

        DirectionEnded(PeerAborted);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
    {
        // Snapshot only: DropBuffered must not mutate _count/_offset here when ReadAsync owns the buffer.
        var bufferEmpty = Volatile.Read(ref _bufferedBytes) == 0;
        DropBuffered();
        var ended = Volatile.Read(ref _directionsEnded);
        var sendClosed = (ended & (FinishedByUs | SendAborted)) != 0;
        var peerFin = IsPeerFinSeen(bufferEmpty);
        var readClosed = (ended & PeerAborted) != 0 || peerFin;
        if (sendClosed && readClosed)
        {
            // OT-SES-342, OT-SES-500: both directions have already ended (or receive is in Data Recvd/Data Read
            // per RFC 9000 section 3.5); emit neither RESET_STREAM nor STOP_SENDING.
            if (peerFin)
            {
                DirectionEnded(PeerFinSeen);
            }

            return;
        }

        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        var abortWrite = !sendClosed;
        var abortRead = !readClosed;
        var direction = (abortWrite, abortRead) switch
        {
            (true, true) => QuicAbortDirection.Both,
            (true, false) => QuicAbortDirection.Write,
            _ => QuicAbortDirection.Read,
        };
        try
        {
            // Abort only the still-open direction(s) now (OT-SES-500).
            _stream.Abort(direction, (uint)code);
        }
        catch (QuicException)
        {
            // The connection is already gone, and the stream with it.
        }
        catch (ObjectDisposedException)
        {
            // The stream was already disposed.
        }

        if (abortWrite)
        {
            Interlocked.Or(ref _directionsEnded, SendAborted);
        }

        if (abortRead)
        {
            Interlocked.Or(ref _directionsEnded, PeerAborted);
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timer = _limits.Clock.CreateTimer(
            static state => CancelBound((CancellationTokenSource)state!),
            bound,
            _limits.ResetDisposeTimeout,
            Timeout.InfiniteTimeSpan
        );
        if (!await SendSideClosedAsync(bound.Token).ConfigureAwait(false))
        {
            return;
        }

        await DisposeStreamAsync(bound.Token).ConfigureAwait(false);
    }

    private async ValueTask DisposeStreamAsync(CancellationToken bound)
    {
        try
        {
            await _stream.DisposeAsync().AsTask().WaitAsync(bound).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            // The abort or the finish was already sent. The accept loop and the operation slot do not wait out the peer.
        }
        catch (WebTransportException)
        {
            // The stream is already gone with the session.
        }
        catch (QuicException)
        {
            // Dispose observed the abort. The reset was already sent.
        }
        catch (ObjectDisposedException)
        {
            // Dispose already ran.
        }
    }

    private static void CancelBound(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The wait already finished and disposed the source.
        }
    }

    private async ValueTask<bool> SendSideClosedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _stream.WritesClosed.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (WebTransportException)
        {
            // The abort completed the send side with the reset.
            return true;
        }
    }

    private static bool SessionIsGone(WebTransportException exception) =>
        exception.Error is WebTransportError.SessionClosed or WebTransportError.SessionReset;

    private async ValueTask EndForSessionAsync(
        bool sessionGone,
        CancellationToken cancellationToken
    )
    {
        await WaitForSessionEndAsync(sessionGone, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _peerFinished, true);
        ClearReceiveBuffer();
    }

    // One bound per stream: the watch, a read and a write of a reset all wait against the same five seconds (OT-SES-266).
    // Only a side that saw WT_SESSION_GONE has a reset to report when the session stays open: a local abort or a
    // dispose of this side is none.
    private async ValueTask WaitForSessionEndAsync(
        bool sessionGone,
        CancellationToken cancellationToken
    )
    {
        var mine = new TaskCompletionSource<Task<bool>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        // A wait after a local abort does not use up the five seconds of a WT_SESSION_GONE that comes later.
        ref var wait = ref sessionGone ? ref _sessionGone : ref _localEnd;
        var shared = Interlocked.CompareExchange(ref wait, mine, null) ?? mine;
        if (ReferenceEquals(shared, mine))
        {
            mine.SetResult(EndForSessionGoneAsync());
        }

        var ended = await shared.Task.Unwrap().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!ended && sessionGone)
        {
            if (_role == StreamRole.Control)
            {
                // OT-SES-201 / N20: a WT_SESSION_GONE of the control stream with no session end in five
                // seconds closes protocol-violation (the same fixed five seconds as OT-SES-266).
                await _limits.Close(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
            }
            else
            {
                // OT-SES-266, draft-ietf-webtrans-http3-17 section 4.4: a reset with no application error code.
                RaiseReset(StreamResetCode.InternalError);
            }
        }
    }

    private async Task<bool> EndForSessionGoneAsync() =>
        await WaitForSessionEndAsync(
                _session.Closed,
                _publishSessionEnd,
                _limits.Clock,
                _limits.SessionCloseWaitArmed,
                CancellationToken.None
            )
            .ConfigureAwait(false);

    /// <summary>False when the bound passed and the session has not ended.</summary>
    internal static async ValueTask<bool> WaitForSessionEndAsync(
        Task sessionClosed,
        Action publishSessionEnd,
        TimeProvider clock,
        Action? waitArmed,
        CancellationToken cancellationToken
    )
    {
        if (!sessionClosed.IsCompleted)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var timer = clock.CreateTimer(
                static state => CancelBound((CancellationTokenSource)state!),
                bound,
                SessionCloseWaitTimeout,
                Timeout.InfiniteTimeSpan
            );
            try
            {
                waitArmed?.Invoke();
                await sessionClosed.WaitAsync(bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The bound expired and the session is still open (a peer forged WT_SESSION_GONE while leaving CONNECT
                // open).
                return false;
            }
            catch (WebTransportException)
            {
                // Closed faulted. Publish maps that to going-away.
            }
        }

        publishSessionEnd();
        return true;
    }

    private void ArmFrameDeadline(ref CancellationTokenSource? frameDeadline)
    {
        if (frameDeadline is not null || _limits.Deadlines is null)
        {
            return;
        }

        frameDeadline = new CancellationTokenSource(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds),
            _limits.Deadlines
        );
        _limits.FrameDeadlineArmed?.Invoke();
    }

    private static bool DeadlineFired(
        CancellationTokenSource? frameDeadline,
        CancellationToken caller
    ) => frameDeadline is { IsCancellationRequested: true } && !caller.IsCancellationRequested;

    /// <summary>
    /// OT-SES-950: a complete <c>OPEN</c> that is handed on sets the limit of this server operation stream's
    /// <c>MESSAGE</c> frames, judged from its payload. It runs before the next read from QUIC, which pulls only the
    /// frame in progress, so no byte after the <c>OPEN</c> is read while the limit is still
    /// <see cref="SessionLimits.MessagePayload"/>.
    /// </summary>
    private void NoteOperationOpen(ReadOnlyMemory<byte> frame)
    {
        if (_operationMessageLimit is null)
        {
            return;
        }

        if (
            FrameCodec.TryRead(
                frame.Span,
                SessionTransportKind.WebTransport,
                SessionLimits.MessagePayload,
                out var open,
                out var consumed
            ) != FrameReason.None
            || consumed != frame.Length
            || open is not { Type: FrameType.Open }
        )
        {
            return;
        }

        _messageLimit = _operationMessageLimit(open.Payload);
    }

    private bool TryTake(out ReadOnlyMemory<byte> frame)
    {
        frame = ReadOnlyMemory<byte>.Empty;
        var available = _count - _offset;
        if (available < 2)
        {
            return false;
        }

        var varintLength = 1 << (_buffer[_offset + 1] >> 6);
        var headerLength = 1 + varintLength;
        if (available < headerLength)
        {
            return false;
        }

        var varint = _buffer.AsSpan(_offset + 1, varintLength);
        var cursor = 0;
        var reason = SessionVarint.TryRead(varint, ref cursor, out var length);
        if (reason != FrameReason.None || RefusesPayload(_buffer[_offset], length, headerLength))
        {
            frame = Copy(_offset, headerLength);
            _offset += headerLength;
            NoteBufferedBytes();
            UnchargeAll();
            Compact();
            return true;
        }

        var total = headerLength + (int)length;
        if (available < total)
        {
            return false;
        }

        frame = Copy(_offset, total);
        _offset += total;
        NoteBufferedBytes();
        UnchargeAll();
        Compact();
        return true;
    }

    /// <summary>
    /// How many bytes the next read pulls from QUIC, never past the frame in progress. <paramref name="payloadBytes"/> is
    /// how many of them are payload: the header bytes are inside the 64 bytes of the frame's charge (OT-SES-930).
    /// </summary>
    private int NextReadCount(out int payloadBytes)
    {
        payloadBytes = 0;
        var available = _count - _offset;
        if (available < 2)
        {
            return 1;
        }

        var varintLength = 1 << (_buffer[_offset + 1] >> 6);
        var headerLength = 1 + varintLength;
        if (available < headerLength)
        {
            return headerLength - available;
        }

        var varint = _buffer.AsSpan(_offset + 1, varintLength);
        var cursor = 0;
        var reason = SessionVarint.TryRead(varint, ref cursor, out var length);
        if (reason != FrameReason.None || RefusesPayload(_buffer[_offset], length, headerLength))
        {
            return 0;
        }

        var missing = headerLength + (int)length - available;
        if (missing <= 0)
        {
            return 0;
        }

        payloadBytes = Math.Min(missing, Chunk);
        return payloadBytes;
    }

    private bool RefusesPayload(byte typeByte, ulong length, int headerLength)
    {
        if (length > (ulong)SessionLimits.FrameCeiling || length > int.MaxValue)
        {
            return true;
        }

        if (headerLength > int.MaxValue - (int)length)
        {
            return true;
        }

        if (!TryKnowType(typeByte, out var type))
        {
            return true;
        }

        return length > (ulong)SessionLimits.PayloadLimit(type, _messageLimit);
    }

    private static bool TryKnowType(byte value, out FrameType type)
    {
        switch (value)
        {
            case 0x01:
                type = FrameType.Hello;
                return true;
            case 0x02:
                type = FrameType.Authenticate;
                return true;
            case 0x03:
                type = FrameType.Authenticated;
                return true;
            case 0x04:
                type = FrameType.Drain;
                return true;
            case 0x05:
                type = FrameType.Refresh;
                return true;
            case 0x06:
                type = FrameType.Refreshed;
                return true;
            case 0x10:
                type = FrameType.Open;
                return true;
            case 0x11:
                type = FrameType.Message;
                return true;
            case 0x12:
                type = FrameType.End;
                return true;
            case 0x13:
                type = FrameType.Problem;
                return true;
            case 0x14:
                type = FrameType.Push;
                return true;
            case 0x15:
                type = FrameType.Data;
                return true;
            case 0x20:
                type = FrameType.Reset;
                return true;
            default:
                type = default;
                return false;
        }
    }

    private ReadOnlyMemory<byte> TakeRemainder()
    {
        var length = _count - _offset;
        var copy = Copy(_offset, length);
        _offset = _count;
        NoteBufferedBytes();
        UnchargeAll();
        return copy;
    }

    private ReadOnlyMemory<byte> Copy(int offset, int length)
    {
        var copy = new byte[length];
        Buffer.BlockCopy(_buffer, offset, copy, 0, length);
        return copy;
    }

    /// <summary>
    /// Releases held budget immediately and sets the sticky drop flag. Safe from another thread (notably
    /// <see cref="ResetAsync"/>): does not touch <see cref="_buffer"/>, <see cref="_offset"/>, or <see cref="_count"/>.
    /// The flag is strictly monotonic under <see cref="_chargeSync"/> and is never cleared.
    /// </summary>
    private void DropBuffered()
    {
        int release;
        lock (_chargeSync)
        {
            _dropped = true;
            release = _charged;
            _charged = 0;
        }

        if (release > 0)
        {
            _limits.Budget.Release(release);
        }
    }

    /// <summary>
    /// Reader-owned discard of the receive buffer and any remaining charge. Does not touch the sticky
    /// <see cref="_dropped"/> flag (that stays set for the stream's lifetime once <see cref="DropBuffered"/> ran).
    /// </summary>
    private void DropBufferedApplied()
    {
        UnchargeAll();
        ClearReceiveBuffer();
    }

    private bool IsDropped()
    {
        lock (_chargeSync)
        {
            return _dropped;
        }
    }

    /// <summary>
    /// Commits held bytes onto this stream's charge account, or refuses when a drop already ran so the caller can
    /// release them outside the lock.
    /// </summary>
    private bool TryCommitCharge(int bytes)
    {
        lock (_chargeSync)
        {
            if (_dropped)
            {
                return false;
            }

            _charged += bytes;
            return true;
        }
    }

    private void ClearReceiveBuffer()
    {
        _count = _offset;
        Volatile.Write(ref _bufferedBytes, 0);
    }

    private void NoteBufferedBytes() => Volatile.Write(ref _bufferedBytes, _count - _offset);

    private void UnchargeAll() => Uncharge(int.MaxValue);

    /// <summary>
    /// Releases <paramref name="bytes"/> of what this stream holds on the budget, never more than it holds. A reset of the
    /// stream drops what a read in flight holds (<see cref="DropBuffered"/>) from another thread: the read, which then
    /// releases what it charged, finds it released already. What is held is the one account, under a lock, so no byte is
    /// released twice.
    /// </summary>
    private void Uncharge(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        int release;
        lock (_chargeSync)
        {
            release = Math.Min(bytes, _charged);
            _charged -= release;
        }

        if (release > 0)
        {
            _limits.Budget.Release(release);
        }
    }

    private void Compact(bool force = false)
    {
        if (_offset == 0 || (!force && _offset <= CompactAt))
        {
            return;
        }

        var remaining = _count - _offset;
        Buffer.BlockCopy(_buffer, _offset, _buffer, 0, remaining);
        _count = remaining;
        _offset = 0;
        NoteBufferedBytes();
    }

    private void EnsureRoom(int want)
    {
        if (_offset > 0 && _buffer.Length - _count < want)
        {
            Compact(force: true);
        }
        else if (_offset > CompactAt)
        {
            Compact();
        }

        if (_buffer.Length - _count >= want)
        {
            return;
        }

        var next = new byte[_count + want];
        Buffer.BlockCopy(_buffer, 0, next, 0, _count);
        _buffer = next;
    }
}
