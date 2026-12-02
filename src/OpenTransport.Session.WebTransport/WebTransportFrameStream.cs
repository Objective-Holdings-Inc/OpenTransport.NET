using System;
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
/// budget before they are pulled from QUIC (OT-SES-950).
/// </summary>
internal sealed class WebTransportFrameStream : IDuplexStream
{
    private const int StartCapacity = 256;
    private const int CompactAt = 4096;
    private const int Chunk = 16 * 1024;
    private readonly WebTransportStream _stream;
    private readonly WebTransportSession _session;
    private readonly Action _publishSessionEnd;
    private readonly BindingLimits _limits;
    private readonly bool _frameDeadlineClosesSession;
    private byte[] _buffer = new byte[StartCapacity];
    private int _count;
    private int _offset;
    private int _charged;
    private bool _peerFinished;
    private StreamResetCode? _peerReset;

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

    public StreamResetCode? PeerReset => _peerReset;

    public async ValueTask WriteAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        var held = frame.Length > 0 && _limits.Budget.TryHold(frame.Length);
        if (frame.Length > 0 && !held)
        {
            await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
            throw new OperationCanceledException();
        }

        try
        {
            await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (held)
            {
                _limits.Budget.Release(frame.Length);
            }
        }
    }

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
                    when (ex.StreamErrorCode is uint code && !_session.Closed.IsCompleted)
                {
                    DropBuffered();
                    _peerReset =
                        code <= byte.MaxValue
                            ? StreamResetCodeExtensions.FromByte((byte)code)
                            : StreamResetCode.InternalError;
                    _peerFinished = true;
                    return ReadOnlyMemory<byte>.Empty;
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
