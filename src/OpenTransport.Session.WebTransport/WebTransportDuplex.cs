// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>A WebTransport session as an <see cref="IDuplexSession"/>.</summary>
internal sealed class WebTransportDuplex
    : IDuplexSession,
        IDeliveringSession,
        ILostConnection,
        IAsyncDisposable
{
    private readonly WebTransportSession _session;
    private readonly bool _server;
    private readonly CancellationTokenSource _run = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _whenClosed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<WebTransportStream?> _pendingControl = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly Channel<IDuplexStream> _operations;
    private readonly ServerControlStream _serverControl;
    private readonly Task _accept;
    private readonly Task _datagrams;
    private readonly Task _watch;
    private Task? _release;
    private readonly WebTransportFrameStream? _clientControl;

    // OT-SES-950: judges the message limit of a server operation stream from its OPEN (null keeps MessagePayload).
    private readonly Func<ReadOnlyMemory<byte>, int>? _operationMessageLimit;
    private readonly BindingLimits _limits;
    private SessionCloseCode? _closeCode;
    private bool _delivers;
    private Action? _onClosed;
    private bool _closeSignaled;
    private int _disposed;

    private WebTransportDuplex(
        WebTransportSession session,
        SessionCodecKind codec,
        bool server,
        TimeProvider clock,
        TimeSpan resetDisposeTimeout,
        bool armFrameDeadlines,
        int sessionBufferBytes,
        WebTransportStream? clientControl,
        Func<ReadOnlyMemory<byte>, int>? operationMessageLimit = null
    )
    {
        _session = session;
        _server = server;
        _operationMessageLimit = operationMessageLimit;
        Codec = codec;
        Transport = SessionTransportKind.WebTransport;
        RemoteAddress = CallContext.NormalizeRemoteAddress(session.RemoteEndPoint?.Address);
        _limits = new BindingLimits(
            clock,
            resetDisposeTimeout,
            armFrameDeadlines,
            sessionBufferBytes,
            (code, token) => CloseAsync(code, token),
            () => CloseCode is not null && !Delivers
        );
        _operations = Channel.CreateBounded<IDuplexStream>(
            new BoundedChannelOptions(SessionLimits.OperationStreams + 2)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        _serverControl = new ServerControlStream(this);
        if (clientControl is not null)
        {
            _clientControl = new WebTransportFrameStream(
                clientControl,
                session,
                PublishFromClosed,
                _limits,
                frameDeadlineClosesSession: false,
                role: StreamRole.Control
            );
        }

        _accept = Task.Run(() => AcceptLoopAsync(_run.Token));
        _datagrams = Task.Run(() => DatagramLoopAsync(_run.Token));
        _watch = Task.Run(WatchClosedAsync);
    }

    internal static WebTransportDuplex ForServer(
        WebTransportSession session,
        SessionCodecKind codec,
        TimeProvider deadlines,
        TimeSpan resetDisposeTimeout,
        int sessionBufferBytes,
        Func<ReadOnlyMemory<byte>, int>? operationMessageLimit = null
    ) =>
        new(
            session,
            codec,
            server: true,
            deadlines,
            resetDisposeTimeout,
            armFrameDeadlines: true,
            sessionBufferBytes,
            clientControl: null,
            operationMessageLimit
        );

    internal static WebTransportDuplex ForClient(
        WebTransportSession session,
        SessionCodecKind codec,
        WebTransportStream control,
        TimeProvider clock
    ) =>
        new(
            session,
            codec,
            server: false,
            clock,
            TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
            armFrameDeadlines: false,
            SessionLimits.SessionBufferedBytes,
            control
        );

    /// <summary>Tests observe that a started frame armed its 30 s deadline. Production leaves it null.</summary>
    internal Action? FrameDeadlineArmed
    {
        get => _limits.FrameDeadlineArmed;
        set => _limits.FrameDeadlineArmed = value;
    }

    /// <summary>Tests count the streams that were released. Production leaves it null.</summary>
    internal Action? StreamReleased
    {
        get => _limits.StreamReleased;
        set => _limits.StreamReleased = value;
    }

    /// <summary>Tests observe that a release armed its dispose bound. Production leaves it null.</summary>
    internal Action? ReleaseBoundArmed
    {
        get => _limits.ReleaseBoundArmed;
        set => _limits.ReleaseBoundArmed = value;
    }

    /// <summary>Tests observe the bytes a stream has buffered after a read. Production leaves it null.</summary>
    internal Action<int>? StreamBytesBuffered
    {
        get => _limits.StreamBytesBuffered;
        set => _limits.StreamBytesBuffered = value;
    }

    /// <summary>Tests observe that a stream began its session-close wait. Production leaves it null.</summary>
    internal Action? SessionCloseWaitArmed
    {
        get => _limits.SessionCloseWaitArmed;
        set => _limits.SessionCloseWaitArmed = value;
    }

    /// <summary>Tests observe when the control stream's send side closed. Production does not read it.</summary>
    internal Task? ControlWritesClosed =>
        (_server ? _serverControl.Inner : _clientControl)?.WritesClosed;

    /// <summary>Tests await the control stream's send-side close task once the stream is accepted. Production does not call it.</summary>
    internal async Task<Task?> GetControlWritesClosedAsync(CancellationToken cancellationToken)
    {
        if (!_server)
        {
            return _clientControl?.WritesClosed;
        }

        var raw = await _pendingControl.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return raw?.WritesClosed;
    }

    /// <summary>Tests hold the reset watches of later streams until this completes. Production leaves it null.</summary>
    internal Task? ResetWatchHeld
    {
        get => _limits.ResetWatchHeld;
        set => _limits.ResetWatchHeld = value;
    }

    /// <summary>
    /// Runs once, before <see cref="WhenClosed"/> completes, when the session ends. A close that already happened
    /// runs it on this call.
    /// </summary>
    /// <param name="onClosed">The callback. It must not block or take the duplex lock.</param>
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

    internal WebTransportSession Session => _session;

    internal int BufferedBytes => _limits.Budget.Held;

    internal ISessionBuffer Budget => _limits.Budget;

    public SessionTransportKind Transport { get; }

    public SessionCodecKind Codec { get; }

    public IPAddress? RemoteAddress { get; }

    public IDuplexStream Control => _server ? _serverControl : _clientControl!;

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

    public event Action<ReadOnlyMemory<byte>>? DatagramReceived;

    public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
    {
        if (_server)
        {
            throw new InvalidOperationException("A server does not open a stream (OT-SES-020).");
        }

        var opened = await _session
            .OpenBidirectionalStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        return new WebTransportFrameStream(
            opened,
            _session,
            PublishFromClosed,
            _limits,
            frameDeadlineClosesSession: false,
            role: StreamRole.ClientOperation
        );
    }

    public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        while (await _operations.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_operations.Reader.TryRead(out var stream))
            {
                yield return stream;
            }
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

        CompleteClosed();
        try
        {
            await _session
                .CloseAsync((uint)code, code.ToReason(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The peer already ended the session. The local code stands.
        }
        catch (ObjectDisposedException)
        {
            // The connection is already released.
        }
    }

    /// <summary>
    /// OT-SES-264: the session is released at once, which closes it with error code 0 and no reason, the form that maps to
    /// <c>going-away</c> (OT-SES-242), and the streams end. The code is recorded before this returns.
    /// </summary>
    public void LoseConnection()
    {
        ObservePeerClose(SessionCloseCode.GoingAway);
        lock (_gate)
        {
            // Joined by DisposeAsync, so the release is never left running behind it and its failure is observed.
            _release ??= ReleaseSessionAsync();
        }
    }

    private async Task ReleaseSessionAsync()
    {
        try
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The peer or the network ended the session first: it is released.
        }
        catch (ObjectDisposedException)
        {
            // The connection is already released.
        }

        PublishFromClosed();
        AbandonPendingControl();
        _operations.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (CloseCode is null)
        {
            await CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                .ConfigureAwait(false);
        }

        PublishFromClosed();
        AbandonPendingControl();
        _operations.Writer.TryComplete();
        await _run.CancelAsync().ConfigureAwait(false);
        Task? release;
        lock (_gate)
        {
            release = _release;
        }

        if (release is not null)
        {
            await release.ConfigureAwait(false);
        }

        await _session.DisposeAsync().ConfigureAwait(false);
        await Join(_accept).ConfigureAwait(false);
        await Join(_datagrams).ConfigureAwait(false);
        await Join(_watch).ConfigureAwait(false);
        _run.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                WebTransportStream incoming;
                try
                {
                    incoming = await _session
                        .AcceptStreamAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (WebTransportException)
                {
                    PublishFromClosed();
                    AbandonPendingControl();
                    return;
                }
                catch (ObjectDisposedException)
                {
                    PublishFromClosed();
                    AbandonPendingControl();
                    return;
                }

                if (incoming.Type == QuicStreamType.Unidirectional || !_server)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                if (_pendingControl.TrySetResult(incoming))
                {
                    continue;
                }

                await OfferAsync(incoming, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The duplex is disposing.
        }
        finally
        {
            _operations.Writer.TryComplete();
        }
    }

    private async Task OfferAsync(WebTransportStream incoming, CancellationToken cancellationToken)
    {
        var framed = new WebTransportFrameStream(
            incoming,
            _session,
            PublishFromClosed,
            _limits,
            frameDeadlineClosesSession: false,
            role: StreamRole.ServerOperation,
            operationMessageLimit: _operationMessageLimit
        );
        try
        {
            await _operations.Writer.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // The session already ended.
        }
    }

    private async Task DatagramLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ReadOnlyMemory<byte> payload;
            try
            {
                payload = await _session
                    .ReceiveDatagramAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (WebTransportException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            DatagramReceived?.Invoke(payload);
            return;
        }
    }

    private async Task WatchClosedAsync()
    {
        try
        {
            await _session.Closed.WaitAsync(_run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (WebTransportException)
        {
            // An abrupt end is going-away.
        }

        PublishFromClosed();
        AbandonPendingControl();
        _operations.Writer.TryComplete();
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
        _whenClosed.TrySetResult();
    }

    private void PublishFromClosed()
    {
        if (!_session.Closed.IsCompleted)
        {
            return;
        }

        var code = _session.Closed.IsCompletedSuccessfully
            ? WebTransportCloseCodes.Map(_session.Closed.Result)
            : SessionCloseCode.GoingAway;
        ObservePeerClose(code);
    }

    private void AbandonPendingControl() => _pendingControl.TrySetResult(null);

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
    }

    private sealed class ServerControlStream : IDuplexStream
    {
        private readonly WebTransportDuplex _duplex;
        private WebTransportFrameStream? _inner;

        internal ServerControlStream(WebTransportDuplex duplex) => _duplex = duplex;

        internal WebTransportFrameStream? Inner => _inner;

        public StreamResetCode? PeerReset => _inner?.PeerReset;

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            var stream = await InnerAsync(cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            return await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            var stream =
                await InnerAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The control stream closed before a write.");
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask FinishAsync(CancellationToken cancellationToken)
        {
            var stream = await InnerAsync(cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return;
            }

            await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        )
        {
            var stream = await InnerAsync(cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return;
            }

            await stream.StopSendingAsync(code, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            var stream = await InnerAsync(cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return;
            }

            await stream.ResetAsync(code, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<WebTransportFrameStream?> InnerAsync(
            CancellationToken cancellationToken
        )
        {
            if (_inner is not null)
            {
                return _inner;
            }

            var raw = await _duplex
                ._pendingControl.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (raw is null)
            {
                return null;
            }

            _inner = new WebTransportFrameStream(
                raw,
                _duplex._session,
                _duplex.PublishFromClosed,
                _duplex._limits,
                frameDeadlineClosesSession: true,
                role: StreamRole.Control
            );
            return _inner;
        }
    }
}
