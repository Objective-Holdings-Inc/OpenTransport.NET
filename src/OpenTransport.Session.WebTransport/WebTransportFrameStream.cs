// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>
/// One WebTransport stream as an <see cref="IDuplexStream"/>. One read returns one frame. A session-ending
/// abort waits until the session close is visible before the read returns empty. A claimed length above the
/// frame's section 12 limit is returned as the header alone (OT-SES-101). Bytes enter the shared session
/// budget before they are pulled from QUIC (OT-SES-950). A peer reset is observed without a read or a write
/// (OT-SES-501): <c>RESET_STREAM</c> faults the reading side of the QUIC stream at once, even with data still
/// unread, and <c>STOP_SENDING</c> faults the writing side, the one signal of a client that already sent its FIN.
/// A FIN completes the reading side only after the data is read and does not fault it. The first peer abort,
/// whichever path sees it, is the one reset raised.
/// </summary>
internal sealed class WebTransportFrameStream : IDuplexStream, IPrechargedWrite, IResetObservable
{
    private const int StartCapacity = 256;
    private const int CompactAt = 4096;
    private const int Chunk = 16 * 1024;
    private readonly WebTransportStream _stream;
    private readonly WebTransportSession _session;
    private readonly Action _publishSessionEnd;
    private readonly BindingLimits _limits;
    private readonly bool _frameDeadlineClosesSession;
    private readonly object _resetSync = new();
    private byte[] _buffer = new byte[StartCapacity];
    private int _count;
    private int _offset;
    private int _charged;
    private bool _peerFinished;
    private StreamResetCode? _peerReset;
    private Action<StreamResetCode>? _resetObserved;
    private bool _watchingResets;
    private bool _resetRaised;

    internal WebTransportFrameStream(
        WebTransportStream stream,
        WebTransportSession session,
        Action publishSessionEnd,
        BindingLimits limits,
        bool frameDeadlineClosesSession
    )
    {
        _stream = stream;
        _session = session;
        _publishSessionEnd = publishSessionEnd;
        _limits = limits;
        _frameDeadlineClosesSession = frameDeadlineClosesSession;
    }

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
                Watch(_stream.WritesClosed);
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
        if (closed.Exception?.InnerException is WebTransportException aborted)
        {
            ObservePeerReset(aborted);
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
    /// the abort calls this before it returns, so the call is cancelled before its handler sees the failure and the
    /// failure is not taken for a handler fault (OT-SES-410).
    /// </summary>
    private void ObservePeerReset(WebTransportException aborted)
    {
        if (PeerResetCode(aborted) is not StreamResetCode reset)
        {
            return;
        }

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
        WriteChargedAsync(frame, charged: 0, cancellationToken);

    public async ValueTask WriteChargedAsync(
        ReadOnlyMemory<byte> frame,
        int charged,
        CancellationToken cancellationToken
    )
    {
        if (charged < 0 || charged > frame.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(charged),
                "A precharged write cannot exceed the frame."
            );
        }

        // Bytes already on the session buffer stay there until the caller releases them. Holding them
        // again would be a second cap (OT-SES-950).
        var extra = frame.Length - charged;
        var held = extra > 0 && _limits.Budget.TryHold(extra);
        if (extra > 0 && !held)
        {
            await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
            throw new OperationCanceledException();
        }

        try
        {
            await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (WebTransportException ex) when (StreamIsGone(ex))
        {
            ObservePeerReset(ex);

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
                if (TryTake(out var frame))
                {
                    return frame;
                }

                if (_peerFinished)
                {
                    return _count == _offset ? ReadOnlyMemory<byte>.Empty : TakeRemainder();
                }

                var want = NextReadCount();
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

                if (!_limits.Budget.TryHold(want))
                {
                    DropBuffered();
                    await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }

                _charged += want;
                EnsureRoom(want);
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

                int read;
                try
                {
                    read = await _stream
                        .ReadAsync(_buffer.AsMemory(_count, want), readToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (DeadlineFired(frameDeadline, cancellationToken))
                {
                    DropBuffered();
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
                    DropBuffered();
                    throw;
                }
                catch (WebTransportException ex)
                    when (PeerResetCode(ex) is not null && !_session.Closed.IsCompleted)
                {
                    // OT-SES-102: a reset inside a frame ends it as a FIN does. The bytes of the frame so far go to the
                    // codec, which refuses them (`under-read`); the empty end follows.
                    Uncharge(want);
                    _peerFinished = true;
                    var buffered = _count == _offset ? ReadOnlyMemory<byte>.Empty : TakeRemainder();
                    ObservePeerReset(ex);
                    return buffered;
                }
                catch (WebTransportException)
                {
                    DropBuffered();
                    await EndForSessionAsync(cancellationToken).ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }
                catch (ObjectDisposedException)
                {
                    DropBuffered();
                    await EndForSessionAsync(cancellationToken).ConfigureAwait(false);
                    return ReadOnlyMemory<byte>.Empty;
                }
                finally
                {
                    linked?.Dispose();
                }

                if (read == 0)
                {
                    Uncharge(want);
                    _peerFinished = true;
                    continue;
                }

                Uncharge(want - read);
                _count += read;
            }
        }
        finally
        {
            frameDeadline?.Dispose();
        }
    }

    public ValueTask FinishAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        _stream.CompleteWrites();
        return ValueTask.CompletedTask;
    }

    public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        // Read abort is STOP_SENDING. The send direction, including a FIN already written, stays.
        _stream.Abort(QuicAbortDirection.Read, (uint)code);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
    {
        DropBuffered();
        // Abort both directions now. DisposeAsync would otherwise finish a blocked send gracefully
        // and wait until a peer that is not reading acknowledges it.
        _stream.Abort(QuicAbortDirection.Both, (uint)code);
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

        try
        {
            await _stream.DisposeAsync().AsTask().WaitAsync(bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            // The abort was already sent. The accept loop and the operation slot do not wait out the peer.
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

    private async ValueTask EndForSessionAsync(CancellationToken cancellationToken)
    {
        if (!_session.Closed.IsCompleted)
        {
            try
            {
                await _session.Closed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WebTransportException)
            {
                // Closed faulted. Publish maps that to going-away.
            }
        }

        _publishSessionEnd();
        _peerFinished = true;
        _count = _offset;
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
            Uncharge(headerLength);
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
        Uncharge(total);
        Compact();
        return true;
    }

    private int NextReadCount()
    {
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

        return Math.Min(missing, Chunk);
    }

    private static bool RefusesPayload(byte typeByte, ulong length, int headerLength)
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

        return length > (ulong)SessionLimits.PayloadLimit(type, SessionLimits.MessagePayload);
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
        Uncharge(length);
        return copy;
    }

    private ReadOnlyMemory<byte> Copy(int offset, int length)
    {
        var copy = new byte[length];
        Buffer.BlockCopy(_buffer, offset, copy, 0, length);
        return copy;
    }

    private void DropBuffered()
    {
        Uncharge(_charged);
        _count = _offset;
    }

    private void Uncharge(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        _limits.Budget.Release(bytes);
        _charged -= bytes;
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
