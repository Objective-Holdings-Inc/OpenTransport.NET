// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using NetWebSocket = System.Net.WebSockets.WebSocket;

namespace OpenTransport.Session.WebSocket;

/// <summary>A WebSocket connection as an <see cref="IDuplexSession"/> (spec/session.md section 11).</summary>
internal sealed class WebSocketDuplex
    : IDuplexSession,
        IDeliveringSession,
        ILostConnection,
        IControlStreamWriteBound,
        IAsyncDisposable
{
    private const int ReceiveStart = 16 * 1024;

    private int _receiveBufferBytes;
    internal static readonly TimeSpan CloseSendTimeout = TimeSpan.FromSeconds(2);
    private readonly WebSocketWire _wire;
    private readonly NetWebSocket _socket;
    private readonly bool _server;
    private readonly WriteLock _write = new();
    private readonly CancellationTokenSource _run = new();
    private readonly object _gate = new();
    private readonly object _stuckGate = new();
    private readonly TaskCompletionSource _whenClosed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly AcceptQueue _operations;
    private readonly Dictionary<ulong, WebSocketMuxStream> _streams = [];
    private readonly WebSocketMuxStream _control;
    private readonly BindingLimits _limits;
    private readonly ITimer _silence;
    private readonly ITimer? _ping;
    private readonly Task _receive;
    private ulong _nextOutgoing = 1;
    private ulong _nextIncoming = 1;
    private bool _closedByPeer;
    private bool _delivers;
    private SessionCloseCode? _closeCode;
    private Action? _onClosed;
    private bool _closeSignaled;
    private ITimer? _stuckFrameBound;
    private long _stuckFrame;
    private SessionCloseCode _armedStuckClose = SessionCloseCode.Overloaded;

    /// <summary>
    /// Tests hold a frame write after the stuck-frame bound is armed (or suppressed) and before the bytes reach the
    /// wire. Production leaves it null.
    /// </summary>
    internal Func<Task>? HoldFrameWrite;
    private int _disposed;
    private int _pinging;
    private bool _frameOnWire;
    private bool _silencePending;
    private bool _closeFrameSent;

    // The ids of the operation streams whose RESET we sent and nothing has answered (OT-SES-923): the numbers alone.
    // The call that sent the RESET observes the answer, when it still holds the stream; the session holds nothing of it.
    private readonly Dictionary<ulong, WeakReference<WebSocketMuxStream>> _awaitingResets = [];

    // OT-SES-950: the message limit of an operation stream, judged from its OPEN (server only; null keeps
    // MessagePayload).
    private readonly Func<ReadOnlyMemory<byte>, int>? _operationMessageLimit;

    private WebSocketDuplex(
        WebSocketWire wire,
        SessionCodecKind codec,
        bool server,
        TimeProvider clock,
        TimeSpan resetDisposeTimeout,
        bool armFrameDeadlines,
        int sessionBufferBytes,
        TimeProvider silenceClock,
        TimeSpan? pingInterval,
        IPAddress? remoteAddress = null,
        Func<ReadOnlyMemory<byte>, int>? operationMessageLimit = null
    )
    {
        _wire = wire;
        _socket = wire.Socket;
        _server = server;
        Codec = codec;
        Transport = SessionTransportKind.WebSocket;
        RemoteAddress = CallContext.NormalizeRemoteAddress(remoteAddress);
        _operationMessageLimit = operationMessageLimit;
        _limits = new BindingLimits(
            clock,
            resetDisposeTimeout,
            armFrameDeadlines,
            sessionBufferBytes,
            (code, token) => CloseAsync(code, token)
        );
        _operations = new AcceptQueue(SessionLimits.OperationStreams + 2);
        _control = new WebSocketMuxStream(this, 0);
        lock (_gate)
        {
            _streams[0] = _control;
        }

        _wire.ControlActivity += ResetSilence;
        _wire.ApplicationMessage += ResetSilence;
        _silence = silenceClock.CreateTimer(
            _ => _ = OnSilenceAsync(),
            state: null,
            TimeSpan.FromSeconds(SessionLimits.WebSocketSilenceSeconds),
            Timeout.InfiniteTimeSpan
        );
        if (pingInterval is { } interval)
        {
            _ping = silenceClock.CreateTimer(_ => _ = PingAsync(), state: null, interval, interval);
        }

        _receive = Task.Run(() => ReceiveLoopAsync(_run.Token));
    }

    internal static WebSocketDuplex ForServer(
        WebSocketWire wire,
        SessionCodecKind codec,
        TimeProvider deadlines,
        TimeSpan resetDisposeTimeout,
        TimeProvider silenceClock,
        TimeSpan? pingInterval,
        int sessionBufferBytes,
        IPAddress? remoteAddress = null,
        Func<ReadOnlyMemory<byte>, int>? operationMessageLimit = null
    ) =>
        new(
            wire,
            codec,
            server: true,
            deadlines,
            resetDisposeTimeout,
            armFrameDeadlines: true,
            sessionBufferBytes,
            silenceClock,
            pingInterval,
            remoteAddress,
            operationMessageLimit
        );

    internal static WebSocketDuplex ForClient(
        WebSocketWire wire,
        SessionCodecKind codec,
        TimeProvider clock,
        TimeProvider silenceClock
    ) =>
        new(
            wire,
            codec,
            server: false,
            clock,
            TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
            armFrameDeadlines: true,
            SessionLimits.SessionBufferedBytes,
            silenceClock,
            pingInterval: null
        );

    internal NetWebSocket Socket => _socket;

    internal WebSocketWire Wire => _wire;

    internal ISessionBuffer Budget => _limits.Budget;

    internal int BufferedBytes => _limits.Budget.Held;

    internal void AttachClosed(Action onClosed)
    {
        bool run;
        lock (_gate)
        {
            run = _closeSignaled;
            if (!run)
            {
                _onClosed = onClosed;
            }
        }

        if (run)
        {
            onClosed();
        }
    }

    public SessionTransportKind Transport { get; }

    public SessionCodecKind Codec { get; }

    public IPAddress? RemoteAddress { get; }

    public IDuplexStream Control => _control;

    public SessionCloseCode? CloseCode
    {
        get
        {
            lock (_gate)
            {
                return _closeCode;
            }
        }
    }

    public Task WhenClosed => _whenClosed.Task;

    public bool Delivers
    {
        get
        {
            lock (_gate)
            {
                return _delivers;
            }
        }
    }

    /// <summary>The session ended and what had arrived is not delivered (OT-SES-266).</summary>
    private bool Withholds
    {
        get
        {
            lock (_gate)
            {
                return _closeCode is not null && !_delivers;
            }
        }
    }

    /// <summary>The length of the array the receive loop holds now.</summary>
    internal int ReceiveBufferBytes => Volatile.Read(ref _receiveBufferBytes);

#pragma warning disable CS0067 // Datagrams are not a WebSocket session message (OT-SES-020).
    public event Action<ReadOnlyMemory<byte>>? DatagramReceived;
#pragma warning restore CS0067

    public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (_server)
        {
            throw new InvalidOperationException("A server does not open a stream (OT-SES-020).");
        }

        return new ValueTask<IDuplexStream>(new WebSocketMuxStream(this, id: null));
    }

    public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        while (await _operations.TakeAsync(cancellationToken).ConfigureAwait(false) is { } stream)
        {
            yield return stream;
        }
    }

    public ValueTask SendDatagramAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    )
    {
        _ = payload;
        return CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken);
    }

    public void ObservePeerClose(SessionCloseCode code)
    {
        lock (_gate)
        {
            if (_closeCode is null)
            {
                _closeCode = code;
                _closedByPeer = true;
                _delivers = code != SessionCloseCode.ProtocolViolation;
            }
        }

        CompleteClosed();
    }

    public async ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        var send = false;
        lock (_gate)
        {
            if (_closeCode is null)
            {
                _closeCode = code;
                send = true;
            }
        }

        if (!send)
        {
            return;
        }

        await SendCloseAsync(WebSocketCloseCodes.ToSocket(code), code.ToReason(), cancellationToken)
            .ConfigureAwait(false);
        CompleteClosed();
    }

    private TaskCompletionSource? _peerCloseAck;

    private readonly TaskCompletionSource _connectionEnded = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private bool _answerBoundArmed;
    private Task _peerEnd = Task.CompletedTask;

    /// <summary>
    /// Completes when the connection has ended. A server ends it itself: when the peer answers its close, when the peer
    /// ends the connection, 2 s after the close frame, or when the wire was aborted. <see cref="WhenClosed"/> can come
    /// first: a close of this side completes it once the close frame is sent.
    /// </summary>
    internal Task WhenConnectionEnded => _connectionEnded.Task;

    private void AbortWire()
    {
        _wire.Abort();
        EndConnection();
    }

    private void EndConnection()
    {
        if (_server)
        {
            _wire.End();
        }

        SignalConnectionEnded();
    }

    // No more frames are read. A close frame this side wrote may still be on its way to the peer.
    private void ReceiveEnded()
    {
        if (_server && _wire.CloseWritten)
        {
            AwaitPeerEnd();
            return;
        }

        EndConnection();
    }

    // Ending the connection drops what has not left yet, so after a close frame the peer has not answered the server waits
    // for the peer to end the connection, no longer than the frame's bound (RFC 6455 section 7.1.1).
    private void AwaitPeerEnd()
    {
        if (!_server)
        {
            return;
        }

        AwaitPeerAnswer();
        _peerEnd = WatchPeerEndAsync(_run.Token);
    }

    private async Task WatchPeerEndAsync(CancellationToken cancellationToken)
    {
        await _wire.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        // A dispose ends the connection with the request, which lets a close frame just written get out.
        if (Volatile.Read(ref _disposed) == 0)
        {
            EndConnection();
        }
    }

    internal void SignalConnectionEnded() => _connectionEnded.TrySetResult();

    // A connection is held no longer than this after the server's close frame: the server ends it then, and with it the
    // session's place is free (OT-SES-005).
    private void AwaitPeerAnswer()
    {
        lock (_gate)
        {
            if (!_server || _connectionEnded.Task.IsCompleted || _answerBoundArmed)
            {
                return;
            }

            _answerBoundArmed = true;
        }

        _ = EndAtBoundAsync();
    }

    // Owns its timer: the bound holds for as long as the connection does, which can be longer than the session object is
    // in use. The timer is armed before this returns.
    private async Task EndAtBoundAsync()
    {
        using var ended = new CancellationTokenSource();
        var bound = Task.Delay(CloseSendTimeout, _limits.Deadlines ?? _limits.Clock, ended.Token);
        if (await Task.WhenAny(bound, _connectionEnded.Task).ConfigureAwait(false) == bound)
        {
            AbortWire();
            return;
        }

        await ended.CancelAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        bool hadClose;
        bool frameOnWire;
        Task? peerCloseAck;
        lock (_gate)
        {
            hadClose = _closeCode is not null;
            _closeCode ??= SessionCloseCode.GoingAway;
            frameOnWire = _frameOnWire;
            peerCloseAck = _peerCloseAck?.Task;
        }

        // If the peer closed and no frame is stuck on the wire, wait for AcknowledgeCloseAsync
        // within its existing 2 s bound before aborting so the close ack reaches the peer.
        if (!frameOnWire && peerCloseAck is not null)
        {
            await peerCloseAck.ConfigureAwait(false);
        }

        // The owner ends the session object: a frame still on the wire or an already-claimed close is not waited for,
        // and the connection ends with it, with no close frame, which could not pass behind the frame. Otherwise an
        // idle dispose sends its GoingAway close frame before cancelling _run, and CompleteClosed() always runs.
        if (frameOnWire || hadClose)
        {
            // Not EndConnection: a close frame just written gets out with the end of the request, which follows.
            // When no close frame was written, Abort ended the connection itself, so signal at once (OT-SES-005).
            if (_wire.Abort())
            {
                SignalConnectionEnded();
            }
        }
        else
        {
            await SendCloseAsync(
                    WebSocketCloseCodes.ToSocket(SessionCloseCode.GoingAway),
                    SessionCloseCode.GoingAway.ToReason(),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        CompleteClosed();
        try
        {
            await _run.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Cancelling ReceiveAsync aborted a socket whose HttpContext is already gone.
        }
        catch (AggregateException)
        {
            // Same abort, wrapped by CancelAsync.
        }

        await Join(_receive).ConfigureAwait(false);
        await Join(_peerEnd).ConfigureAwait(false);
        // The connection is not signalled ended here: it may still be open, and stays so while the session is being
        // disposed. The bound on an unanswered close frame stays armed (OT-SES-005).
        // A write that ignored the abort may still have the bound armed; it must not fire on a disposed duplex.
        DisarmFrameBound();
        Task? stuckFail;
        lock (_stuckGate)
        {
            stuckFail = _stuckFail;
        }

        if (stuckFail is not null)
        {
            await Join(stuckFail).ConfigureAwait(false);
        }

        _wire.ControlActivity -= ResetSilence;
        _wire.ApplicationMessage -= ResetSilence;
        await _silence.DisposeAsync().ConfigureAwait(false);
        if (_ping is not null)
        {
            await _ping.DisposeAsync().ConfigureAwait(false);
        }

        ReleaseSocket();
        await _wire.DisposeAsync().ConfigureAwait(false);
        _write.Dispose();
        _run.Dispose();
    }

    /// <inheritdoc />
    public ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        TimeSpan? stuckFrameBound,
        bool suppressBound,
        SessionCloseCode closeCode,
        CancellationToken cancellationToken
    )
    {
        if (suppressBound && stuckFrameBound is not null)
        {
            throw new ArgumentException(
                "A suppressed control write cannot also name a stuck-frame bound.",
                nameof(stuckFrameBound)
            );
        }

        if (stuckFrameBound is { } named)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(named, TimeSpan.Zero);
        }

        return SendFrameAsync(
            _control,
            frame,
            charged: 0,
            bound: false,
            cancellationToken,
            suppressStuckBound: suppressBound,
            stuckFrameBound: stuckFrameBound,
            stuckCloseCode: closeCode
        );
    }

    internal async ValueTask SendFrameAsync(
        WebSocketMuxStream stream,
        ReadOnlyMemory<byte> frame,
        int charged,
        bool bound,
        CancellationToken cancellationToken,
        bool suppressStuckBound = false,
        TimeSpan? stuckFrameBound = null,
        SessionCloseCode stuckCloseCode = SessionCloseCode.Overloaded
    )
    {
        // A frame to send counts its payload plus 64 bytes (OT-SES-930); what the session already holds for it is not
        // held again (one cap, OT-SES-950).
        var frameCharge = SessionLimits.HeldFrameCharge(frame.Span);
        if (charged < 0 || charged > frameCharge)
        {
            throw new ArgumentOutOfRangeException(
                nameof(charged),
                "A precharged write cannot exceed the charge of the frame."
            );
        }

        var isReset = frame.Length > 0 && frame.Span[0] == (byte)FrameType.Reset;
        var extra = frameCharge - charged;
        var held = extra > 0 && _limits.Budget.TryHold(extra);
        if (extra > 0 && !held)
        {
            await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
            throw new OperationCanceledException();
        }

        CancellationTokenSource? timeout = null;
        CancellationTokenSource? linked = null;
        var lockToken = cancellationToken;
        // A call's cancel never cuts a frame on the wire: a half-written WebSocket frame cannot be resumed,
        // and the wire ends the transport after a write that did not finish (OpenTransport.NET-archive#151). The caller's token stops
        // the wait for the write lock only; a RESET is sent by ResetStreamAsync with no token, so that its caller's cancel ends
        // the caller's wait and not the RESET. A frame already on the wire takes the stream's cancel at its boundary. Every
        // frame on the wire has the bound of OT-SES-943: 30 s from the start of its write, then the transport is aborted and
        // the session closes overloaded. A bounded write (the answer to a peer RESET, an overloaded reset; always called with
        // CancellationToken.None) waits for the write lock behind queued writers up to 30 s on the session clock, and never
        // cancels an in-flight frame: a reset ends its own stream only (OT-SES-253, OpenTransport.NET-archive#142). Past that
        // wait the transport is aborted and the session closes overloaded; disposing the duplex cancels the wait via _run.Token.
        try
        {
            try
            {
                if (bound)
                {
                    timeout = new CancellationTokenSource(
                        TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds),
                        _limits.Deadlines ?? _limits.Clock
                    );
                    linked = CancellationTokenSource.CreateLinkedTokenSource(
                        timeout.Token,
                        _run.Token
                    );
                    lockToken = linked.Token;
                }
                else if (cancellationToken.CanBeCanceled)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        _run.Token
                    );
                    lockToken = linked.Token;
                }
                else
                {
                    lockToken = _run.Token;
                }

                // OT-SES-945 / N16: a control-stream frame is next after the frame on the wire, ahead of queued
                // operation data.
                await _write.WaitAsync(lockToken, priority: stream.Id == 0).ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                throw new OperationCanceledException("The WebSocket is closed.", ex);
            }

            try
            {
                ulong streamId;
                lock (_gate)
                {
                    // A session that is closing owes nothing for a frame that has not started (OT-SES-241, OT-SES-942): its close
                    // frame is the next frame on the wire after the one being written. Claiming _frameOnWire under _gate only when
                    // _closeCode is null orders this frame against DisposeAsync and OnSilenceAsync, which claim _closeCode and
                    // read _frameOnWire under the same lock.
                    if (_closeCode is not null)
                    {
                        throw new OperationCanceledException("The session is closing.");
                    }

                    // A RESET of this stream went out while the write waited for the lock: nothing follows it on the id
                    // (OT-SES-920), or the peer, which has forgotten the id, would close the session (OT-SES-910).
                    if (stream.ResetSent && !isReset)
                    {
                        throw new OperationCanceledException(
                            "The stream write ended with a RESET."
                        );
                    }

                    // A terminal frame of this stream started ahead of the RESET and the peer's direction already
                    // ended: the stream is over, so no RESET may follow (OT-SES-342, OT-SES-920).
                    if (
                        isReset
                        && stream.Id is not null and not 0
                        && stream.LocalTerminalEnded
                        && stream.PeerEnded
                    )
                    {
                        return;
                    }

                    if (stream.Id is null)
                    {
                        streamId = _nextOutgoing++;
                        stream.Assign(streamId);
                        _streams[streamId] = stream;
                    }
                    else
                    {
                        streamId = stream.Id.Value;
                    }

                    _frameOnWire = true;
                }

                // The stuck-frame policy is local to this write (OT-SES-943 / OT-SES-221 / OT-SES-222).
                ArmFrameBound(suppressStuckBound, stuckFrameBound, stuckCloseCode);
                try
                {
                    await SendOnWireAsync(stream, streamId, frame).ConfigureAwait(false);
                }
                finally
                {
                    DisarmFrameBound();
                }
            }
            catch (WebSocketException ex)
            {
                throw new OperationCanceledException(
                    "The WebSocket write ended with the peer.",
                    ex
                );
            }
            catch (ObjectDisposedException ex)
            {
                throw new OperationCanceledException("The WebSocket is closed.", ex);
            }
            finally
            {
                _write.Release();
            }
        }
        finally
        {
            linked?.Dispose();
            timeout?.Dispose();
            if (held)
            {
                _limits.Budget.Release(extra);
            }
        }
    }

    private bool TryBeginFrameOnWire()
    {
        lock (_gate)
        {
            if (_closeCode is not null)
            {
                return false;
            }

            _frameOnWire = true;
            return true;
        }
    }

    private ITimer CreateFrameBoundTimer(TimeProvider clock, long frame, TimeSpan bound) =>
        clock.CreateTimer(
            static state =>
            {
                var (duplex, id) = ((WebSocketDuplex, long))state!;
                duplex.OnStuckFrameBound(id);
            },
            (this, frame),
            bound,
            Timeout.InfiniteTimeSpan
        );

    /// <summary>
    /// Arms the session's bound on the frame whose write starts now (OT-SES-943). The write lock holds one frame at a
    /// time, so one timer per session is enough. The default bound is the 30 s ceiling of a started frame (OT-SES-510,
    /// section 12 / post-auth OT-SES-945). A refusing <c>PROBLEM</c> 401 passes 5 s via
    /// <see cref="WriteControlAsync"/> (OT-SES-221). Counted on the session clock from the start of the write. Policy
    /// arguments are strictly for this call: early exit before this method leaves no residual state for a later frame.
    /// </summary>
    private void ArmFrameBound(
        bool suppressStuckBound = false,
        TimeSpan? stuckFrameBound = null,
        SessionCloseCode stuckCloseCode = SessionCloseCode.Overloaded
    )
    {
        var clock = _limits.Deadlines ?? _limits.Clock;
        lock (_stuckGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _stuckFrameBound is not null)
            {
                return;
            }

            if (suppressStuckBound)
            {
                return;
            }

            var bound = stuckFrameBound ?? TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds);
            _armedStuckClose = stuckFrameBound is null
                ? SessionCloseCode.Overloaded
                : stuckCloseCode;

            // The callback carries the frame it was armed for: a timer that fires as that frame completes
            // (ITimer.Dispose does not stop a callback already dispatched) finds it disarmed (OpenTransport.NET-archive#147).
            var armed = ++_stuckFrame;
            _stuckFrameBound = CreateFrameBoundTimer(clock, armed, bound);
        }
    }

    /// <summary>Re-arms a fresh 30 s bound for a deferred RESET written immediately after a completed frame (OT-SES-943).</summary>
    private void RearmFrameBound()
    {
        var clock = _limits.Deadlines ?? _limits.Clock;
        ITimer? previous;
        lock (_stuckGate)
        {
            previous = _stuckFrameBound;
            if (Volatile.Read(ref _disposed) != 0)
            {
                _stuckFrameBound = null;
                _stuckFrame++;
            }
            else
            {
                _armedStuckClose = SessionCloseCode.Overloaded;
                var armed = ++_stuckFrame;
                _stuckFrameBound = CreateFrameBoundTimer(
                    clock,
                    armed,
                    TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
                );
            }
        }

        previous?.Dispose();
    }

    private Task? _stuckFail;

    private void OnStuckFrameBound(long frame)
    {
        SessionCloseCode close;
        lock (_stuckGate)
        {
            if (_stuckFrameBound is null || frame != _stuckFrame)
            {
                return;
            }

            close = _armedStuckClose;
            _stuckFail = FailStuckWriteAsync(close);
        }
    }

    private void DisarmFrameBound()
    {
        ITimer? timer;
        lock (_stuckGate)
        {
            timer = _stuckFrameBound;
            _stuckFrameBound = null;
            _stuckFrame++;
        }

        timer?.Dispose();
        var closeSilent = false;
        lock (_gate)
        {
            _frameOnWire = false;
            if (_silencePending)
            {
                _silencePending = false;
                if (_closeCode is null)
                {
                    _closeCode = SessionCloseCode.GoingAway;
                    _delivers = true;
                    closeSilent = true;
                }
            }
        }

        // The silence timer passed while this frame was on the wire: _closeCode is already claimed under _gate before
        // _write is released, so no queued frame can start ahead of the empty close frame (OT-SES-943, OT-SES-940).
        if (closeSilent)
        {
            _ = FinishSilentCloseAsync();
        }
    }

    /// <summary>
    /// The bound passed with the frame still on the wire: the peer stopped taking frames. The session closes
    /// overloaded and the transport is aborted on purpose (OpenTransport-archive#74). The code is claimed first, so
    /// the receive loop that sees the abort reads the session as closed with it; the close frame never
    /// reaches the peer, which sees the connection end. It runs on a task, like the silence close, so it never
    /// blocks or faults on the timer thread, and <see cref="DisposeAsync"/> joins it before tearing down the wire.
    /// </summary>
    private Task FailStuckWriteAsync(SessionCloseCode close) =>
        Task.Run(() =>
        {
            ClaimClose(close, delivers: false);
            AbortWire();
            CompleteClosed();
        });

    private void ClaimClose(SessionCloseCode code, bool delivers)
    {
        lock (_gate)
        {
            if (_closeCode is null)
            {
                _closeCode = code;
                _delivers = delivers;
            }
        }
    }

    /// <summary>
    /// Writes one frame while the write lock is held. A RESET of this stream asked for meanwhile is written
    /// right after it, under the same hold, so it ends the stream at the frame boundary (OT-SES-920), unless the
    /// session is closing or its silence timer passed while the first frame was on the wire (OT-SES-942, OT-SES-943).
    /// </summary>
    private async ValueTask SendOnWireAsync(
        WebSocketMuxStream stream,
        ulong streamId,
        ReadOnlyMemory<byte> frame
    )
    {
        var deferred = (Code: (StreamResetCode?)null, Charge: 0);
        var written = false;
        var terminal = streamId != 0 && WebSocketMuxStream.IsTerminal(frame.Span);
        if (stream.BeginWrite(terminal))
        {
            Forget(stream);
        }
        try
        {
            if (HoldFrameWrite is { } hold)
            {
                await hold().ConfigureAwait(false);
            }

            await _socket
                .SendAsync(
                    Encode(streamId, frame.Span),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            written = true;
        }
        finally
        {
            deferred = stream.EndWrite();
            if (!written && deferred.Charge > 0)
            {
                // The frame did not finish: the RESET asked for meanwhile is not written here, and what it was charged goes back.
                _limits.Budget.Release(deferred.Charge);
            }
        }

        if (deferred.Code is { } code)
        {
            // The RESET was charged, at its payload plus 64 bytes, when it was asked for (OT-SES-930).
            try
            {
                bool send;
                lock (_gate)
                {
                    send = _closeCode is null && !_silencePending;
                }

                if (send)
                {
                    RearmFrameBound();
                    await _socket
                        .SendAsync(
                            Encode(streamId, FrameBytes.Encode(SessionFrame.Reset(code))),
                            WebSocketMessageType.Binary,
                            endOfMessage: true,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _limits.Budget.Release(deferred.Charge);
            }
        }
    }

    internal async ValueTask ResetStreamAsync(
        WebSocketMuxStream stream,
        StreamResetCode code,
        bool bound,
        CancellationToken cancellationToken
    )
    {
        if (stream.Id == 0)
        {
            // OT-SES-202: the control stream is never reset alone; a fault on it closes the session (OpenTransport.NET-archive#112).
            throw new InvalidOperationException(
                "The control stream is never reset alone (OT-SES-202); close the session instead."
            );
        }

        if (stream.Id is null)
        {
            stream.Abandon();
            return;
        }

        // A session that is closing owes no RESET (OT-SES-241).
        if (CloseCode is not null)
        {
            return;
        }

        // A stream that sent its RESET already, or whose two directions ended, is over: no RESET is owed, and its id may be
        // forgotten (OT-SES-910, OT-SES-920). A RESET that is on its way, such as the answer to one that crossed ours, is the
        // only one: it is claimed once.
        if (
            stream.ResetSent
            || (stream.LocalSendEnded && stream.PeerEnded)
            || !stream.TryClaimReset()
        )
        {
            return;
        }

        // OT-SES-923: a RESET sent while the peer's direction is open waits for an answer and holds the id until it comes.
        // The RESET that would make the 1,025th is not sent: the session closes overloaded instead. A RESET that answers,
        // and one sent after the peer's terminal frame, wait for nothing and hold no id.
        if (!stream.PeerEnded && !TryHoldResetId(stream))
        {
            await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        // A frame to send counts its payload plus 64 bytes, the RESET too (OT-SES-930).
        var frame = FrameBytes.Encode(SessionFrame.Reset(code));
        var resetCharge = SessionLimits.HeldFrameCharge(frame);
        if (!_limits.Budget.TryHold(resetCharge))
        {
            await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        // A frame of this stream is on the wire: its writer sends the RESET after it (OT-SES-920), unless the frame
        // on the wire is already this side's terminal frame and the peer's direction ended (OT-SES-342).
        var defer = stream.TryDeferReset(code, resetCharge);
        if (defer == DeferResetResult.Suppressed)
        {
            _limits.Budget.Release(resetCharge);
            Forget(stream);
            return;
        }

        if (defer == DeferResetResult.Deferred)
        {
            stream.ResetSentFinished();
            return;
        }

        stream.MarkResetSent();
        stream.ResetSentFinished();

        // The RESET of a stream claimed for it goes out after the frame on the wire (OT-SES-920) whatever the caller's token
        // does: the token only ends the caller's wait for it (the deadline of OT-SES-944, the cancel of a call), and the
        // RESET goes on without the caller.
        var sending = SendResetAsync(stream, frame, resetCharge, bound);
        if (cancellationToken.CanBeCanceled)
        {
            await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await sending.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the RESET of a claimed stream. The write holds nothing more than the charge the caller made, which goes back
    /// when the write ends. A session that is closing owes the RESET nothing (OT-SES-241), and a close that waited behind
    /// the frame on the wire is not to be aborted for it. Only a wait for the writer that ran out (a bounded reset) ends the
    /// transport, and the session closes overloaded.
    /// </summary>
    private async Task SendResetAsync(
        WebSocketMuxStream stream,
        ReadOnlyMemory<byte> frame,
        int resetCharge,
        bool bound
    )
    {
        try
        {
            await SendFrameAsync(stream, frame, resetCharge, bound, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (CloseCode is not null || Volatile.Read(ref _disposed) != 0)
        {
            // The session is closing or disposed: its close frame goes out after the frame on the wire (OT-SES-942),
            // and this RESET is owed to nobody.
        }
        catch (OperationCanceledException ex)
            when (ex.InnerException is WebSocketException or ObjectDisposedException)
        {
            // Abrupt peer disconnect during the write (not a 30 s bound expiration): claim the mapped close
            // code before aborting so concurrent observers see it (never Overloaded).
            var mapped = MapSocketClose();
            ClaimClose(mapped, delivers: mapped != SessionCloseCode.ProtocolViolation);
            AbortWire();
            CompleteClosed();
        }
        catch (OperationCanceledException) when (bound)
        {
            ClaimClose(SessionCloseCode.Overloaded, delivers: false);
            AbortWire();
            CompleteClosed();
        }
        finally
        {
            _limits.Budget.Release(resetCharge);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReceiveStart);
        Volatile.Write(ref _receiveBufferBytes, buffer.Length);
        var count = 0;
        var scratchHeld = 0;

        // True while the rest of a message whose header declares a frame over its limit is read and dropped: the header
        // was handed to its stream (OT-WIRE-602), and the 30 s of a started frame still bound the wait.
        var discarding = false;
        long discarded = 0;
        StartedFrame? frameDeadline = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (buffer.Length - count == 0)
                {
                    if (count > SessionLimits.FrameCeiling + 8)
                    {
                        await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                    }

                    var grown = ArrayPool<byte>.Shared.Rent(
                        Math.Min(
                            Math.Max(buffer.Length * 2, count + ReceiveStart),
                            SessionLimits.FrameCeiling + 16
                        )
                    );
                    Buffer.BlockCopy(buffer, 0, grown, 0, count);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                    Volatile.Write(ref _receiveBufferBytes, buffer.Length);
                }

                ValueWebSocketReceiveResult result;
                try
                {
                    result = await ReceiveOnceAsync(
                            buffer.AsMemory(count, buffer.Length - count),
                            frameDeadline,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    // Also a message that has not arrived whole 30 s after its first byte: it ends the connection by OT-SES-940,
                    // whatever pings came meanwhile, with a close frame that carries no code, the session going-away.
                    await CloseSilentAsync().ConfigureAwait(false);
                    return;
                }
                catch (WebSocketException)
                {
                    ObservePeerClose(MapSocketClose());
                    ReceiveEnded();
                    return;
                }
                catch (ObjectDisposedException)
                {
                    ObservePeerClose(SessionCloseCode.GoingAway);
                    ReceiveEnded();
                    return;
                }
                catch (IOException)
                {
                    ObservePeerClose(SessionCloseCode.GoingAway);
                    ReceiveEnded();
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var ack = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    lock (_gate)
                    {
                        _peerCloseAck = ack;
                    }

                    // A close frame of this side that is already going out is what the peer answers, so the peer has it
                    // and the connection ends now. Otherwise the answer written here is still on its way, and ending the
                    // connection would drop it: it ends at the bound, armed before the peer can read the answer.
                    var answered = Volatile.Read(ref _closeFrameSent);
                    if (!answered)
                    {
                        AwaitPeerAnswer();
                    }

                    try
                    {
                        ObservePeerClose(MapSocketClose());
                        await AcknowledgeCloseAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        ack.TrySetResult();
                        if (answered || !_server)
                        {
                            EndConnection();
                        }
                        else
                        {
                            AwaitPeerEnd();
                        }
                    }

                    return;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                if (discarding)
                {
                    // The bytes after the header, which its stream has been handed, are read into the buffer and dropped:
                    // not kept and not charged to the session budget. The message still ends by the bound a buffered
                    // message has (the frame ceiling) and by the 30 s of a started frame.
                    discarded += result.Count;
                    if (discarded > SessionLimits.FrameCeiling + 8)
                    {
                        await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (result.EndOfMessage)
                    {
                        Disarm(ref frameDeadline);
                        discarding = false;
                        discarded = 0;
                    }

                    continue;
                }
                else
                {
                    var next = count + result.Count;
                    if (next > SessionLimits.FrameCeiling + 8)
                    {
                        await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                    }

                    // A message being read counts its payload plus 64 bytes from its first byte (OT-SES-930); its stream
                    // id, type byte and length are inside the 64.
                    var target = next > 0 ? PartialMessageCharge(buffer.AsSpan(0, next)) : 0;
                    if (target > scratchHeld && !_limits.Budget.TryHold(target - scratchHeld))
                    {
                        await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                    }

                    scratchHeld = Math.Max(scratchHeld, target);
                    if (count == 0 && !result.EndOfMessage)
                    {
                        frameDeadline ??= ArmStartedFrameDeadline();
                    }

                    count = next;

                    // A header that declares a MESSAGE or an OPEN over its limit is refused from the header, as soon
                    // as it is read, whether or not the message ends in this read: its stream is handed the header
                    // now, and the rest of the message is not buffered, however long it is (OT-WIRE-602, OT-SES-950).
                    // A stream the header cannot belong to closes the session at once.
                    if (IsOversizedHeader(buffer.AsSpan(0, count), out var headerEnd))
                    {
                        if (!result.EndOfMessage)
                        {
                            var header = buffer.AsMemory(0, headerEnd);
                            discarded = count;
                            count = 0;
                            _limits.Budget.Release(scratchHeld);
                            scratchHeld = 0;
                            discarding = true;
                            if (!await HandleMessageAsync(header).ConfigureAwait(false))
                            {
                                return;
                            }

                            continue;
                        }

                        // The message ends in this read: its header is the whole message handed on, and the bytes
                        // read after it are dropped.
                        count = headerEnd;
                    }
                    else if (!result.EndOfMessage)
                    {
                        continue;
                    }
                }

                Disarm(ref frameDeadline);
                if (scratchHeld > 0)
                {
                    _limits.Budget.Release(scratchHeld);
                    scratchHeld = 0;
                }

                var message = buffer.AsMemory(0, count);
                count = 0;
                if (!await HandleMessageAsync(message).ConfigureAwait(false))
                {
                    return;
                }

                // The message is handled (every queue keeps a copy): a buffer grown for a large message goes
                // back to the pool, so an array of up to the frame ceiling, which the session budget charges only
                // while its bytes are a message, is not kept for the life of the session (OpenTransport.NET-archive#105).
                if (buffer.Length > ReceiveStart)
                {
                    var small = ArrayPool<byte>.Shared.Rent(ReceiveStart);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = small;
                    Volatile.Write(ref _receiveBufferBytes, buffer.Length);
                }
            }
        }
        finally
        {
            Disarm(ref frameDeadline);
            if (scratchHeld > 0)
            {
                _limits.Budget.Release(scratchHeld);
            }

            ArrayPool<byte>.Shared.Return(buffer);
            EndStreams();
            _operations.Complete();
        }
    }

    /// <summary>
    /// What the bytes of a message read so far count against the session budget (OT-SES-930): the payload bytes read, plus
    /// 64. The stream id, the type byte and the length are not counted, as they are not for the frame once it is queued.
    /// Until the header is read, only the 64 bytes are held. A stream id that is not a whole varint in its shortest form
    /// ends the message in a refusal, and its bytes count as they come.
    /// </summary>
    private static int PartialMessageCharge(ReadOnlySpan<byte> message)
    {
        var offset = 0;
        var reason = SessionVarint.TryRead(message, ref offset, out _);
        return reason switch
        {
            FrameReason.None => SessionLimits.HeldFrameCharge(message[offset..]),
            FrameReason.UnderRead => SessionLimits.HeldFrameOverhead,
            _ => SessionLimits.HeldFrameOverhead + message.Length,
        };
    }

    /// <summary>
    /// Whether <paramref name="received"/> holds the whole header (stream id, type byte and length) of a <c>MESSAGE</c> or
    /// <c>OPEN</c> that declares a payload over its limit. False when the header is not complete (yet), and for any other
    /// frame, which a stream does not get to see (its refusal closes the session).
    /// </summary>
    private bool IsOversizedHeader(ReadOnlySpan<byte> received, out int headerEnd)
    {
        if (
            !TryParseHeader(
                received,
                out var streamId,
                out _,
                out var type,
                out var length,
                out headerEnd
            )
        )
        {
            return false;
        }

        var limit = SessionLimits.PayloadLimit(type, MessageLimitOf(streamId));
        return length > (ulong)limit || length > (ulong)SessionLimits.FrameCeiling;
    }

    /// <summary>
    /// The message limit of a stream: a file operation's limit once its <c>OPEN</c> has been read (OT-SES-950),
    /// otherwise <see cref="SessionLimits.MessagePayload"/>, which is also the limit of a stream the duplex does not
    /// hold.
    /// </summary>
    private int MessageLimitOf(ulong streamId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(streamId, out var stream)
                ? stream.MessageLimit
                : SessionLimits.MessagePayload;
        }
    }

    /// <summary>
    /// Reads the header of a <c>MESSAGE</c> or an <c>OPEN</c> of a stream (not the control stream): the stream id, then
    /// the type byte and the length. <paramref name="typeStart"/> is where the type byte is and
    /// <paramref name="headerEnd"/> the end of the length. False when the header is not complete, and for any other
    /// frame.
    /// </summary>
    private static bool TryParseHeader(
        ReadOnlySpan<byte> message,
        out ulong streamId,
        out int typeStart,
        out FrameType type,
        out ulong length,
        out int headerEnd
    )
    {
        type = default;
        length = 0;
        headerEnd = 0;
        typeStart = 0;
        var offset = 0;
        if (
            SessionVarint.TryRead(message, ref offset, out streamId) != FrameReason.None
            || streamId == 0
            || offset >= message.Length
        )
        {
            return false;
        }

        typeStart = offset;
        var typeByte = message[offset];
        if (
            typeByte != (byte)FrameType.Message
            && typeByte != (byte)FrameType.Open
            && typeByte != (byte)FrameType.Problem
            && typeByte != (byte)FrameType.Push
            && typeByte != (byte)FrameType.Data
        )
        {
            return false;
        }

        offset++;
        if (SessionVarint.TryRead(message, ref offset, out length) != FrameReason.None)
        {
            return false;
        }

        type = (FrameType)typeByte;
        headerEnd = offset;
        return true;
    }

    private async ValueTask<ValueWebSocketReceiveResult> ReceiveOnceAsync(
        Memory<byte> buffer,
        StartedFrame? frameDeadline,
        CancellationToken cancellationToken
    )
    {
        if (frameDeadline is null)
        {
            return await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            frameDeadline.Token
        );
        return await _socket.ReceiveAsync(buffer, linked.Token).ConfigureAwait(false);
    }

    private StartedFrame ArmStartedFrameDeadline() => new(this, _limits.Deadlines ?? _limits.Clock);

    private static void Disarm(ref StartedFrame? frameDeadline)
    {
        frameDeadline?.Dispose();
        frameDeadline = null;
    }

    /// <summary>
    /// A message that has not arrived whole 30 s after its first byte ends the connection by OT-SES-940, whatever pings
    /// came meanwhile: the close frame without a code goes first, with the session going-away, and then the receive that
    /// waits for the rest of the message is released. Cancelling that receive first would abort the socket, and no close
    /// frame could follow. When another close holds the code already, its close frame is the one that goes and the receive
    /// is left to it.
    /// </summary>
    private async Task EndForStartedFrameAsync(StartedFrame frame)
    {
        if (!frame.TryFire())
        {
            return;
        }

        if (await CloseSilentAsync().ConfigureAwait(false))
        {
            frame.Release();
        }
    }

    /// <summary>The 30 s of the message the receive loop is reading, from its first byte (OT-SES-510, OT-SES-940).</summary>
    private sealed class StartedFrame : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _release = new();
        private readonly ITimer _timer;
        private bool _over;

        internal StartedFrame(WebSocketDuplex duplex, TimeProvider clock) =>
            _timer = clock.CreateTimer(
                static state =>
                {
                    var (owner, frame) = ((WebSocketDuplex, StartedFrame))state!;
                    _ = owner.EndForStartedFrameAsync(frame);
                },
                (duplex, this),
                TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds),
                Timeout.InfiniteTimeSpan
            );

        internal CancellationToken Token => _release.Token;

        /// <summary>False when the message arrived whole meanwhile: a timer callback that was already running does nothing.</summary>
        internal bool TryFire()
        {
            lock (_sync)
            {
                return !_over;
            }
        }

        internal void Release()
        {
            lock (_sync)
            {
                if (_over)
                {
                    return;
                }

                try
                {
                    _release.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Cancelling ReceiveAsync aborted a socket whose HttpContext is already gone.
                }
                catch (AggregateException)
                {
                    // Same abort, wrapped by Cancel.
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _over = true;
            }

            _timer.Dispose();
            _release.Dispose();
        }
    }

    private void ResetSilence() =>
        _silence.Change(
            TimeSpan.FromSeconds(SessionLimits.WebSocketSilenceSeconds),
            Timeout.InfiniteTimeSpan
        );

    /// <summary>
    /// The silence timer passed (OT-SES-940). It keeps counting while a frame is on the wire: the connection ends when the
    /// frame has been taken, or at the 30 s of the frame (OT-SES-943), whichever comes first.
    /// </summary>
    private Task OnSilenceAsync()
    {
        lock (_gate)
        {
            if (_closeCode is not null)
            {
                return Task.CompletedTask;
            }

            if (_frameOnWire)
            {
                _silencePending = true;
                return Task.CompletedTask;
            }

            _closeCode = SessionCloseCode.GoingAway;
            _delivers = true;
        }

        return FinishSilentCloseAsync();
    }

    private async Task FinishSilentCloseAsync()
    {
        await SendCloseAsync(WebSocketCloseStatus.Empty, string.Empty, CancellationToken.None)
            .ConfigureAwait(false);
        CompleteClosed();
    }

    /// <summary>
    /// OT-SES-264: the close frame carries no status code, as for a silent peer (OT-SES-940): the code is recorded
    /// <c>going-away</c> before this returns, and the streams end.
    /// </summary>
    public void LoseConnection() => _ = CloseSilentAsync().AsTask();

    /// <summary>
    /// Sends the keep-alive ping (OT-SES-940). It takes the write lock so that it checks the close
    /// code and writes under one hold: a close sent after the check waits for the ping, and no ping
    /// follows our own close frame. One ping waits for the lock at a time. The write carries the
    /// 30 s bound of OT-SES-943 via <see cref="ArmFrameBound"/>: a ping the peer does not take in
    /// that time means the peer stopped reading while it keeps the silence timer fed, and the bound
    /// ends the session through <see cref="FailStuckWriteAsync"/> (claiming <c>overloaded</c> before
    /// aborting the wire and completing the close without waiting for the write to return, so a
    /// transport that ignores cancellation or a concurrent dispose never leaves the close incomplete).
    /// </summary>
    private async Task PingAsync()
    {
        if (Interlocked.Exchange(ref _pinging, 1) != 0)
        {
            return;
        }

        try
        {
            await _write.WaitAsync(_run.Token).ConfigureAwait(false);
            try
            {
                if (!TryBeginFrameOnWire())
                {
                    // No ping follows a close (OpenTransport.NET-archive#156): the timer stops at the first tick after it.
                    _ping?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    // The ping is a frame like any other: the 30 s of OT-SES-943 count from the start of its write on the session
                    // clock, and a peer that keeps the silence timer fed and does not take it ends the session overloaded.
                    ArmFrameBound();
                    try
                    {
                        await _wire.WritePingAsync(_run.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        DisarmFrameBound();
                    }
                }
            }
            finally
            {
                _write.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // The bound already ended the session, or the session is closing and the receive
            // loop reports the end.
        }
        catch (IOException)
        {
            // The connection ended under the ping; the receive loop reports the end.
        }
        catch (ObjectDisposedException)
        {
            // The session was disposed while the ping waited.
        }
        finally
        {
            Volatile.Write(ref _pinging, 0);
        }
    }

    private async ValueTask<bool> HandleMessageAsync(ReadOnlyMemory<byte> message)
    {
        var limit = TryParseHeader(message.Span, out var headerStreamId, out _, out _, out _, out _)
            ? MessageLimitOf(headerStreamId)
            : SessionLimits.MessagePayload;
        var reason = WebsocketMessage.TryRead(message.Span, limit, out var streamId, out var frame);
        ReadOnlyMemory<byte> encoded;
        FrameType type;
        var wellFramed = true;
        if (
            reason == FrameReason.FrameTooLarge
            && TryReadOversizedHeader(
                message.Span,
                out var oversizedStreamId,
                out var header,
                out type
            )
        )
        {
            // OT-SES-340, OT-SES-342: the message holds the whole header of one frame, so an oversized MESSAGE, OPEN,
            // PROBLEM, or PUSH is refused on its stream from its length, never by closing the session. The stream gets
            // the header alone, as a WebTransport stream does, and its reader refuses it from the length (OT-WIRE-602).
            streamId = oversizedStreamId;
            encoded = header;
            wellFramed = false;
        }
        else if (
            reason != FrameReason.None
            && TryReadMalformedOperationFrame(
                message.Span,
                reason,
                out var malformedStreamId,
                out var malformed,
                out type
            )
        )
        {
            // OT-SES-106, OT-SES-342: the WebSocket message carries one complete frame (no OT-SES-900 truncation or
            // trailing bytes) with a shortest non-zero stream id, failing a frame-level check (such as END with a
            // payload or an unknown frame or non-shortest frame length). Route it to its stream without marking the
            // peer's direction ended so the reader resets the stream.
            streamId = malformedStreamId;
            encoded = malformed;
            wellFramed = false;
        }
        else if (reason != FrameReason.None || frame is null)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }
        else
        {
            encoded = FrameBytes.Encode(frame);
            type = frame.Type;
        }

        if (streamId == 0)
        {
            if (type == FrameType.Reset)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return false;
            }

            return await _control
                .EnqueueAsync(encoded, isReset: false, resetCode: null)
                .ConfigureAwait(false);
        }

        // OT-SES-930: a RESET of the peer takes its stream out of the accept queue at once, with what it holds, whether it is
        // the peer's own or the answer to one of ours. The session never sees that stream.
        if (wellFramed && type == FrameType.Reset)
        {
            _operations.Remove(streamId)?.DropUnread();
        }

        // OT-SES-920, OT-SES-923: the frames of an id whose RESET waits for an answer are discarded until the answer or the
        // peer's terminal frame; the session keeps the number alone.
        // One look at both tables: an id is added to the first before its stream leaves the second, so a frame always
        // finds it in one of them.
        WeakReference<WebSocketMuxStream>? waiting;
        WebSocketMuxStream? existing = null;
        var answered = wellFramed && type is FrameType.Reset or FrameType.End or FrameType.Problem;
        lock (_gate)
        {
            if (_awaitingResets.TryGetValue(streamId, out waiting))
            {
                if (answered)
                {
                    _awaitingResets.Remove(streamId);
                }
            }
            else
            {
                _streams.TryGetValue(streamId, out existing);
            }
        }

        if (waiting is not null)
        {
            if (answered && waiting.TryGetTarget(out var asked))
            {
                asked.TakeResetAnswer(
                    type == FrameType.Reset
                        ? StreamResetCodeExtensions.FromByte(frame?.ResetCode ?? 0)
                        : StreamResetCode.Cancel
                );
            }

            return true;
        }

        if (existing is not null)
        {
            var reset = wellFramed && type == FrameType.Reset;
            var resetCode = reset
                ? StreamResetCodeExtensions.FromByte(frame?.ResetCode ?? 0)
                : (StreamResetCode?)null;
            // Over is read before the wait for an answer: our RESET sets the first and then the second, so a stream that
            // is awaiting its answer is never read as over and not awaiting.
            var over = existing.IsOver;
            if (existing.AwaitingResetAnswer)
            {
                // OT-SES-920: discard this id until the RESET answer or the peer's terminal.
                if (reset)
                {
                    existing.TakeResetAnswer(resetCode!.Value);
                    return true;
                }

                return await existing
                    .EnqueueAsync(encoded, isReset: false, resetCode: null, wellFramed)
                    .ConfigureAwait(false);
            }

            if (over && !reset)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return false;
            }

            if (reset)
            {
                // The call learns of the reset first, so it stops while the answer waits for a frame of
                // another stream on the wire (OpenTransport.NET-archive#142); a stopping call writes nothing, so no second RESET.
                var kept = await existing
                    .EnqueueAsync(encoded, isReset: true, resetCode, wellFramed: true)
                    .ConfigureAwait(false);
                await AnswerResetAsync(existing).ConfigureAwait(false);

                // The peer's RESET ended the stream and the answer is sent (or none is owed): no frame of this id comes.
                Forget(existing);
                return kept;
            }

            return await existing
                .EnqueueAsync(encoded, isReset: false, resetCode: null, wellFramed)
                .ConfigureAwait(false);
        }

        if (wellFramed && type == FrameType.Reset && IsOverId(streamId))
        {
            // OT-SES-910, OT-SES-920: a RESET that crosses the end of a stream that is over and forgotten changes nothing:
            // the stream's own direction ended, so there is no answer to send either.
            return true;
        }

        if (!_server)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }

        if (
            streamId != _nextIncoming
            || type != FrameType.Open
            || (!wellFramed && reason != FrameReason.FrameTooLarge)
        )
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }

        _nextIncoming++;
        var opened = new WebSocketMuxStream(this, streamId);
        if (wellFramed && frame is not null)
        {
            // OT-SES-950: the OPEN sets the limit of the stream's MESSAGE frames before the receive loop reads
            // any byte after it.
            opened.MessageLimit =
                _operationMessageLimit?.Invoke(frame.Payload) ?? SessionLimits.MessagePayload;
        }

        lock (_gate)
        {
            _streams[streamId] = opened;
        }

        if (
            !await opened
                .EnqueueAsync(encoded, isReset: false, resetCode: null, wellFramed)
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        // The receive loop must not wait for the application to accept (OT-SES-930). A full queue,
        // like any other buffer that exceeds its cap, closes the session. After a dispose the close
        // is already set and this call does nothing.
        if (!_operations.TryAdd(streamId, opened))
        {
            await _limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// The stream id and the header (type byte and length) of a <c>MESSAGE</c> or <c>OPEN</c> that
    /// <see cref="WebsocketMessage.TryRead"/> refused as too large. False for any other frame, which a stream does not
    /// get to see: its refusal closes the session.
    /// </summary>
    private static bool TryReadOversizedHeader(
        ReadOnlySpan<byte> message,
        out ulong streamId,
        out ReadOnlyMemory<byte> header,
        out FrameType type
    )
    {
        header = default;
        if (
            !TryParseHeader(
                message,
                out streamId,
                out var typeStart,
                out type,
                out _,
                out var headerEnd
            )
        )
        {
            return false;
        }

        header = message[typeStart..headerEnd].ToArray();
        return true;
    }

    /// <summary>
    /// Extracts a single, un-truncated, non-control frame whose message boundary satisfies OT-SES-900 (shortest
    /// stream id, declared length matching the exact remaining bytes, no trailing bytes) when the frame itself failed
    /// a stream-scoped OT-SES-106 check (<c>frame-length</c>, <c>unknown-frame</c>, or non-shortest frame length).
    /// </summary>
    private static bool TryReadMalformedOperationFrame(
        ReadOnlySpan<byte> message,
        FrameReason reason,
        out ulong streamId,
        out ReadOnlyMemory<byte> raw,
        out FrameType type
    )
    {
        raw = default;
        type = default;
        streamId = 0;
        if (
            reason
            is not (FrameReason.FrameLength or FrameReason.UnknownFrame or FrameReason.NonShortest)
        )
        {
            return false;
        }

        var offset = 0;
        if (
            SessionVarint.TryRead(message, ref offset, out streamId) != FrameReason.None
            || streamId == 0
            || offset >= message.Length
        )
        {
            return false;
        }

        var typeStart = offset;
        var typeByte = message[offset++];
        ulong length;
        if (reason == FrameReason.NonShortest)
        {
            if (!TryReadRawVarint(message, ref offset, out length))
            {
                return false;
            }
        }
        else
        {
            if (SessionVarint.TryRead(message, ref offset, out length) != FrameReason.None)
            {
                return false;
            }

            if (
                reason == FrameReason.FrameLength
                && typeByte
                    is not ((byte)FrameType.End or (byte)FrameType.Drain or (byte)FrameType.Reset)
            )
            {
                return false;
            }
        }

        if (
            length > (ulong)SessionLimits.FrameCeiling
            || (ulong)(message.Length - offset) != length
        )
        {
            return false;
        }

        type = (FrameType)typeByte;
        raw = message[typeStart..].ToArray();
        return true;
    }

    private static bool TryReadRawVarint(ReadOnlySpan<byte> input, ref int offset, out ulong value)
    {
        value = 0;
        if (offset >= input.Length)
        {
            return false;
        }

        var first = input[offset];
        var width = 1 << (first >> 6);
        if (input.Length - offset < width)
        {
            return false;
        }

        value = (ulong)(first & 0x3F);
        for (var i = 1; i < width; i++)
        {
            value = (value << 8) | input[offset + i];
        }

        offset += width;
        return true;
    }

    /// <summary>
    /// Forgets a stream that is over (OT-SES-910, OT-SES-920): both directions ended, or its RESET was answered, or the
    /// peer's RESET was answered. Ids are dense and never used again, so an id below the next one that is no longer
    /// here is an id that is over; the session keeps no record per ended stream. The stream object stays with whoever
    /// still holds it.
    /// </summary>
    internal void Forget(WebSocketMuxStream stream)
    {
        if (stream.Id is not { } id || id == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_streams.TryGetValue(id, out var current) && ReferenceEquals(current, stream))
            {
                _streams.Remove(id);
            }

            if (stream.ReleaseResetId())
            {
                _awaitingResets.Remove(id);
            }
        }
    }

    /// <summary>
    /// The RESET of a stream that holds an id is decided and its buffers are gone: the session routes the stream no more and
    /// keeps the number alone, until the answer or the peer's terminal frame (OT-SES-923).
    /// </summary>
    internal void ReleaseStreamKeepingNumber(WebSocketMuxStream stream)
    {
        if (stream.Id is not { } id || id == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_streams.TryGetValue(id, out var current) && ReferenceEquals(current, stream))
            {
                _streams.Remove(id);
            }
        }
    }

    /// <summary>
    /// Counts the id of a stream whose RESET waits for an answer (OT-SES-923). False when the count is at its limit of
    /// 1,024: the caller sends no RESET and closes the session.
    /// </summary>
    private bool TryHoldResetId(WebSocketMuxStream stream)
    {
        lock (_gate)
        {
            if (_awaitingResets.Count >= SessionLimits.ResetIdsAwaitingAnswer)
            {
                return false;
            }

            stream.MarkResetIdHeld();
            _awaitingResets.Add(stream.Id!.Value, new WeakReference<WebSocketMuxStream>(stream));
            return true;
        }
    }

    /// <summary>The frame on the wire and the writers that wait behind it. Tests order a close behind a writer with it.</summary>
    internal int WriteUsers => _write.Users;

    /// <summary>The ids of the streams whose RESET has not been answered. Tests count them.</summary>
    internal int AwaitingResetIds
    {
        get
        {
            lock (_gate)
            {
                return _awaitingResets.Count;
            }
        }
    }

    /// <summary>The streams the session still routes frames to, without the control stream. Tests count them.</summary>
    internal int RoutedStreams
    {
        get
        {
            lock (_gate)
            {
                return _streams.Count - 1;
            }
        }
    }

    /// <summary>True for an id that was used and is no longer here: its stream is over and forgotten.</summary>
    private bool IsOverId(ulong streamId)
    {
        lock (_gate)
        {
            var used = _server ? streamId < _nextIncoming : streamId < _nextOutgoing;
            return used && streamId != 0 && !_streams.ContainsKey(streamId);
        }
    }

    private async ValueTask AnswerResetAsync(WebSocketMuxStream stream)
    {
        if (stream.LocalSendEnded || stream.ResetSent)
        {
            return;
        }

        await ResetStreamAsync(stream, StreamResetCode.Cancel, bound: true, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Closes without a code (OT-SES-940). True when this call claimed the close.</summary>
    private async ValueTask<bool> CloseSilentAsync()
    {
        var send = false;
        lock (_gate)
        {
            if (_closeCode is null)
            {
                _closeCode = SessionCloseCode.GoingAway;
                _delivers = true;
                send = true;
            }
        }

        if (!send)
        {
            return false;
        }

        await SendCloseAsync(WebSocketCloseStatus.Empty, string.Empty, CancellationToken.None)
            .ConfigureAwait(false);
        CompleteClosed();
        return true;
    }

    private async ValueTask SendCloseAsync(
        WebSocketCloseStatus status,
        string reason,
        CancellationToken cancellationToken
    )
    {
        await WriteCloseAsync(status, reason, cancellationToken).ConfigureAwait(false);
        AwaitPeerAnswer();
    }

    private async ValueTask WriteCloseAsync(
        WebSocketCloseStatus status,
        string reason,
        CancellationToken cancellationToken
    )
    {
        WebSocketState state;
        try
        {
            state = _socket.State;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (state is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        // The close frame goes after the frame being written, and after no other (OT-SES-942): the frame on the wire is not
        // cut. If the close frame has not gone 2 s after the side decided to close, counted on the session clock, the
        // connection ends without it. The code the side has stands. Disposing the duplex cancels the wait via _run.Token
        // (DisposeAsync's own idle close runs before _run.CancelAsync(), so graceful dispose still gets its 2 s).
        using var timeout = new CancellationTokenSource(
            CloseSendTimeout,
            _limits.Deadlines ?? _limits.Clock
        );
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token,
                _run.Token
            );
            await _write.WaitAsync(bound.Token, priority: true).ConfigureAwait(false);
            try
            {
                if (
                    _closeFrameSent
                    || _socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)
                )
                {
                    return;
                }

                _closeFrameSent = true;
                if (status == WebSocketCloseStatus.Empty)
                {
                    await _wire.WriteEmptyCloseAsync(bound.Token).ConfigureAwait(false);
                    return;
                }

                // CloseOutputAsync only: the receive loop owns ReceiveAsync. A nested CloseAsync
                // would wait for the close handshake on the same socket (OT-SES-941).
                await _socket.CloseOutputAsync(status, reason, bound.Token).ConfigureAwait(false);
            }
            finally
            {
                _write.Release();
            }
        }
        catch (WebSocketException)
        {
            // The peer already ended the socket. The local code stands.
        }
        catch (ObjectDisposedException)
        {
            // The socket is already released.
        }
        catch (IOException)
        {
            // The wire ended after a write that did not finish (OpenTransport.NET-archive#151): no close frame may follow it.
            AbortWire();
        }
        catch (OperationCanceledException)
        {
            AbortWire();
        }
    }

    private async ValueTask AcknowledgeCloseAsync()
    {
        // The close ended every stream (OT-SES-241): the frame being written is finished and the close frame that answers
        // goes after it and after no other (OT-SES-942). If it has not gone 2 s after the close was received, counted on the
        // session clock, the connection ends without it. A peer that stopped reading must not park the receive loop;
        // disposing the duplex waits for the ack within that 2 s bound, unless a frame is on the wire, in which case it
        // aborts at once and cancels the wait via _run.Token.
        using var timeout = new CancellationTokenSource(
            CloseSendTimeout,
            _limits.Deadlines ?? _limits.Clock
        );
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(
                timeout.Token,
                _run.Token
            );
            await _write.WaitAsync(bound.Token, priority: true).ConfigureAwait(false);
            try
            {
                if (_closeFrameSent || _socket.State != WebSocketState.CloseReceived)
                {
                    return;
                }

                _closeFrameSent = true;
                await _socket
                    .CloseOutputAsync(
                        _socket.CloseStatus ?? WebSocketCloseStatus.Empty,
                        _socket.CloseStatusDescription ?? string.Empty,
                        bound.Token
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                _write.Release();
            }
        }
        catch (WebSocketException)
        {
            // The close handshake already finished.
        }
        catch (ObjectDisposedException)
        {
            // The socket is already released.
        }
        catch (OperationCanceledException)
        {
            AbortWire();
        }
    }

    private void CompleteClosed()
    {
        Action? onClosed;
        lock (_gate)
        {
            onClosed = _onClosed;
            _onClosed = null;
            _closeSignaled = true;
        }

        onClosed?.Invoke();
        // The streams end before the close is published: a reader that waits gets what had arrived before the session
        // layer cancels its token (OT-SES-266).
        EndStreams();
        _operations.Complete();
        _whenClosed.TrySetResult();
    }

    private void EndStreams()
    {
        WebSocketMuxStream[] streams;
        lock (_gate)
        {
            streams = [.. _streams.Values];
        }

        bool keepControl;
        bool delivers;
        lock (_gate)
        {
            delivers = _delivers;
            // What the server wrote before its close is still the client's to read (OpenTransport.NET-archive#176): a
            // REFRESHED or a PROBLEM often has the close right behind it. It stays queued, and charged, until it is read or
            // this side is disposed.
            keepControl = !_server && _closedByPeer && Volatile.Read(ref _disposed) == 0;
        }

        foreach (var stream in streams)
        {
            // OT-SES-266: the frames of a call that had arrived stay readable when the end delivers.
            if (stream == _control ? keepControl : delivers)
            {
                stream.EndKeepingUnread();
            }
            else
            {
                stream.Abandon();
            }
        }
    }

    private static byte[] Encode(ulong streamId, ReadOnlySpan<byte> frame)
    {
        var size = SessionVarint.Size(streamId) + frame.Length;
        var message = new byte[size];
        var writer = new ArrayBufferWriter<byte>(size);
        SessionVarint.Write(writer, streamId);
        writer.Write(frame);
        writer.WrittenSpan.CopyTo(message);
        return message;
    }

    private SessionCloseCode MapSocketClose()
    {
        try
        {
            return WebSocketCloseCodes.Map(
                _socket.CloseStatus,
                _socket.CloseStatusDescription,
                _wire.ClosePayloadLength
            );
        }
        catch (ObjectDisposedException)
        {
            return SessionCloseCode.GoingAway;
        }
    }

    private void ReleaseSocket()
    {
        try
        {
            if (
                _socket.State
                is WebSocketState.Open
                    or WebSocketState.CloseReceived
                    or WebSocketState.CloseSent
            )
            {
                _socket.Abort();
            }
        }
        catch (ObjectDisposedException)
        {
            // Kestrel already released the HttpContext.
        }
        catch (WebSocketException)
        {
            // The socket already aborted.
        }

        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // ManagedWebSocket.Dispose reads IFeatureCollection after the context is gone.
        }
        catch (WebSocketException)
        {
            // The socket already aborted.
        }
    }

    private static async Task Join(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The loop ended because the duplex is disposing.
        }
        catch (ObjectDisposedException)
        {
            // The receive loop lost the socket with the HttpContext.
        }
        catch (WebSocketException)
        {
            // The receive loop ended with the socket.
        }
    }

    internal enum DeferResetResult
    {
        NotWriting,
        Deferred,
        Suppressed,
    }

    internal sealed class WebSocketMuxStream
        : IDuplexStream,
            IPrechargedWrite,
            IResetObservable,
            IDroppableStream,
            IPeerEndObservable
    {
        private readonly WebSocketDuplex _duplex;

        // OT-SES-950: the limit of this stream's MESSAGE frames. The duplex sets it from the OPEN before the stream is
        // published in its table, and reads it under the duplex's gate.
        internal int MessageLimit { get; set; } = SessionLimits.MessagePayload;

        private readonly ISessionBuffer _budget;
        private readonly object _queue = new();
        private readonly object _send = new();
        private int _queuedBytes;
        private int _queuedCharge;
        private bool _writing;
        private bool _writingTerminal;
        private StreamResetCode? _deferredReset;
        private int _deferredCharge;
        private bool _abandoned;

        // The frames the call has not read, one node each: a frame held at its payload plus 64 bytes (OT-SES-930) costs about
        // that in memory, and the queue keeps no storage of its own when it is read empty. Under _queue.
        private Node? _head;
        private Node? _tail;
        private bool _completed;
        private bool _dropped;
        private bool _started;
        private TaskCompletionSource? _arrived;

        [SuppressMessage(
            "Design",
            "CA1003:Use generic EventHandler",
            Justification = "IResetObservable takes the reset code, not EventArgs."
        )]
        public event Action<StreamResetCode>? ResetObserved;

        internal WebSocketMuxStream(WebSocketDuplex duplex, ulong? id)
            : this(duplex, id, duplex._limits.Budget) { }

        /// <summary>The budget is a parameter so a test can order a close against a charge.</summary>
        internal WebSocketMuxStream(WebSocketDuplex duplex, ulong? id, ISessionBuffer budget)
        {
            _duplex = duplex;
            _budget = budget;
            Id = id;
        }

        /// <summary>
        /// The queue has no count of its own: what it holds is bounded by the stream's byte cap and by the session budget,
        /// which counts every frame at its payload plus 64 bytes (OT-SES-930). A count of 16 would reset the stream of a
        /// peer that sent 17 small frames the budget holds.
        /// </summary>
        private sealed class Node(ReadOnlyMemory<byte> frame, int charge)
        {
            internal ReadOnlyMemory<byte> Frame { get; } = frame;

            internal int Charge { get; } = charge;

            internal Node? Next { get; set; }
        }

        internal ulong? Id { get; private set; }

        internal void Assign(ulong id) => Id = id;

        private const int LocalEnded = 1;
        private const int PeerEndedBit = 2;
        private const int LocalTerminalBit = 4;
        private int _ends;

        internal bool LocalSendEnded => (Volatile.Read(ref _ends) & LocalEnded) != 0;

        internal bool LocalTerminalEnded => (Volatile.Read(ref _ends) & LocalTerminalBit) != 0;

        internal bool ResetSent { get; private set; }

        private volatile bool _holdsResetId;

        /// <summary>True while the session counts this stream's id among those that wait for an answer (OT-SES-923). Written under the session's lock.</summary>
        internal bool HoldsResetId => _holdsResetId;

        internal void MarkResetIdHeld() => _holdsResetId = true;

        private int _resetClaimed;

        /// <summary>Claims the one RESET of this stream; false when another is on its way.</summary>
        internal bool TryClaimReset() => Interlocked.CompareExchange(ref _resetClaimed, 1, 0) == 0;

        /// <summary>Ends the count of this stream's id; true once. The session's lock is held.</summary>
        internal bool ReleaseResetId()
        {
            var held = _holdsResetId;
            _holdsResetId = false;
            return held;
        }

        /// <summary>
        /// A RESET of ours that nothing has answered: the frames of the id are discarded until the answer, or the peer's
        /// terminal frame (OT-SES-920). A peer whose direction had ended already owes no answer.
        /// </summary>
        internal bool AwaitingResetAnswer => ResetSent && !PeerEnded && PeerReset is null;

        private bool _isOver;

        /// <summary>
        /// Read with acquire and written with release: the receive loop reads it before <see cref="ResetSent"/>, and a
        /// RESET of ours sets the second before the first, so a stream is never read as over and not awaiting.
        /// </summary>
        internal bool IsOver
        {
            get => Volatile.Read(ref _isOver);
            private set => Volatile.Write(ref _isOver, value);
        }

        internal bool PeerEnded => (Volatile.Read(ref _ends) & PeerEndedBit) != 0;

        /// <summary>
        /// Sets one direction's end. The writer and the receive loop each set their own bit and look at the other's: one
        /// atomic step, so exactly one of them sees both and the stream is over.
        /// </summary>
        private bool EndDirection(int bit)
        {
            var before = Interlocked.Or(ref _ends, bit);
            const int both = LocalEnded | PeerEndedBit;
            var after = before | bit;
            return (before & both) != both && (after & both) == both;
        }

        public StreamResetCode? PeerReset { get; private set; }

        public bool PeerEndArrived => Volatile.Read(ref _peerEndArrived) != 0;

        private int _peerEndArrived;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => await WriteChargedAsync(frame, charged: 0, cancellationToken).ConfigureAwait(false);

        public async ValueTask WriteChargedAsync(
            ReadOnlyMemory<byte> frame,
            int charged,
            CancellationToken cancellationToken
        )
        {
            if (LocalSendEnded || ResetSent || _abandoned)
            {
                throw new OperationCanceledException("The stream write ended.");
            }

            await _duplex
                .SendFrameAsync(this, frame, charged, bound: false, cancellationToken)
                .ConfigureAwait(false);
            if (Id != 0 && IsTerminal(frame.Span) && EndDirection(LocalEnded | LocalTerminalBit))
            {
                IsOver = true;
                _duplex.Forget(this);
            }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task arrival;
                if (Id != 0 && _duplex.Withholds)
                {
                    Drop();
                    return ReadOnlyMemory<byte>.Empty;
                }

                lock (_queue)
                {
                    if (_head is { } node)
                    {
                        _started = true;
                        _head = node.Next;
                        if (_head is null)
                        {
                            _tail = null;
                        }

                        // A frame is counted once when queued and released once here, or by the drop that takes the
                        // frames still queued (OpenTransport.NET-archive#111, #125): the two never both see it.
                        _queuedBytes -= node.Frame.Length;
                        _queuedCharge -= node.Charge;
                        _budget.Release(node.Charge);
                        return node.Frame;
                    }

                    if (_completed)
                    {
                        return ReadOnlyMemory<byte>.Empty;
                    }

                    _arrived ??= new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    arrival = _arrived.Task;
                }

                try
                {
                    await arrival.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (arrival.IsCompleted)
                {
                    // What arrived, or the end of the stream, is there already: it is read, not lost to the cancel.
                }
            }
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            if (Id != 0 && EndDirection(LocalEnded | LocalTerminalBit))
            {
                IsOver = true;
                _duplex.Forget(this);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => ResetByCallAsync(code, cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            ResetByCallAsync(code, cancellationToken);

        /// <summary>
        /// The call resets its stream, and reads no more: what it had not read goes with the budget it was charged. A reset
        /// the duplex refuses (the control stream is never reset alone, OT-SES-202) leaves the queue as it is.
        /// </summary>
        private async ValueTask ResetByCallAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        )
        {
            try
            {
                if (!ResetSent && !_abandoned)
                {
                    await _duplex
                        .ResetStreamAsync(this, code, bound: false, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                Drop();
                throw;
            }

            Drop();
        }

        /// <summary>The call is over: the frames it did not read are dropped with their charge (OT-SES-930).</summary>
        public void DropUnread() => Drop();

        internal async ValueTask<bool> EnqueueAsync(
            ReadOnlyMemory<byte> frame,
            bool isReset,
            StreamResetCode? resetCode,
            bool wellFramed = true
        )
        {
            if (isReset)
            {
                PeerReset = resetCode;
                var endedBefore = PeerEnded;
                EndDirection(PeerEndedBit);
                IsOver = true;
                if (endedBefore || !HasBeenRead)
                {
                    // The peer's terminal frame came first, and a RESET after it only ends the id: the frames up to it are the
                    // call's to read. A stream no call has read from yet keeps its OPEN, which the session reads to start the
                    // call it then cancels. Either way the frames stay charged until they are read.
                    Complete();
                }
                else
                {
                    // The peer abandoned a call that reads: the frames it has not read are dropped with the budget they were
                    // charged (OT-SES-920, OT-SES-922).
                    Drop();
                }

                if (resetCode is { } code)
                {
                    ResetObserved?.Invoke(code);
                }

                return true;
            }

            if (AwaitingResetAnswer)
            {
                if (wellFramed && IsTerminal(frame.Span))
                {
                    TakeResetAnswer(StreamResetCode.Cancel);
                }

                return true;
            }

            // A well-framed terminal frame on an operation stream ends the peer's direction before it can be read
            // (OT-SES-923, OT-SES-106): a RESET sent right after waits for nothing and holds no id, and when the local
            // direction already ended no RESET is sent (OT-SES-342).
            var terminal = wellFramed && Id != 0 && IsTerminal(frame.Span);
            if (wellFramed && frame.Length > 0 && frame.Span[0] == (byte)FrameType.End)
            {
                Volatile.Write(ref _peerEndArrived, 1);
            }

            var peerEndedBefore = PeerEnded;
            var over = terminal && EndDirection(PeerEndedBit);

            // The call is over and dropped what it had not read: a frame the peer still sends for it is read off the wire
            // and discarded, held by no one. Its terminal frame ends the id as it does for a stream that is read.
            if (IsDropped)
            {
                if (peerEndedBefore)
                {
                    // Nothing but a RESET follows the peer's terminal frame (OT-SES-910), a dropped stream or not.
                    await _duplex
                        .CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return false;
                }

                if (over)
                {
                    IsOver = true;
                    _duplex.Forget(this);
                }

                return true;
            }

            var charged = Charge(frame);
            if (charged == Charged.Refused && ResetSent)
            {
                if (peerEndedBefore)
                {
                    // The peer's direction had ended: nothing but a RESET follows its terminal frame (OT-SES-910).
                    await _duplex
                        .CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return false;
                }

                // Our RESET went out between the check above and the charge, and released what this stream holds: the
                // frame is one the discard of OT-SES-920 takes, and the peer's terminal frame is the answer.
                if (terminal)
                {
                    TakeResetAnswer(StreamResetCode.Cancel);
                }

                return true;
            }

            if (charged == Charged.SessionCap)
            {
                await _duplex._limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
                return false;
            }

            if (charged != Charged.Queued)
            {
                if (charged == Charged.StreamCap)
                {
                    Complete();
                }

                if (Id == 0)
                {
                    await _duplex._limits.Close(SessionCloseCode.Overloaded).ConfigureAwait(false);
                    return false;
                }

                await _duplex
                    .ResetStreamAsync(
                        this,
                        StreamResetCode.Overloaded,
                        bound: true,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
                if (over)
                {
                    // Both directions had ended, so no RESET was owed: the stream is over, and the call sees it end as a
                    // reset overloaded: what it had not read stays readable, and nothing follows.
                    PeerReset ??= StreamResetCode.Overloaded;
                    IsOver = true;
                    Complete();
                    ResetObserved?.Invoke(StreamResetCode.Overloaded);
                    _duplex.Forget(this);
                }

                // The refusal may have closed the session: nothing more is read then.
                return _duplex.CloseCode is null;
            }

            if (terminal)
            {
                Complete();
                if (over)
                {
                    IsOver = true;
                    _duplex.Forget(this);
                }
            }

            return true;
        }

        /// <summary>
        /// Counts the frame against the stream cap, holds it against the session cap and queues it, as one
        /// step under the queue lock. A close (<see cref="Abandon"/>) takes the same lock, so it sees the
        /// frame fully charged or not at all: the bytes it releases are exactly the bytes held, and a frame
        /// that fails to queue is released here, once.
        /// </summary>
        private Charged Charge(ReadOnlyMemory<byte> frame)
        {
            var cap = Id == 0 ? SessionLimits.ControlPayload : SessionLimits.MessagePayload;
            lock (_queue)
            {
                // A stream that takes no more frames (completed or dropped) holds nothing and queues nothing.
                if (_completed)
                {
                    return Charged.Refused;
                }

                // One legal max-size payload may exceed the cap by its frame header (OT-SES-950).
                if (_queuedBytes > 0 && _queuedBytes + frame.Length > cap)
                {
                    return Charged.StreamCap;
                }

                // A queued frame counts its payload plus 64 bytes against the session (OT-SES-930); the stream's cap
                // counts the bytes of the frame.
                var charge = SessionLimits.HeldFrameCharge(frame.Span);
                if (!_budget.TryHold(charge))
                {
                    return Charged.SessionCap;
                }

                // The budget may have closed this stream while it held the bytes: nothing is queued then.
                if (_completed)
                {
                    _budget.Release(charge);
                    return Charged.Refused;
                }

                var node = new Node(frame, charge);
                if (_tail is null)
                {
                    _head = node;
                }
                else
                {
                    _tail.Next = node;
                }

                _tail = node;
                _queuedBytes += frame.Length;
                _queuedCharge += charge;
                var waiting = _arrived;
                _arrived = null;
                waiting?.TrySetResult();
                return Charged.Queued;
            }
        }

        private enum Charged
        {
            /// <summary>The frame is queued and its bytes are held.</summary>
            Queued,

            /// <summary>The stream's own cap refused the frame; the stream resets <c>overloaded</c>.</summary>
            StreamCap,

            /// <summary>The session budget refused the frame; the session closes <c>overloaded</c>.</summary>
            SessionCap,

            /// <summary>
            /// The stream takes no more frames: it was completed or abandoned (closed by a reset or the session end).
            /// Nothing is held for the frame (OpenTransport.NET-archive#125).
            /// </summary>
            Refused,
        }

        internal void MarkResetSent()
        {
            ResetSent = true;
            EndDirection(LocalEnded);
            IsOver = true;
        }

        /// <summary>
        /// A RESET of ours is on its way: what is queued for the call is dropped, and when the peer's direction had ended
        /// no answer is owed (OT-SES-920), so nothing more comes for the id but a RESET that crossed ours, which the
        /// session ignores: the id is forgotten.
        /// </summary>
        internal void ResetSentFinished()
        {
            // The frames the call did not read are dropped with the budget they were charged: an id that waits for an
            // answer keeps no buffer (OT-SES-923). The RESET that answers the peer's keeps them readable, and charged until
            // the call reads them: the peer's frames before its RESET are the call's to read.
            if (HoldsResetId)
            {
                Drop();

                if (!PeerEnded)
                {
                    _duplex.ReleaseStreamKeepingNumber(this);
                }
            }
            else
            {
                Complete();
            }

            if (PeerEnded)
            {
                _duplex.Forget(this);
            }
        }

        /// <summary>
        /// Marks a frame of this stream on the wire; the write lock is held. Returns <see langword="true"/> when
        /// starting a terminal frame completes both directions so the caller should forget the stream (OT-SES-920).
        /// </summary>
        internal bool BeginWrite(bool terminal)
        {
            lock (_send)
            {
                _writing = true;
                _writingTerminal = terminal;
                if (terminal && EndDirection(LocalEnded | LocalTerminalBit))
                {
                    IsOver = true;
                    return true;
                }

                return false;
            }
        }

        /// <summary>Ends the frame on the wire and returns the RESET asked for meanwhile, if any.</summary>
        internal (StreamResetCode? Code, int Charge) EndWrite()
        {
            lock (_send)
            {
                _writing = false;
                _writingTerminal = false;
                var deferred = (_deferredReset, _deferredCharge);
                _deferredReset = null;
                _deferredCharge = 0;
                return deferred;
            }
        }

        /// <summary>
        /// While a frame of this stream is on the wire, a RESET waits for that frame's boundary: the writer sends
        /// it under the same hold of the write lock, and the caller does not wait (OT-SES-920). When the frame on the
        /// wire is already this side's terminal frame and the peer's direction ended, the RESET is suppressed (OT-SES-342).
        /// </summary>
        internal DeferResetResult TryDeferReset(StreamResetCode code, int charge)
        {
            lock (_send)
            {
                if (!_writing)
                {
                    return DeferResetResult.NotWriting;
                }

                if (_writingTerminal && PeerEnded)
                {
                    IsOver = true;
                    return DeferResetResult.Suppressed;
                }

                _deferredReset = code;
                _deferredCharge = charge;
                MarkResetSent();
                return DeferResetResult.Deferred;
            }
        }

        internal void TakeResetAnswer(StreamResetCode code)
        {
            var observed = PeerReset ??= code;
            EndDirection(PeerEndedBit);
            IsOver = true;
            Complete();
            ResetObserved?.Invoke(observed);

            // The answer or the terminal frame that OT-SES-920 waits for is read: the id is forgotten.
            _duplex.Forget(this);
        }

        /// <summary>
        /// The session ended and nothing more arrives; what arrived is still read, by this call or until the call ends
        /// (OT-SES-266).
        /// </summary>
        internal void EndKeepingUnread()
        {
            _abandoned = true;
            IsOver = true;
            Complete();
        }

        internal void Abandon()
        {
            _abandoned = true;
            IsOver = true;
            Drop();
        }

        /// <summary>The call is over, or the stream was abandoned: what the peer sends for it is discarded.</summary>
        private bool IsDropped
        {
            get
            {
                lock (_queue)
                {
                    return _dropped;
                }
            }
        }

        private bool HasBeenRead
        {
            get
            {
                lock (_queue)
                {
                    return _started;
                }
            }
        }

        /// <summary>
        /// No frame is queued after this; what is queued stays readable, and charged until the call reads it.
        /// </summary>
        private void Complete()
        {
            TaskCompletionSource? waiting;
            lock (_queue)
            {
                _completed = true;
                waiting = _arrived;
                _arrived = null;
            }

            waiting?.TrySetResult();
        }

        /// <summary>
        /// No frame is queued after this, and the frames queued are dropped with the budget they were charged.
        /// </summary>
        private void Drop()
        {
            int n;
            TaskCompletionSource? waiting;
            lock (_queue)
            {
                _completed = true;
                _dropped = true;
                _head = null;
                _tail = null;
                n = _queuedCharge;
                _queuedBytes = 0;
                _queuedCharge = 0;
                waiting = _arrived;
                _arrived = null;
            }

            if (n > 0)
            {
                _budget.Release(n);
            }

            waiting?.TrySetResult();
        }

        internal static bool IsTerminal(ReadOnlySpan<byte> frame) =>
            frame.Length > 0 && frame[0] is 0x12 or 0x13;
    }
}
