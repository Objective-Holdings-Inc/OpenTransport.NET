using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// The client side of spec/session.md over an abstract duplex session: handshake, <see cref="AccessTokenProvider"/>,
/// the refresh schedule of OT-SES-258, and the SignalR-parity events of appendix A.
/// </summary>
public sealed class SessionClient : IAsyncDisposable
{
    private readonly IDuplexSession _transport;
    private readonly SessionClientOptions _options;
    private readonly AccessTokenProvider? _tokens;

    // Never disposed: CloseAsync and DisposeAsync may run together or twice, and a late refresh links to its token;
    // it has no timer, so nothing is freed by a dispose (OpenTransport.NET-archive#88).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A close concurrent with a dispose, and a refresh after it, still read or cancel it; it owns no timer."
    )]
    private readonly CancellationTokenSource _runCts = new();

    // Set once by the first CloseAsync or DisposeAsync; a later call of either does nothing (OpenTransport.NET-archive#88).
    private int _closed;
    private int _disposed;

    // Never disposed, as the refresh gate: a refresh still in the token provider or in WriteControlAsync when
    // DisposeAsync runs takes and releases it after the dispose, and it owns no handle (OpenTransport.NET-archive#176).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A refresh ended by DisposeAsync may still take and release the write gate; the gate owns no handle."
    )]
    private readonly SemaphoreSlim _controlWrite = new(1, 1);

    // Never disposed: a refresh that DisposeAsync ends still releases it in its finally, and a SemaphoreSlim whose
    // wait handle is never asked for holds nothing a dispose would free (OpenTransport.NET-archive#176).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A refresh ended by DisposeAsync releases the gate after the dispose; the gate owns no handle."
    )]
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string? _lastToken;

    // The longest due time a TimeProvider timer takes: 0xFFFFFFFE milliseconds.
    private static readonly TimeSpan LongestTimerWait = TimeSpan.FromMilliseconds(
        uint.MaxValue - 1
    );
    private readonly object _scheduleGate = new();
    private ITimer? _refreshTimer;
    private DateTimeOffset _refreshDue;

    // Guarded by _scheduleGate: no timer is armed and no auto refresh starts once the client stops (OpenTransport.NET-archive#88).
    private bool _refreshStopped;
    private Task? _autoRefresh;

    // The first exception a refresh callback threw that nobody has been given yet (OpenTransport.NET-archive#88).
    private ExceptionDispatchInfo? _callbackFault;

    // 1 once EndSession ran: the one place that ends every pending wait (OpenTransport.NET-archive#176).
    private int _ended;

    // The code of a local CloseAsync, before the transport reports it, so every path names the same code (OpenTransport.NET-archive#176).
    private SessionCloseCode? _localClose;

    private SessionCloseCode? EndedCode => _transport.CloseCode ?? _localClose;
    private int _refusalCount;
    private bool _forceNext;

    // One entry per REFRESH sent whose answer, REFRESHED or PROBLEM, the control loop has not read, oldest first
    // (OT-SES-262): an answer completes the wait of the REFRESH it answers. A caller that stopped waiting leaves its entry
    // behind, and that entry takes its answer.
    private readonly ConcurrentQueue<PendingRefresh> _pendingRefreshes = new();
    private Task? _loop;

    /// <summary>Builds a client for one duplex session.</summary>
    /// <param name="transport">The abstract duplex session.</param>
    /// <param name="options">The client options.</param>
    /// <param name="tokens">
    /// The token source; invoked for every <c>REFRESH</c> (OT-SES-258). <see langword="null"/> opens an anonymous
    /// session (OT-SES-226): <c>AUTHENTICATE</c> carries a null token, and the session is never refreshed.
    /// </param>
    public SessionClient(
        IDuplexSession transport,
        SessionClientOptions options,
        AccessTokenProvider? tokens
    )
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.CatalogVersion);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        options.Validate();
        _transport = transport;
        _options = options;
        _tokens = tokens;
    }

    /// <summary>Raised when the client reads <c>REFRESHED</c> (appendix A <c>authenticationRefreshed</c>).</summary>
    /// <remarks>
    /// <see cref="Lifetime"/> already holds the new value when it runs. The server's
    /// <see cref="SessionOptions.OnCredentialRefreshed"/> runs after it has written <c>REFRESHED</c>, so it may not
    /// have run yet.
    /// </remarks>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the remaining lifetime, not EventArgs."
    )]
    public event Action<TimeSpan>? AuthenticationRefreshed;

    /// <summary>Raised when the client reads a <c>PROBLEM</c> that refuses a <c>REFRESH</c>.</summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the PROBLEM, not EventArgs."
    )]
    public event Action<Problem>? AuthenticationRefreshFailed;

    /// <summary>
    /// The remaining lifetime last read from <c>AUTHENTICATED</c> or <c>REFRESHED</c>. A reader on any thread sees a whole
    /// value, the latest one the control reader published.
    /// </summary>
    public TimeSpan? Lifetime
    {
        get
        {
            var ticks = Volatile.Read(ref _lifetimeTicks);
            return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    // Ticks of the lifetime, or -1 before the first one. A nullable TimeSpan is wider than a word and could tear.
    private long _lifetimeTicks = -1;

    /// <summary>The close code when the session has closed.</summary>
    public SessionCloseCode? CloseCode => _transport.CloseCode;

    /// <summary>The session codec named by the chosen protocol token.</summary>
    public SessionCodecKind Codec => _transport.Codec;

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport => _transport.Transport;

    /// <summary>
    /// Writes <c>HELLO</c> and <c>AUTHENTICATE</c>, reads the server's <c>HELLO</c> and <c>AUTHENTICATED</c>, and
    /// schedules auto-refresh when it is enabled.
    /// </summary>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    public async ValueTask HandshakeAsync(CancellationToken cancellationToken)
    {
        _transport.DatagramReceived += OnDatagram;
        // No token on Task.Run: a loop always runs, sees the stop itself and runs its own cleanup (OpenTransport.NET-archive#176).
        _loop = Task.Run(() => AcceptPeerStreamsAsync(_runCts.Token), CancellationToken.None);

        var hello = FrameBytes.Encode(
            FrameType.Hello,
            _transport.Codec,
            (codec, output) =>
                ProtocolCodec.WriteHello(codec, output, new Hello(_options.CatalogVersion))
        );
        await WriteControlAsync(hello, cancellationToken).ConfigureAwait(false);

        var token = _tokens is null
            ? null
            : await ProvideAsync(_tokens, false, cancellationToken).ConfigureAwait(false);
        _lastToken = token;
        var authenticate = FrameBytes.Encode(
            FrameType.Authenticate,
            _transport.Codec,
            (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
        );
        await WriteControlAsync(authenticate, cancellationToken).ConfigureAwait(false);

        var serverHello = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
        if (serverHello is null || serverHello.Type != FrameType.Hello)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var helloReason = ProtocolCodec.ReadHello(
            _transport.Codec,
            serverHello.Payload.Span,
            out var helloValue
        );
        if (helloReason != WireReason.None || helloValue is null || !helloValue.IsVersionWellFormed)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (helloValue.Major != CatalogVersion.Major(_options.CatalogVersion))
        {
            await CloseAsync(SessionCloseCode.VersionMismatch, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var authenticated = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
        if (authenticated is null || authenticated.Type != FrameType.Authenticated)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var authReason = ProtocolCodec.ReadAuthenticated(
            _transport.Codec,
            authenticated.Payload.Span,
            out var authenticatedValue
        );
        if (
            authReason != WireReason.None
            || authenticatedValue is null
            || !RefreshSchedule.TryLifetime(
                authenticatedValue.ExpiresInMicroseconds,
                out var lifetime
            )
        )
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        ApplyLifetime(lifetime);
        _loop = Task.WhenAll(
            _loop,
            Task.Run(() => ControlLoopAsync(_runCts.Token), CancellationToken.None)
        );
    }

    /// <summary>
    /// Sends one <c>REFRESH</c> and waits for <c>REFRESHED</c> (appendix A <c>refreshAuthentication()</c>).
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the fetch of the token and the wait for the answer. A <c>REFRESH</c> whose write has started is not
    /// aborted: its answer is still due, and the client reads it (OT-SES-262), and it answers that <c>REFRESH</c> only,
    /// never the next call. The write follows the session, not this token: while the control stream does not take the
    /// frame, the call returns when the write ends or the client is closed or disposed.
    /// </param>
    /// <returns>The new remaining lifetime.</returns>
    /// <exception cref="InvalidOperationException">
    /// The session is anonymous (OT-SES-226): it cannot be refreshed. Or the token source returned the token of the
    /// last <c>REFRESH</c> again after the client asked for a new one: a token is never sent twice (OT-SES-258), and
    /// no <c>REFRESH</c> was written.
    /// </exception>
    /// <remarks>
    /// A subscriber of <see cref="AuthenticationRefreshed"/> or <see cref="AuthenticationRefreshFailed"/> that threw
    /// does not stop the session: its exception is kept, as is a failure of the token provider or of the transport
    /// in an automatic refresh. Only the first is kept until it is taken; a later one before then is not. The next
    /// call of this method fails with it (sending
    /// nothing) or, when none comes, <see cref="DisposeAsync"/> raises it.
    /// </remarks>
    public ValueTask<TimeSpan> RefreshAuthenticationAsync(CancellationToken cancellationToken)
    {
        var fault = Interlocked.Exchange(ref _callbackFault, null);
        if (fault is not null)
        {
            return ValueTask.FromException<TimeSpan>(fault.SourceException);
        }

        return RefreshCoreAsync(automatic: false, cancellationToken);
    }

    private async ValueTask<TimeSpan> RefreshCoreAsync(
        bool automatic,
        CancellationToken cancellationToken
    )
    {
        if (_tokens is null)
        {
            throw new InvalidOperationException(
                "An anonymous session cannot be refreshed (OT-SES-226); open a new session with a token."
            );
        }

        // A close or a dispose ends the wait for the gate too, with the session's close code (OpenTransport.NET-archive#176).
        using (
            var gateWait = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _runCts.Token
            )
        )
        {
            try
            {
                await _refreshGate.WaitAsync(gateWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SessionClosedException(EndedCode);
            }
        }

        var wait = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            if (Volatile.Read(ref _ended) != 0)
            {
                // The session already ended: no answer can come.
                throw new SessionClosedException(EndedCode);
            }

            await SendRefreshAsync(_tokens, wait, cancellationToken).ConfigureAwait(false);
            using var linked = cancellationToken.Register(() =>
                wait.TrySetCanceled(cancellationToken)
            );
            return await wait.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (automatic)
        {
            // The automatic refresh classifies its failure before it lets the gate go, so a refresh that takes the
            // gate next, or a DisposeAsync after that, sees the failure kept (OpenTransport.NET-archive#88).
            KeepAutomaticFailure(ex);
            return TimeSpan.Zero;
        }
        finally
        {
            _refreshGate.Release();

            // The end of the session may have failed the wait while this call left before awaiting it (the
            // provider was still running): reading the exception observes it, so it never reaches the finalizer.
            _ = wait.Task.Exception;
        }
    }

    /// <summary>Closes the session with <c>done</c> and stops local reads (OT-SES-240, OT-SES-241).</summary>
    /// <param name="cancellationToken">Cancels the close write.</param>
    /// <remarks>A second call, or a call after <see cref="DisposeAsync"/>, does nothing.</remarks>
    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _localClose = SessionCloseCode.Done;
        EndSession();
        await _runCts.CancelAsync().ConfigureAwait(false);
        await _transport.CloseAsync(SessionCloseCode.Done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a call and writes its <c>OPEN</c> (OT-SES-300).</summary>
    /// <param name="open">The operation and its parameters.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The call stream.</returns>
    public async ValueTask<IDuplexStream> OpenCallAsync(
        Open open,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(open);
        var stream = await _transport.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = FrameBytes.Encode(
            FrameType.Open,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteOpen(codec, output, open)
        );
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        return stream;
    }

    /// <summary>
    /// Opens <c>&lt;hub&gt;/client</c>, writes <c>END</c>, and reads the server's pushes (OT-SES-610).
    /// </summary>
    /// <param name="operationKey">The client-channel key.</param>
    /// <param name="pushOperations">The <c>push</c> keys of that hub. Any other <c>PUSH</c> resets <c>frame-error</c>.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The channel.</returns>
    public async ValueTask<SessionClientChannel> OpenClientChannelAsync(
        string operationKey,
        IReadOnlySet<string> pushOperations,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        ArgumentNullException.ThrowIfNull(pushOperations);
        var stream = await OpenCallAsync(new Open(operationKey, []), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            // OT-SES-330: END, then the direction finishes right after it.
            await stream
                .WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The server refused the OPEN and stopped reading (OT-SES-332): its PROBLEM is the answer.
            await RaiseRefusalAsync(stream, cancellationToken).ConfigureAwait(false);
            throw;
        }

        return new SessionClientChannel(
            stream,
            _transport.Codec,
            _transport.Transport,
            pushOperations
        );
    }

    // Raises the PROBLEM the server answered a refused OPEN with; on anything else the caller rethrows the write fault.
    private async ValueTask RaiseRefusalAsync(
        IDuplexStream stream,
        CancellationToken cancellationToken
    )
    {
        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (
            FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            ) == FrameReason.None
            && frame is { Type: FrameType.Problem }
            && consumed == raw.Length
            && ProtocolCodec.ReadProblem(_transport.Codec, frame.Payload.Span, out var problem)
                == WireReason.None
            && problem is { HasAllowedStatus: true }
        )
        {
            throw new RemoteProblemException(problem);
        }
    }

    /// <inheritdoc />
    /// <remarks>Raises the exception a refresh callback threw when no <see cref="RefreshAuthenticationAsync"/> took it.</remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        EndSession();
        var autoRefresh = StopRefresh();
        await _runCts.CancelAsync().ConfigureAwait(false);
        _transport.DatagramReceived -= OnDatagram;
        if (autoRefresh is not null)
        {
            // It ends with the cancel above and never faults: it keeps what it cannot report.
            await autoRefresh.ConfigureAwait(false);
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The loops end with dispose.
            }
        }

        Interlocked.Exchange(ref _callbackFault, null)?.Throw();
    }

    /// <summary>
    /// The one place that ends every pending wait, run exactly once by DisposeAsync, CloseAsync or the end of the
    /// control loop, whichever comes first (OpenTransport.NET-archive#176). It stops the refresh timer, sets the end with a full fence, and
    /// fails the refresh waiting for its answer with the session's close code; the failed wait is observed at once.
    /// A refresh waiting for the gate ends on the cancel of the run token or, once it holds the gate, on the end.
    /// </summary>
    private void EndSession()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        _ = StopRefresh();
        while (_pendingRefreshes.TryDequeue(out var pending))
        {
            FailWait(pending.Wait, new SessionClosedException(EndedCode));
        }
    }

    // Stops the refresh timer for good and returns the auto refresh still running, if any.
    private Task? StopRefresh()
    {
        ITimer? timer;
        Task? running;
        lock (_scheduleGate)
        {
            _refreshStopped = true;
            timer = _refreshTimer;
            _refreshTimer = null;
            running = _autoRefresh;
        }

        timer?.Dispose();
        return running;
    }

    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReadControlFramesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A refresh waiting for REFRESHED or PROBLEM gets no answer now (OpenTransport.NET-archive#176).
            EndSession();
        }
    }

    private async Task ReadControlFramesAsync(CancellationToken cancellationToken)
    {
        // The loop reads until the stream ends, past a close it already saw, so a PROBLEM the server wrote before
        // its close is still handled (OpenTransport.NET-archive#176).
        while (!cancellationToken.IsCancellationRequested)
        {
            SessionFrame? frame;
            try
            {
                frame = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (frame is null)
            {
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            // A legal frame never closes the session here: a subscriber of the refresh events that throws
            // is the application's fault, not the peer's (OpenTransport.NET-archive#88); its exception is kept and the loop goes on.
            if (frame.Type is FrameType.Refreshed or FrameType.Problem)
            {
                if (!TryTakeRefreshAnswer(out var answered))
                {
                    // OT-SES-262: no REFRESH of ours awaits an answer (an anonymous session has none), so the frame is
                    // refused as frame-order, and no lifetime is applied and no event is raised.
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                if (frame.Type == FrameType.Refreshed)
                {
                    HandleRefreshed(frame, answered.Wait);
                }
                else
                {
                    HandleRefreshProblem(frame, answered.Wait);
                }

                continue;
            }

            switch (frame.Type)
            {
                case FrameType.Drain:
                    break;
                default:
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task AcceptPeerStreamsAsync(CancellationToken cancellationToken)
    {
        await foreach (
            var stream in _transport.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            _ = stream;
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }
    }

    private void HandleRefreshed(SessionFrame frame, TaskCompletionSource<TimeSpan> answered)
    {
        var reason = ProtocolCodec.ReadRefreshed(
            _transport.Codec,
            frame.Payload.Span,
            out var refreshed
        );
        if (
            reason != WireReason.None
            || refreshed is null
            || !RefreshSchedule.TryLifetime(refreshed.ExpiresInMicroseconds, out var lifetime)
        )
        {
            FailWait(answered, new SessionClosedException(SessionCloseCode.ProtocolViolation));
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        _refusalCount = 0;
        _forceNext = false;
        ApplyLifetime(lifetime);
        // The event runs first, as before. A subscriber that throws does not end the control loop (OpenTransport.NET-archive#88).
        RaiseCallback(() => AuthenticationRefreshed?.Invoke(lifetime));
        answered.TrySetResult(lifetime);
    }

    private void HandleRefreshProblem(SessionFrame frame, TaskCompletionSource<TimeSpan> answered)
    {
        var reason = ProtocolCodec.ReadProblem(
            _transport.Codec,
            frame.Payload.Span,
            out var problem
        );
        if (reason != WireReason.None || problem is null || !problem.HasAllowedStatus)
        {
            FailWait(answered, new SessionClosedException(SessionCloseCode.ProtocolViolation));
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        if (problem.Title == "stale-credential")
        {
            _forceNext = true;
        }

        if (problem.Title != "subject-changed")
        {
            _refusalCount++;
            if (_options.EnableAutoRefresh)
            {
                Schedule(RefreshSchedule.Backoff(_refusalCount));
            }
        }

        RaiseCallback(() => AuthenticationRefreshFailed?.Invoke(problem));
        FailWait(answered, new RefreshRefusedException($"REFRESH refused: {problem.Title}"));
    }

    private void ApplyLifetime(TimeSpan lifetime)
    {
        Volatile.Write(ref _lifetimeTicks, lifetime.Ticks);
        if (_options.EnableAutoRefresh && _tokens is not null)
        {
            Schedule(RefreshSchedule.Delay(lifetime, _options.RefreshBeforeExpiration));
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A refresh callback is application code: its exception is kept and raised by the next RefreshAuthenticationAsync or by DisposeAsync, so the control loop goes on reading (OpenTransport.NET-archive#88)."
    )]
    private void RaiseCallback(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            Keep(ex);
        }
    }

    // Fails a refresh wait and observes it at once: the refresh may have left before awaiting it (its provider was
    // still running when the session ended), and a call that does await it still gets the exception (OpenTransport.NET-archive#176).
    private static void FailWait(TaskCompletionSource<TimeSpan>? wait, Exception fault)
    {
        if (wait is not null && wait.TrySetException(fault))
        {
            _ = wait.Task.Exception;
        }
    }

    // Keeps the first fault nobody has taken yet; a later one before it is taken is not kept.
    private void Keep(Exception fault) =>
        Interlocked.CompareExchange(ref _callbackFault, ExceptionDispatchInfo.Capture(fault), null);

    private void Schedule(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        // A legal lifetime can put the refresh past the longest wait a timer takes (about 49 days): the
        // timer waits that long and re-arms for the rest (OpenTransport.NET-archive#88).
        var due = _options.TimeProvider.GetUtcNow() + delay;
        lock (_scheduleGate)
        {
            if (_refreshStopped)
            {
                return;
            }

            _refreshTimer?.Dispose();
            _refreshDue = due;
            _refreshTimer = _options.TimeProvider.CreateTimer(
                static state => ((SessionClient)state!).OnRefreshTimer(),
                this,
                delay > LongestTimerWait ? LongestTimerWait : delay,
                Timeout.InfiniteTimeSpan
            );
        }
    }

    private void OnRefreshTimer()
    {
        DateTimeOffset due;
        lock (_scheduleGate)
        {
            due = _refreshDue;
        }

        var rest = due - _options.TimeProvider.GetUtcNow();
        if (rest > TimeSpan.Zero)
        {
            Schedule(rest);
            return;
        }

        lock (_scheduleGate)
        {
            // A stopped client starts no refresh; DisposeAsync waits for the one it finds running.
            if (_refreshStopped)
            {
                return;
            }

            _autoRefresh = AutoRefreshAsync(_runCts.Token);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Nobody awaits the automatic refresh but DisposeAsync: a provider or transport failure is kept and raised by the next RefreshAuthenticationAsync or by DisposeAsync, never lost and never thrown past the loop (OpenTransport.NET-archive#88)."
    )]
    private async Task AutoRefreshAsync(CancellationToken cancellationToken)
    {
        // Yields first, so the task is stored before it runs and the timer thread never runs the refresh.
        await Task.Yield();
        try
        {
            // The core: a refresh callback's exception stays for the application's own call or DisposeAsync.
            await RefreshCoreAsync(automatic: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failure before the gate was taken (the wait for it, an anonymous session).
            KeepAutomaticFailure(ex);
        }
    }

    // The automatic refresh drops its own stop (a cancellation while the client is stopping), a refusal (reported by
    // AuthenticationRefreshFailed) and the end of the session (reported by every later call); any other failure of
    // the token provider or the transport is kept, as nobody awaits this refresh (OpenTransport.NET-archive#88).
    private void KeepAutomaticFailure(Exception failure)
    {
        if (
            (failure is OperationCanceledException && _runCts.IsCancellationRequested)
            || failure is RefreshRefusedException
            || failure is SessionClosedException
        )
        {
            return;
        }

        Keep(failure);
    }

    // A provider that returns null (a nullable-oblivious caller, or null!) would quietly make an anonymous session
    // and schedule refreshes with no credential; an anonymous client passes no provider at all (OpenTransport.NET-archive#171).
    private static async ValueTask<string> ProvideAsync(
        AccessTokenProvider tokens,
        bool forceRefresh,
        CancellationToken cancellationToken
    )
    {
        var token = await tokens(forceRefresh, cancellationToken).ConfigureAwait(false);
        return token
            ?? throw new InvalidOperationException(
                "The access token provider returned null; an anonymous session passes no provider."
            );
    }

    private async ValueTask SendRefreshAsync(
        AccessTokenProvider tokens,
        TaskCompletionSource<TimeSpan> wait,
        CancellationToken cancellationToken
    )
    {
        var token = await ProvideAsync(tokens, _forceNext, cancellationToken).ConfigureAwait(false);
        if (string.Equals(token, _lastToken, StringComparison.Ordinal))
        {
            token = await ProvideAsync(tokens, true, cancellationToken).ConfigureAwait(false);
            if (string.Equals(token, _lastToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The access token provider returned the token of the last REFRESH again when asked for a new one; a token is never sent twice (OT-SES-258)."
                );
            }
        }

        // The session may have ended while the provider ran: no REFRESH goes out (OpenTransport.NET-archive#176).
        if (_runCts.IsCancellationRequested || Volatile.Read(ref _ended) != 0)
        {
            throw new SessionClosedException(EndedCode);
        }

        // The caller can still stop the refresh here; once the write starts only the end of the session stops it.
        cancellationToken.ThrowIfCancellationRequested();

        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteRefresh(codec, output, new Refresh(token))
        );
        // Queued before the write, as the answer can be read before the write returns; a write that failed sent no
        // REFRESH, so its entry is marked unsent and takes no answer (OT-SES-262). The write follows the session, not the
        // caller: a caller that stops waiting must not abort a frame that may already be on the wire, which would
        // leave an answer that is still due without its entry. The end is read after the entry is queued: the enqueue is
        // a full fence (an interlocked operation), and EndSession sets the end with a full fence, then drains the queue,
        // so at least one side sees the other and the wait cannot be left pending (OpenTransport.NET-archive#176).
        var pending = new PendingRefresh(wait);
        _pendingRefreshes.Enqueue(pending);
        var written = false;
        try
        {
            if (Volatile.Read(ref _ended) != 0)
            {
                throw new SessionClosedException(EndedCode);
            }

            await WriteControlAsync(refresh, _runCts.Token).ConfigureAwait(false);
            written = true;
            _lastToken = token;
        }
        catch (Exception ex)
            when (ex is not SessionClosedException
                && (Volatile.Read(ref _ended) != 0 || _transport.CloseCode is not null)
            )
        {
            // The session ended while the REFRESH was written: the transport's failure is that end (OpenTransport.NET-archive#176), also
            // when the client is stopping and the transport fails with something other than its cancellation, so an
            // automatic refresh drops it instead of keeping it for DisposeAsync. The write does not follow the
            // caller's token, so a cancellation here is the session's.
            throw new SessionClosedException(EndedCode ?? _transport.CloseCode, ex);
        }
        finally
        {
            if (!written)
            {
                pending.MarkUnsent();
            }
        }
    }

    // OT-SES-262: a REFRESHED or a control PROBLEM answers the oldest REFRESH sent and not yet answered, and nothing else.
    // An entry whose caller stopped waiting is still due its answer; an entry whose write failed is not.
    private bool TryTakeRefreshAnswer([NotNullWhen(true)] out PendingRefresh? answered)
    {
        while (_pendingRefreshes.TryDequeue(out answered))
        {
            if (!answered.IsUnsent)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class PendingRefresh(TaskCompletionSource<TimeSpan> wait)
    {
        private int _unsent;

        internal TaskCompletionSource<TimeSpan> Wait { get; } = wait;

        internal bool IsUnsent => Volatile.Read(ref _unsent) != 0;

        internal void MarkUnsent() => Volatile.Write(ref _unsent, 1);
    }

    private async ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        await _controlWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transport.Control.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlWrite.Release();
        }
    }

    private async ValueTask<SessionFrame?> ReadControlAsync(CancellationToken cancellationToken)
    {
        var raw = await _transport.Control.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            _transport.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        if (reason != FrameReason.None || frame is null || consumed != raw.Length)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return null;
        }

        return frame;
    }

    private void OnDatagram(ReadOnlyMemory<byte> payload)
    {
        _ = payload;
        CloseFireAndForget(SessionCloseCode.ProtocolViolation);
    }

    private void CloseFireAndForget(SessionCloseCode code) =>
        _ = CloseAsync(code, CancellationToken.None).AsTask();

    private ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        _refreshTimer?.Dispose();
        return _transport.CloseAsync(code, cancellationToken);
    }
}

/// <summary>The server refused a <c>REFRESH</c> with a <c>PROBLEM</c>; <c>AuthenticationRefreshFailed</c> reported it.</summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Internal: only the client raises it, with the refusal text."
)]
internal sealed class RefreshRefusedException(string message) : InvalidOperationException(message);
