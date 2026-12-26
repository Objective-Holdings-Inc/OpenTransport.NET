using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// The server side of spec/session.md over an abstract duplex session: handshake, refresh in the order of OT-SES-252,
/// expiry plus grace, drain, and <c>OPEN</c> of operations. No OpenTransport.Quic dependency.
/// </summary>
public sealed partial class SessionServer : IAsyncDisposable
{
    private readonly IDuplexSession _transport;
    private readonly SessionOptions _options;
    private readonly ICredentialValidator _validator;
    private readonly IOperationCatalog _catalog;
    private readonly Func<
        SessionScopeContext,
        CancellationToken,
        ValueTask<SessionHandlerScope>
    >? _scopeFactory;
    private IOperationHandler? _handler;
    private SessionHandlerScope? _ownedScope;
    private List<Task>? _lateScopeDisposals;
    private readonly Dictionary<string, IRecordHub> _recordHubs;
    private readonly Dictionary<string, LiveStream> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _channelWaits = new(
        StringComparer.Ordinal
    );

    private readonly SemaphoreSlim _controlWrite = new(1, 1);
    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _refreshReceipts = [];
    private readonly List<LiveStream> _live = [];
    private readonly CancellationTokenSource _runCts = new();
    private CancellationToken _sessionToken;
    private SessionPrincipal? _principal;
    private HashSet<(string Subject, string Issuer)>? _revokedSubjects;
    private DateTimeOffset? _expiry;
    private ExpiryDeadline? _deadline;
    private DateTimeOffset? _lastAcceptedRefresh;
    private bool _ready;
    private bool _draining;
    private bool _anonymous;
    private bool _closing;
    private bool _channelWaitsEnded;
    private int _openOperations;
    private int _releasing;
    private ISessionBuffer _buffer;
    private IOpenTransportRateLimiter? _rateLimiter;
    private int _disposed;
    private long _expiryGeneration;

    // Bumped, under _gate, each time the session's principal is stored (the handshake and every accepted refresh), so
    // an open can tell that a refresh landed after it read the principal even when the validator returned the same
    // object (OT-SES-253).
    private long _principalVersion;
    private ITimer? _handshakeTimer;
    private ITimer? _expiryTimer;
    private TaskCompletionSource? _idle;
    private Task? _run;

    /// <summary>Builds a server for one duplex session.</summary>
    /// <param name="transport">The abstract duplex session. The WebTransport binding supplies one.</param>
    /// <param name="options">The options; <see cref="SessionOptions.Validate"/> runs here.</param>
    /// <param name="validator">The credential validator. The library never parses a token.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="handler">The application handler of an accepted <c>OPEN</c>; omit when tests only handshake.</param>
    /// <param name="recordHubs">Record operations this session drives. Omit when none are registered.</param>
    public SessionServer(
        IDuplexSession transport,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null
    )
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        _transport = transport;
        _options = options;
        _buffer = new LocalSessionBuffer(options.SessionBufferBytes);
        _rateLimiter = options.RateLimiter;
        _validator = validator;
        _catalog = catalog;
        _handler = handler;
        _recordHubs = new Dictionary<string, IRecordHub>(StringComparer.Ordinal);
        if (recordHubs is null)
        {
            return;
        }

        foreach (var hub in recordHubs)
        {
            ArgumentNullException.ThrowIfNull(hub);
            ArgumentException.ThrowIfNullOrEmpty(hub.OperationKey);
            if (!_recordHubs.TryAdd(hub.OperationKey, hub))
            {
                throw new ArgumentException(
                    "Two record hubs use the same operation key.",
                    nameof(recordHubs)
                );
            }
        }
    }

    /// <summary>
    /// Builds a server for one duplex session whose handler scope is created asynchronously after
    /// authentication completes (OT-SES-600). The server owns and disposes the created scope.
    /// </summary>
    /// <param name="transport">The abstract duplex session.</param>
    /// <param name="options">The options; <see cref="SessionOptions.Validate"/> runs here.</param>
    /// <param name="validator">The credential validator. The library never parses a token.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs, refresh hook, and owner of this session after authentication completes.
    /// </param>
    public SessionServer(
        IDuplexSession transport,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory
    )
        : this(transport, options, validator, catalog, handler: null, recordHubs: null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    /// Counts this session's queued sends on <paramref name="buffer"/>, the same cap the transport uses for
    /// bytes it has received and bytes a write still holds (OT-SES-950). Call before <see cref="Start"/>.
    /// </summary>
    internal void UseSessionBuffer(ISessionBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException(
                    "The session buffer is shared before the server starts."
                );
            }

            _buffer = buffer;
        }
    }

    /// <summary>
    /// Attaches a per-call rate limiter resolved by the hosting binding (for example from DI) when
    /// <see cref="SessionOptions.RateLimiter"/> was left unset. Call before <see cref="Start"/>.
    /// </summary>
    internal void UseRateLimiter(IOpenTransportRateLimiter rateLimiter)
    {
        ArgumentNullException.ThrowIfNull(rateLimiter);
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException(
                    "The rate limiter is attached before the server starts."
                );
            }

            _rateLimiter = rateLimiter;
        }
    }

    /// <summary>
    /// The principal after a successful <c>AUTHENTICATE</c> or <c>REFRESH</c>; <see langword="null"/> before readiness
    /// and for an anonymous session (OT-SES-226). An accepted <c>REFRESH</c> stores the new principal here before
    /// <c>REFRESHED</c> is written and before <see cref="SessionOptions.OnCredentialRefreshed"/> runs.
    /// </summary>
    public SessionPrincipal? Principal
    {
        get
        {
            lock (_gate)
            {
                return _principal;
            }
        }
    }

    /// <summary>The capped credential expiry, or <see langword="null"/> before readiness.</summary>
    public DateTimeOffset? Expiry
    {
        get
        {
            lock (_gate)
            {
                return _expiry;
            }
        }
    }

    /// <summary>
    /// Whether the server has accepted the credential: true from the moment it hands <c>AUTHENTICATED</c> to the control
    /// stream. A stream that arrives before is reset <c>refused</c>; one that arrives after is not read before that write
    /// has completed (OT-SES-223).
    /// </summary>
    public bool IsReady
    {
        get
        {
            lock (_gate)
            {
                return _ready;
            }
        }
    }

    /// <summary>The close code when the session has closed.</summary>
    public SessionCloseCode? CloseCode => _transport.CloseCode;

    // Completes when the write of AUTHENTICATED has completed. An operation stream is not read before (OT-SES-223).
    private readonly TaskCompletionSource _authenticatedWritten = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>
    /// Tests block here after an expiry callback has captured its generation and before that callback
    /// commits the close. Production leaves it null.
    /// </summary>
    internal Action? BeforeExpiryCommit;

    /// <summary>
    /// Tests observe the refresh store. The argument is false when the session was already closing, so the
    /// refresh did not replace the expiry. Production leaves it null.
    /// </summary>
    internal Action<bool>? AfterRefreshLocked;

    /// <summary>
    /// Tests hold a re-judge after it decided the stream is live and before it enters the stream. The callback may
    /// block. Production leaves it null.
    /// </summary>
    internal Action? BeforeRejudgeEntry;

    /// <summary>
    /// Tests hold an operation stream after it read the principal and before it joins the re-judge's set, so a
    /// refresh can store in between. The callback may block. Production leaves it null.
    /// </summary>
    internal Action? BeforeLiveJoin;

    /// <summary>
    /// Tests observe that a re-judge has armed its deadline and is about to wait. Production leaves it null.
    /// </summary>
    internal Action? OnRejudgeWaiting;

    /// <summary>
    /// Tests observe that an operation stream has armed the 10 s <c>OPEN</c> deadline and is about to read.
    /// Production leaves it null.
    /// </summary>
    internal Action? OnOpenDeadlineArmed;

    /// <summary>
    /// Tests hold the accept loop after it took the time of a stream and before the task that reads its <c>OPEN</c>
    /// starts, as a starved thread pool does. The callback may block. Production leaves it null.
    /// </summary>
    internal Action? BeforeOperationStart;

    /// <summary>Tests observe that a re-judge entry has left its gate. Production leaves it null.</summary>
    internal Action? OnRejudgeFinished;

    /// <summary>
    /// Tests observe that the terminal <c>PROBLEM</c> write is about to wait on the stream. The callback must not
    /// block or take the write lock. Production leaves it null.
    /// </summary>
    internal Action? OnTerminalWriteWaiting;

    /// <summary>Tests wait until a client channel's operation task has left the session. Production leaves it null.</summary>
    internal TaskCompletionSource? ChannelEnded;

    /// <summary>
    /// Tests hold the next operation stream's first write without observing cancellation, so a queue can fill
    /// while that write has the stream. Production leaves it null. The test releases it, including on failure.
    /// </summary>
    internal TaskCompletionSource? BlockNextOperationWrite;

    /// <summary>
    /// Tests run after a record publish has chosen its streams and before it offers, so the stream can end in
    /// between. Production leaves it null. The callback must not take the session lock.
    /// </summary>
    internal Action? AfterRecordPublishScan;

    /// <summary>
    /// Tests observe that a record stream's outbox was closed and released. Production leaves it null.
    /// The callback must not take the session lock.
    /// </summary>
    internal Action? RecordStreamReleased;

    /// <summary>Tests observe that the bound of a stream a finished call still holds was armed. Production leaves it null.</summary>
    internal Action? HeldBoundArmed;

    /// <summary>
    /// Tests run after <c>RunOperationAsync</c> sees the stream not ended and before <c>TryClaimIdleTerminal</c> runs,
    /// so a concurrent direct-stream <c>END</c> can flip <c>HandlerEnded</c> in between. Production leaves it null.
    /// </summary>
    internal Action? BeforeIdleTerminalClaim;

    /// <summary>
    /// Tests run after <see cref="DisposeAsync"/> marks <c>_disposed</c> under <c>_gate</c> and before it cancels
    /// <c>_runCts</c>. Production leaves it null. The callback must not take the session lock.
    /// </summary>
    internal Action? BeforeDisposeCancel;

    /// <summary>
    /// Tests observe that the held write has entered. Production leaves it null. Copied onto the next stream only.
    /// </summary>
    internal TaskCompletionSource? OperationWriteEntered;

    /// <summary>Operation streams still running; tests assert the set does not retain finished calls.</summary>
    internal int LiveCount
    {
        get
        {
            lock (_gate)
            {
                return _live.Count;
            }
        }
    }

    /// <summary>Streams reserved against the operation cap, including those still reading <c>OPEN</c>.</summary>
    internal int OpenOperations
    {
        get
        {
            lock (_gate)
            {
                return _openOperations;
            }
        }
    }

    /// <summary>Transport streams of finished calls that are being released; they count with the cap (OT-SES-951).</summary>
    internal int ReleasingStreams
    {
        get
        {
            lock (_gate)
            {
                return _releasing;
            }
        }
    }

    /// <summary>Runs the handshake, then the control loop, until the session closes.</summary>
    /// <param name="cancellationToken">Cancels the run.</param>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _runCts.Token
        );
        _transport.DatagramReceived += OnDatagram;
        _sessionToken = linked.Token;
        var accept = AcceptLoopAsync(linked.Token);
        var peerClose = WatchPeerCloseAsync();
        try
        {
            await HandshakeAsync(linked.Token).ConfigureAwait(false);
            if (_transport.CloseCode is not null)
            {
                return;
            }

            if (Volatile.Read(ref _disposed) != 0 || linked.IsCancellationRequested)
            {
                if (!_closing)
                {
                    await CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            await ControlLoopAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (_transport.CloseCode is null && !_closing)
            {
                await CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // A control write failed while the run token was not cancelled (for example, a peer
            // aborted the control stream). Close the transport so the session slot is released.
            if (_transport.CloseCode is null && !_closing)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                _transport.DatagramReceived -= OnDatagram;
                EndChannelWaits();
                await linked.CancelAsync().ConfigureAwait(false);

                // The run token is cancelled before the accept loop is awaited, so that a transport failure of the
                // accept loop cannot leave the watch of the peer's close pending.
                try
                {
                    await _runCts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Dispose already released the source.
                }

                try
                {
                    await accept.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The accept loop ends with the session.
                }

                await peerClose.ConfigureAwait(false);
            }
            finally
            {
                StopTimers();
            }
        }
    }

    /// <summary>
    /// A peer close ends every stream without waiting for the control loop to notice (OT-SES-241).
    /// </summary>
    private async Task WatchPeerCloseAsync()
    {
        try
        {
            var stop = Task.Delay(Timeout.InfiniteTimeSpan, _runCts.Token);
            var finished = await Task.WhenAny(_transport.WhenClosed, stop).ConfigureAwait(false);
            if (!ReferenceEquals(finished, _transport.WhenClosed))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Dispose already released the source.
        }
    }

    /// <summary>Starts <see cref="RunAsync"/> on the thread pool.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed != 0 || _closing || _run is not null)
            {
                return;
            }

            _run = Task.Run(() => RunAsync(_runCts.Token));
        }
    }

    /// <summary>Writes <c>DRAIN</c>, refuses new operation streams, then closes <c>going-away</c> (OT-SES-230).</summary>
    /// <param name="cancellationToken">Cancels the drain write. A close whose token is cancelled still ends the run; the transport is then left for the host to close.</param>
    public async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        Task idle;
        lock (_gate)
        {
            _draining = true;
            EndChannelWaitsLocked();
            if (_openOperations == 0)
            {
                idle = Task.CompletedTask;
            }
            else
            {
                _idle = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                idle = _idle.Task;
            }
        }

        try
        {
            await WriteControlAsync(FrameBytes.Encode(SessionFrame.Drain), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The control stream write failed (for example, the peer aborted the control stream);
            // the mandatory drain idle wait and going-away close below still run.
        }

        if (!idle.IsCompleted)
        {
            var deadline = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            using var timer = _options.TimeProvider.CreateTimer(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                deadline,
                _options.DrainDeadline,
                Timeout.InfiniteTimeSpan
            );
            using var linked = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                deadline
            );
            await Task.WhenAny(idle, deadline.Task).ConfigureAwait(false);
        }

        await CloseAsync(SessionCloseCode.GoingAway, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes at once as <c>auth-expired</c> (OT-SES-225 revocation).</summary>
    /// <param name="cancellationToken">Cancels the close. A close whose token is cancelled still ends the run; the transport is then left for the host to close.</param>
    public ValueTask RevokeAsync(CancellationToken cancellationToken) =>
        CloseAsync(SessionCloseCode.AuthExpired, cancellationToken);

    /// <summary>
    /// Whether this session is ready, non-anonymous, not closing or closed, and matches
    /// <paramref name="subject"/> and <paramref name="issuer"/> (ordinal, OT-SES-252 check 3).
    /// </summary>
    internal bool MatchesActiveSubject(string subject, string issuer)
    {
        lock (_gate)
        {
            return _disposed == 0
                && !_closing
                && !_anonymous
                && _ready
                && _transport.CloseCode is null
                && _principal is not null
                && _principal.MatchesSubject(subject, issuer);
        }
    }

    /// <summary>
    /// Atomically checks this session against a subject revocation. If the session is ready and matches,
    /// marks it closing and returns <see langword="true"/> so the caller must close it <c>auth-expired</c>.
    /// If the handshake has not finished yet, records the subject so committing readiness closes it
    /// <c>auth-expired</c> instead of becoming ready (OT-SES-225). Already closing or closed sessions,
    /// non-matching sessions, and anonymous sessions return <see langword="false"/>.
    /// </summary>
    internal bool TryMarkRevokedOrPending(string subject, string issuer)
    {
        lock (_gate)
        {
            if (_disposed != 0 || _closing || _transport.CloseCode is not null)
            {
                return false;
            }

            if (_ready)
            {
                if (
                    !_anonymous
                    && _principal is not null
                    && _principal.MatchesSubject(subject, issuer)
                )
                {
                    _closing = true;
                    EndChannelWaitsLocked();
                    return true;
                }

                return false;
            }

            _revokedSubjects ??= [];
            _revokedSubjects.Add((subject, issuer));
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Task? run;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            _revokedSubjects = null;
            EndChannelWaitsLocked();
            run = _run;
        }

        BeforeDisposeCancel?.Invoke();
        await _runCts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (run is not null)
            {
                try
                {
                    await run.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The run ends with dispose.
                }
            }
        }
        finally
        {
            StopTimers();
            SessionHandlerScope? ownedScope;
            Task[]? lateDisposals;
            lock (_gate)
            {
                ownedScope = _ownedScope;
                _ownedScope = null;
                lateDisposals =
                    _lateScopeDisposals is { Count: > 0 } ? [.. _lateScopeDisposals] : null;
                _lateScopeDisposals = null;
            }

            try
            {
                if (ownedScope is not null)
                {
                    await ownedScope.DisposeAsync().ConfigureAwait(false);
                }

                if (lateDisposals is not null)
                {
                    await Task.WhenAll(lateDisposals).ConfigureAwait(false);
                }
            }
            finally
            {
                _controlWrite.Dispose();
                _runCts.Dispose();
            }
        }
    }

    /// <summary>
    /// Marks the session closing and disposes its timers under the lock, so an expiry callback that is inside the lock
    /// has armed its timer before this and the timer is disposed here, and one that enters after finds the session
    /// closing and arms none, as a refresh that stores after it (OT-SES-225). A session whose run ended without a
    /// close of its own (the peer closed, or the run failed) must not keep a timer that re-arms for the rest of its
    /// credential.
    /// </summary>
    private void StopTimers()
    {
        lock (_gate)
        {
            _closing = true;
            _revokedSubjects = null;
            _handshakeTimer?.Dispose();
            _expiryTimer?.Dispose();
        }
    }

    /// <summary>
    /// Waits for application work inside <paramref name="deadline"/>. True means the work finished and
    /// <paramref name="work"/> holds its result. False means the session is closing, or the deadline passed or the
    /// work threw: the session is closed <c>internal-error</c> (code name only), the result is never read and a
    /// later completion is observed and dropped (OT-SES-222 for <c>AUTHENTICATE</c>, OT-SES-261 for <c>REFRESH</c>).
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-222 and OT-SES-261 bound application credential work. Expiry or any throw closes internal-error and the text is not a wire value. A result that arrives later is not applied."
    )]
    private async Task<bool> CompletesWithinDeadlineAsync(
        Task work,
        CancellationToken deadline,
        CancellationToken sessionToken
    )
    {
        try
        {
            await work.WaitAsync(deadline).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
        {
            Observe(work);
            return false;
        }
        catch (Exception)
        {
            Observe(work);
            if (_transport.CloseCode is null)
            {
                await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return false;
        }
    }

    private static void Observe(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private void ObserveAndDisposeLateScope(Task<SessionHandlerScope> task)
    {
        var tracking = DisposeLateScopeAsync(task);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                Observe(tracking);
                return;
            }

            _lateScopeDisposals ??= [];
            _lateScopeDisposals.Add(tracking);
        }

        _ = tracking.ContinueWith(
            static (completed, state) =>
            {
                var self = (SessionServer)state!;
                lock (self._gate)
                {
                    self._lateScopeDisposals?.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A late scope disposal runs after the handshake timed out; failures are observed without crashing the process."
    )]
    private static async Task DisposeLateScopeAsync(Task<SessionHandlerScope> task)
    {
        try
        {
            var scope = await task.ConfigureAwait(false);
            if (scope is not null)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Observed so the late scope cannot surface an unobserved exception.
        }
    }

    private static bool TryCollectRecordHubs(
        IReadOnlyList<IRecordHub>? recordHubs,
        out Dictionary<string, IRecordHub> map
    )
    {
        map = new Dictionary<string, IRecordHub>(StringComparer.Ordinal);
        if (recordHubs is null)
        {
            return true;
        }

        foreach (var hub in recordHubs)
        {
            if (
                hub is null
                || string.IsNullOrEmpty(hub.OperationKey)
                || !map.TryAdd(hub.OperationKey, hub)
            )
            {
                return false;
            }
        }

        return true;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failing scope attach closes the session internal-error and disposes the scope; the exception text is not a wire value."
    )]
    private bool TryAttachScope(SessionHandlerScope scope)
    {
        if (scope.Attach is null)
        {
            return true;
        }

        try
        {
            scope.Attach(this);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var handshakeGate = new object();
        var handshakeDisposed = false;
        _handshakeTimer = _options.TimeProvider.CreateTimer(
            _ =>
            {
                lock (handshakeGate)
                {
                    if (!handshakeDisposed)
                    {
                        handshakeCts.Cancel();
                    }
                }
            },
            state: null,
            _options.HandshakeTimeout,
            Timeout.InfiniteTimeSpan
        );
        try
        {
            var first = await ReadControlAsync(handshakeCts.Token).ConfigureAwait(false);
            if (first is null)
            {
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (first.Type != FrameType.Hello)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var helloReason = ProtocolCodec.ReadHello(
                _transport.Codec,
                first.Payload.Span,
                out var hello
            );
            if (helloReason != WireReason.None || hello is null || !hello.IsVersionWellFormed)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var versionMismatch = hello.Major != CatalogVersion.Major(_catalog.Version);
            var serverHello = FrameBytes.Encode(
                FrameType.Hello,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteHello(codec, output, new Hello(_catalog.Version))
            );
            try
            {
                await WriteControlAsync(serverHello, handshakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (versionMismatch && !handshakeCts.IsCancellationRequested)
            {
                // The control stream write failed; the mandatory version-mismatch close below still runs.
            }

            if (versionMismatch)
            {
                await CloseAsync(SessionCloseCode.VersionMismatch, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var second = await ReadControlAsync(handshakeCts.Token).ConfigureAwait(false);
            if (second is null)
            {
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (second.Type != FrameType.Authenticate)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var authReason = ProtocolCodec.ReadAuthenticate(
                _transport.Codec,
                second.Payload.Span,
                out var authenticate
            );
            if (authReason != WireReason.None || authenticate is null)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var token = authenticate.Token;
            if (token is not null && !ProtocolText.IsTokenWellFormed(token))
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var acceptedTimestamp = _options.TimeProvider.GetTimestamp();
            var now = _options.TimeProvider.GetUtcNow();
            SessionPrincipal? principal;
            DateTimeOffset expiry = default;
            if (token is null)
            {
                // OT-SES-226: an anonymous session only when the server opted in. It has no principal, the
                // validator is not asked (nothing it returns may become the principal), and its expiry is the cap
                // from the moment of the send (below), so that expiresIn is the cap itself.
                if (!_options.AllowAnonymous)
                {
                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                    return;
                }

                principal = null;
            }
            else
            {
                // Like the refresh validation (OT-SES-261), the validator runs on the thread pool: one that blocks
                // its caller or throws before it returns a task still leaves the control loop at the handshake budget.
                var validating = Task.Run(
                    () => _validator.ValidateAsync(token, now, handshakeCts.Token).AsTask(),
                    CancellationToken.None
                );
                if (
                    !await CompletesWithinDeadlineAsync(
                            validating,
                            handshakeCts.Token,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    return;
                }

                var validation = await validating.ConfigureAwait(false);

                if (!validation.Accepted || validation.Principal is null)
                {
                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                    return;
                }

                principal = validation.Principal;
                expiry = CredentialExpiry.Cap(
                    now,
                    validation.Expiry,
                    _options.MaximumCredentialLifetime
                );
                if (!CredentialExpiry.IsLaterThan(expiry, now))
                {
                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                    return;
                }
            }

            if (_options.HoldAuthentication is not null)
            {
                using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(
                    handshakeCts.Token
                );
                var peek = ReadControlAsync(peekCts.Token).AsTask();
                var held = _options.HoldAuthentication.WaitAsync(handshakeCts.Token);
                _ = await Task.WhenAny(held, peek).ConfigureAwait(false);
                if (peek.IsCompleted)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                await peekCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await peek.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The peek is abandoned so the control loop owns the next read.
                }

                await held.ConfigureAwait(false);
            }

            SessionHandlerScope? createdScope = null;
            Dictionary<string, IRecordHub>? scopedRecordHubs = null;
            if (_scopeFactory is not null)
            {
                var preScopeClosing = false;
                var preScopeRevoked = false;
                lock (_gate)
                {
                    if (_disposed != 0 || _closing)
                    {
                        _revokedSubjects = null;
                        preScopeClosing = true;
                    }
                    else if (
                        principal is not null
                        && _revokedSubjects is not null
                        && _revokedSubjects.Contains((principal.Subject, principal.Issuer))
                    )
                    {
                        _revokedSubjects = null;
                        _closing = true;
                        EndChannelWaitsLocked();
                        preScopeRevoked = true;
                    }
                }

                if (preScopeClosing)
                {
                    return;
                }

                if (preScopeRevoked)
                {
                    await CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                var scopeContext = new SessionScopeContext(
                    principal,
                    _transport.Transport,
                    _transport.Codec,
                    _transport.RemoteAddress
                );
                var scopeTask = Task.Run(
                    () => _scopeFactory(scopeContext, handshakeCts.Token).AsTask(),
                    CancellationToken.None
                );
                if (
                    !await CompletesWithinDeadlineAsync(
                            scopeTask,
                            handshakeCts.Token,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    ObserveAndDisposeLateScope(scopeTask);
                    return;
                }

                createdScope = await scopeTask.ConfigureAwait(false);
                if (createdScope is null)
                {
                    await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                if (
                    !TryCollectRecordHubs(createdScope.RecordHubs, out scopedRecordHubs)
                    || !TryAttachScope(createdScope)
                )
                {
                    try
                    {
                        await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        await createdScope.DisposeAsync().ConfigureAwait(false);
                    }

                    return;
                }
            }

            // The monotonic reading comes first, so the deadline is never later than the lifetime that is sent.
            var startedAt = _options.TimeProvider.GetTimestamp();
            now = _options.TimeProvider.GetUtcNow();
            if (token is null)
            {
                // OT-SES-226: the cap of an anonymous session counts from the send.
                acceptedTimestamp = startedAt;
                expiry = CredentialExpiry.Cap(now, null, _options.MaximumCredentialLifetime);
            }

            var left = LifetimeLeft(expiry, now, acceptedTimestamp, startedAt);
            if (left < TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond))
            {
                try
                {
                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (createdScope is not null)
                    {
                        await createdScope.DisposeAsync().ConfigureAwait(false);
                    }
                }

                return;
            }

            var alreadyClosing = false;
            var revokedDuringHandshake = false;
            lock (_gate)
            {
                if (_disposed != 0 || _closing)
                {
                    _revokedSubjects = null;
                    alreadyClosing = true;
                }
                else if (
                    principal is not null
                    && _revokedSubjects is not null
                    && _revokedSubjects.Contains((principal.Subject, principal.Issuer))
                )
                {
                    _revokedSubjects = null;
                    _closing = true;
                    EndChannelWaitsLocked();
                    revokedDuringHandshake = true;
                }
                else
                {
                    if (createdScope is not null)
                    {
                        _ownedScope = createdScope;
                        _handler = createdScope.Handler;
                        if (scopedRecordHubs is not null)
                        {
                            foreach (var entry in scopedRecordHubs)
                            {
                                _recordHubs[entry.Key] = entry.Value;
                            }
                        }
                    }

                    _revokedSubjects = null;
                    _principal = principal;
                    _principalVersion++;
                    _expiry = expiry;
                    _anonymous = principal is null;
                    _ready = true;

                    // The expiry timer runs from here: the write of AUTHENTICATED below ends only when the peer lets
                    // it, and a session must not outlive its credential while the peer holds that write (OT-SES-225).
                    // Streams are not served yet: they wait for the write (OT-SES-223).
                    ScheduleExpiry(new ExpiryDeadline(startedAt, left + _options.ExpiryGrace));
                }
            }

            if (alreadyClosing)
            {
                if (createdScope is not null)
                {
                    await createdScope.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }

            if (revokedDuringHandshake)
            {
                try
                {
                    await CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (createdScope is not null)
                    {
                        await createdScope.DisposeAsync().ConfigureAwait(false);
                    }
                }

                return;
            }

            var microseconds = left.Ticks / TimeSpan.TicksPerMicrosecond;
            var authenticated = FrameBytes.Encode(
                FrameType.Authenticated,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticated(codec, output, new Authenticated(microseconds))
            );
            _handshakeTimer?.Dispose();
            _handshakeTimer = null;
            await WriteControlAsync(authenticated, cancellationToken).ConfigureAwait(false);
            _authenticatedWritten.TrySetResult();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await CloseAsync(SessionCloseCode.HandshakeTimeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _handshakeTimer?.Dispose();
            _handshakeTimer = null;
            lock (handshakeGate)
            {
                handshakeDisposed = true;
            }
        }
    }

    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _transport.CloseCode is null)
        {
            SessionFrame? frame;
            try
            {
                frame = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A started control frame that does not finish is a control-stream fault (OT-SES-202),
                // not a stream reset. The binding closes here when it owns the deadline.
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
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

            switch (frame.Type)
            {
                case FrameType.Refresh:
                    await HandleRefreshAsync(frame, cancellationToken).ConfigureAwait(false);
                    break;
                case FrameType.Authenticate:
                case FrameType.Hello:
                case FrameType.Message:
                case FrameType.Open:
                case FrameType.End:
                case FrameType.Push:
                case FrameType.Drain:
                case FrameType.Authenticated:
                case FrameType.Refreshed:
                case FrameType.Problem:
                case FrameType.Reset:
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                default:
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task HandleRefreshAsync(SessionFrame frame, CancellationToken cancellationToken)
    {
        bool anonymous;
        lock (_gate)
        {
            anonymous = _anonymous;
        }

        if (!_ready || anonymous)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        var receivedTimestamp = _options.TimeProvider.GetTimestamp();
        var now = _options.TimeProvider.GetUtcNow();
        var flooded = false;
        lock (_gate)
        {
            _refreshReceipts.Add(now);
            var window = TimeSpan.FromSeconds(SessionLimits.RefreshFloodWindowSeconds);
            _refreshReceipts.RemoveAll(at => now - at > window);
            flooded = _refreshReceipts.Count > SessionLimits.RefreshFloodCount;
        }

        if (flooded)
        {
            await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        var refreshReason = ProtocolCodec.ReadRefresh(
            _transport.Codec,
            frame.Payload.Span,
            out var refresh
        );
        if (
            refreshReason != WireReason.None
            || refresh is null
            || !ProtocolText.IsTokenWellFormed(refresh.Token)
        )
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        DateTimeOffset? lastAccepted;
        DateTimeOffset? currentExpiry;
        SessionPrincipal? current;
        lock (_gate)
        {
            lastAccepted = _lastAcceptedRefresh;
            currentExpiry = _expiry;
            current = _principal;
        }

        if (
            lastAccepted is { } last
            && now - last < TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds)
        )
        {
            await WriteProblemAsync(ProblemCodes.TooManyCalls, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // OT-SES-261: one deadline from the start of step 2 covers the validation and the policy hook of step 5.
        // Both run on the thread pool, so a validator or hook that blocks its caller or ignores the token still
        // leaves the control loop at the deadline.
        using var deadlineSource = new CancellationTokenSource(
            _options.RefreshValidationDeadline,
            _options.TimeProvider
        );
        using var deadlineLink = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineSource.Token
        );
        var deadline = deadlineLink.Token;
        var validating = Task.Run(
            () => _validator.ValidateAsync(refresh.Token, now, deadline).AsTask(),
            CancellationToken.None
        );
        if (
            !await CompletesWithinDeadlineAsync(validating, deadline, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return;
        }

        var validation = await validating.ConfigureAwait(false);

        var nextExpiry = CredentialExpiry.Cap(
            now,
            validation.Expiry,
            _options.MaximumCredentialLifetime
        );
        var incoming = validation.Principal;
        if (
            !validation.Accepted
            || incoming is null
            || !CredentialExpiry.IsLaterThan(nextExpiry, now)
        )
        {
            await WriteProblemAsync(ProblemCodes.Unauthenticated, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (current is null || !incoming.SameSubject(current))
        {
            try
            {
                await WriteProblemAsync(ProblemCodes.SubjectChanged, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The control stream write failed (for example, the peer aborted the control stream);
                // the mandatory subject-changed close below still runs.
            }

            await CloseAsync(SessionCloseCode.SubjectChanged, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (currentExpiry is { } sessionExpiry && nextExpiry <= sessionExpiry)
        {
            await WriteProblemAsync(ProblemCodes.StaleCredential, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var policy = _options.RefreshPolicy;
        var judging = Task.Run(() => policy.Accept(current, incoming), CancellationToken.None);
        if (
            !await CompletesWithinDeadlineAsync(judging, deadline, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return;
        }

        var accepted = await judging.ConfigureAwait(false);

        // The deadline stops mattering once step 5 has answered; the REFRESHED write and the re-judge have their own bounds.
        deadlineLink.Dispose();
        deadlineSource.Dispose();

        if (!accepted)
        {
            await WriteProblemAsync(ProblemCodes.Forbidden, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // OT-SES-224: expiresIn is the lifetime left at the send, and the validator and the policy hook have used part
        // of the interval since the receipt, as the wait for the hold does in the handshake. The clock is read again;
        // a token that has no microsecond left is refused instead of written as an expiresIn of zero.
        var sentTimestamp = _options.TimeProvider.GetTimestamp();
        var sentAt = _options.TimeProvider.GetUtcNow();
        var left = LifetimeLeft(nextExpiry, sentAt, receivedTimestamp, sentTimestamp);
        if (left < TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond))
        {
            await WriteProblemAsync(ProblemCodes.Unauthenticated, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var stored = false;
        LiveStream[] live = [];
        lock (_gate)
        {
            // The expiry callback commits _closing under this same lock. A refresh that arrives after
            // that mark is a closed session (OT-SES-225); one that stores first bumps the generation
            // so the callback that already captured the old generation does not close.
            if (!_closing)
            {
                _principal = incoming;
                _principalVersion++;
                _expiry = nextExpiry;
                _lastAcceptedRefresh = now;
                live = [.. _live];
                ScheduleExpiry(new ExpiryDeadline(sentTimestamp, left + _options.ExpiryGrace));
                stored = true;
            }
        }

        AfterRefreshLocked?.Invoke(stored);
        if (!stored)
        {
            return;
        }

        var microseconds = left.Ticks / TimeSpan.TicksPerMicrosecond;
        var refreshed = FrameBytes.Encode(
            FrameType.Refreshed,
            _transport.Codec,
            (codec, output) =>
                ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(microseconds))
        );
        await WriteControlAsync(refreshed, cancellationToken).ConfigureAwait(false);
        // The hook is informative (appendix A). OT-SES-260: a throw does not undo the credential.
        // The re-judge of OT-SES-253 still runs, then the session closes internal-error with the
        // code name only. Closing first would skip the stream PROBLEM (OT-SES-241); a control
        // PROBLEM after REFRESHED would be a second answer (OT-SES-251).
        var hookFailed = InvokeRefreshedHook(incoming);
        Func<SessionScopeContext, CancellationToken, ValueTask>? scopeRefresh;
        lock (_gate)
        {
            scopeRefresh = _ownedScope?.OnCredentialRefreshed;
        }

        if (
            scopeRefresh is not null
            && await InvokeScopeRefreshedAsync(scopeRefresh, incoming, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            hookFailed = true;
        }

        await RejudgeLiveAsync(live, incoming, cancellationToken).ConfigureAwait(false);
        if (hookFailed)
        {
            await CloseAsync(SessionCloseCode.InternalError, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-260: every throw or timeout from the scope refresh hook is an internal-error after the re-judge; the exception text is not a wire value."
    )]
    private async ValueTask<bool> InvokeScopeRefreshedAsync(
        Func<SessionScopeContext, CancellationToken, ValueTask> scopeRefresh,
        SessionPrincipal incoming,
        CancellationToken cancellationToken
    )
    {
        using var deadlineSource = new CancellationTokenSource(
            _options.RefreshValidationDeadline,
            _options.TimeProvider
        );
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineSource.Token
        );
        var refreshContext = new SessionScopeContext(
            incoming,
            _transport.Transport,
            _transport.Codec,
            _transport.RemoteAddress
        );
        var work = Task.Run(
            () => scopeRefresh(refreshContext, linked.Token).AsTask(),
            CancellationToken.None
        );
        try
        {
            await work.WaitAsync(linked.Token).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Observe(work);
            throw;
        }
        catch (Exception)
        {
            Observe(work);
            return true;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-260: every throw from the application hook is an internal-error after the re-judge; the exception text is not a wire value."
    )]
    private bool InvokeRefreshedHook(SessionPrincipal incoming)
    {
        var hook = _options.OnCredentialRefreshed;
        if (hook is null)
        {
            return false;
        }

        try
        {
            hook(incoming);
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-259, OT-SES-253: the re-judge of one stream ends on its own. A transport that failed an ending (a reset that throws) must not skip the streams after it, so the failure is observed here, the exception text is not a wire value, and the session closes internal-error after the last stream."
    )]
    private async Task RejudgeLiveAsync(
        IReadOnlyList<LiveStream> live,
        SessionPrincipal next,
        CancellationToken cancellationToken
    )
    {
        var failed = false;
        foreach (var stream in live)
        {
            bool stillLive;
            lock (_gate)
            {
                stillLive = _live.Contains(stream);
            }

            if (!stillLive || !stream.Descriptor.IsLongLived || stream.ServerEnded)
            {
                continue;
            }

            bool checkRead;
            var runAuthorizer = !ReferenceEquals(
                _options.Authorizer,
                DefaultOpenTransportAuthorizer.Instance
            );
            if (runAuthorizer)
            {
                checkRead = stream.RecordHub is not null && stream.RecordId is Guid;
            }
            else if (stream.Descriptor.Roles is { } required && !next.HoldsAny(required))
            {
                checkRead = false;
            }
            else if (stream.RecordHub is not null && stream.RecordId is Guid)
            {
                checkRead = true;
            }
            else
            {
                continue;
            }

            try
            {
                await RejudgeOneAsync(stream, next, checkRead, runAuthorizer, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                failed = true;
            }
        }

        if (failed)
        {
            // A stream whose ending the transport refused may still be open for a principal that lost it. Every other
            // stream has been judged; the session ends, since no other ending reaches that stream.
            await CloseAsync(SessionCloseCode.InternalError, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // The one deadline of the re-judge of a stream (OT-SES-259): it cancels `bound` when it passes.
    private ITimer ArmRejudgeDeadline(CancellationTokenSource bound) =>
        _options.TimeProvider.CreateTimer(
            static state =>
            {
                try
                {
                    ((CancellationTokenSource)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The wait already finished and disposed the source.
                }
            },
            bound,
            _options.RejudgeDeadline,
            Timeout.InfiniteTimeSpan
        );

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-259: Authorizer.AuthorizeAsync and MayRead share the one re-judge deadline. A throw or the deadline resets internal-error and the exception text is not a wire value."
    )]
    private async Task RejudgeOneAsync(
        LiveStream stream,
        SessionPrincipal next,
        bool checkRead,
        bool runAuthorizer,
        CancellationToken cancellationToken
    )
    {
        BeforeRejudgeEntry?.Invoke();
        if (!stream.TryAddUser())
        {
            return;
        }

        var holdLock = false;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var timer = ArmRejudgeDeadline(bound);
            if (runAuthorizer)
            {
                var judge = Task.Run(
                    async () =>
                        await _options
                            .Authorizer.AuthorizeAsync(next, stream.Descriptor, bound.Token)
                            .ConfigureAwait(false),
                    CancellationToken.None
                );
                bool authorized;
                try
                {
                    authorized = await judge.WaitAsync(bound.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Observe(judge);
                    return;
                }
                catch (OperationCanceledException)
                {
                    Observe(judge);
                    if (IsEnding())
                    {
                        return;
                    }

                    stream.StopAndCancel();
                    await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    Observe(judge);
                    if (IsEnding())
                    {
                        return;
                    }

                    stream.StopAndCancel();
                    await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                    return;
                }

                if (IsEnding())
                {
                    return;
                }

                if (authorized)
                {
                    if (!checkRead)
                    {
                        return;
                    }
                }
                else
                {
                    checkRead = false;
                }
            }

            if (checkRead && stream.RecordHub is { } hub && stream.RecordId is Guid recordId)
            {
                var read = Task.Run(() => hub.MayRead(recordId, next));
                bool allowed;
                try
                {
                    allowed = await read.WaitAsync(bound.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Observe(read);
                    return;
                }
                catch (OperationCanceledException)
                {
                    Observe(read);
                    stream.StopAndCancel();
                    await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    Observe(read);
                    stream.StopAndCancel();
                    await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                    return;
                }

                if (allowed)
                {
                    return;
                }
            }

            // Cancel before any wait on the write lock, so a write blocked on the call token releases it.
            stream.StopAndCancel();
            OnRejudgeWaiting?.Invoke();

            try
            {
                holdLock = await stream.WaitForWriteAsync(bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                holdLock = false;
            }

            if (!holdLock)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                }

                return;
            }

            // The in-flight write has stopped. Release so the handler can observe the stop and return.
            stream.WriteLock.Release();
            holdLock = false;

            try
            {
                await stream.Completed.Task.WaitAsync(bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                    .ConfigureAwait(false);
                return;
            }

            if (stream.TryGetEndedState(out var stopClient))
            {
                if (stopClient)
                {
                    await StopWebSocketClientSendingAsync(stream, bound.Token)
                        .ConfigureAwait(false);
                }

                return;
            }

            var bytes = FrameBytes.Encode(
                FrameType.Problem,
                _transport.Codec,
                (codec, output) => ProtocolCodec.WriteProblem(codec, output, ProblemCodes.Forbidden)
            );
            try
            {
                await stream
                    .WriteTerminalOnceAsync(bytes, OnTerminalWriteWaiting, bound.Token)
                    .ConfigureAwait(false);
                await StopWebSocketClientSendingAsync(stream, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // The same deadline that armed `bound` expired while PROBLEM waited on a full stream.
                await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The transport failed the write. The stream ends with the reset of OT-SES-259, and the failure does
                // not reach the control loop (OT-SES-330, OT-SES-501).
                await AbandonAndStopWebSocketClientSendingAsync(stream, bound.Token)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (holdLock)
            {
                stream.WriteLock.Release();
            }

            stream.ReleaseUser();
            OnRejudgeFinished?.Invoke();
        }
    }

    private async Task AbandonAndStopWebSocketClientSendingAsync(
        LiveStream stream,
        CancellationToken cancellationToken
    )
    {
        if (await stream.ResetAbandonedCoreAsync().ConfigureAwait(false))
        {
            await StopWebSocketClientSendingAsync(stream, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task StopEndedWebSocketClientAsync(
        IDuplexStream stream,
        LiveStream live,
        CancellationToken cancellationToken
    )
    {
        if (
            _transport.Transport == SessionTransportKind.WebSocket
            && live.TryGetEndedState(out var stopClient, includeTerminalWriting: true)
            && stopClient
            && !live.ClientEnded
            && !live.ClientStopSent
            && !live.Stopping
            && !IsEnding()
        )
        {
            return StopClientSendingAsync(stream, live, cancellationToken);
        }

        return Task.CompletedTask;
    }

    private async Task StopWebSocketClientSendingAsync(
        LiveStream stream,
        CancellationToken cancellationToken
    )
    {
        if (
            _transport.Transport != SessionTransportKind.WebSocket
            || stream.ClientEnded
            || stream.Inner.PeerReset is not null
            || IsEnding()
            || !stream.TryClaimClientStop()
        )
        {
            return;
        }

        try
        {
            await stream
                .Inner.StopSendingAsync(StreamResetCode.Cancel, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The server's terminal frame already went out; a failed stop after it resets nothing.
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (
            var stream in _transport.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            bool refuse;
            lock (_gate)
            {
                if (
                    !_ready
                    || _closing
                    || _draining
                    || _openOperations + _releasing >= SessionLimits.OperationStreams
                )
                {
                    refuse = true;
                }
                else
                {
                    _openOperations++;
                    refuse = false;
                }
            }

            if (refuse)
            {
                await stream
                    .ResetAsync(StreamResetCode.Refused, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            // OT-SES-340: the 10 s of the OPEN count from the accept, not from when a pool thread gets to the stream.
            var acceptedAt = _options.TimeProvider.GetTimestamp();
            BeforeOperationStart?.Invoke();
            _ = Task.Run(
                () => RunOperationAsync(stream, acceptedAt, cancellationToken),
                cancellationToken
            );
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a handler or hub that throws is 500 internal-error with a null detail. A write that loses the race to a re-judge or a deadline is observed here, the exception text is not a wire value."
    )]
    private async Task RunOperationAsync(
        IDuplexStream stream,
        long acceptedAt,
        CancellationToken cancellationToken
    )
    {
        LiveStream? live = null;
        try
        {
            ReadOnlyMemory<byte> raw;
            try
            {
                using var openDeadline = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                var limit = TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds);
                var remaining = limit - _options.TimeProvider.GetElapsedTime(acceptedAt);
                if (remaining > limit)
                {
                    remaining = limit;
                }
                if (remaining <= TimeSpan.Zero)
                {
                    await openDeadline.CancelAsync().ConfigureAwait(false);
                }

                using var openTimer = _options.TimeProvider.CreateTimer(
                    static state => ((CancellationTokenSource)state!).Cancel(),
                    openDeadline,
                    remaining > TimeSpan.Zero ? remaining : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan
                );
                OnOpenDeadlineArmed?.Invoke();

                // OT-SES-223: nothing is read from a stream before the write of AUTHENTICATED has completed. A peer
                // that holds that write keeps the stream waiting, and the budget of the OPEN ends the wait: timeout.
                await _authenticatedWritten
                    .Task.WaitAsync(openDeadline.Token)
                    .ConfigureAwait(false);
                raw = await stream.ReadAsync(openDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The budget of the OPEN ended: the stream waited for the write of AUTHENTICATED or the OPEN did not
                // arrive in time. Both are a timeout (OT-SES-223, OT-SES-510).
                if (stream.PeerReset != StreamResetCode.Timeout)
                {
                    await stream
                        .ResetAsync(StreamResetCode.Timeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (raw.Length == 0)
            {
                await stream
                    .ResetAsync(StreamResetCode.FrameError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var reason = FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            if (reason == FrameReason.FrameTooLarge)
            {
                await stream
                    .ResetAsync(StreamResetCode.TooLarge, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (reason != FrameReason.None || frame is null || consumed != raw.Length)
            {
                if (reason == FrameReason.FrameOrder || frame?.Type == FrameType.Hello)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                await stream
                    .ResetAsync(StreamResetCode.FrameError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (frame.Type == FrameType.Hello)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            if (frame.Type != FrameType.Open)
            {
                await stream
                    .ResetAsync(StreamResetCode.FrameError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // OT-SES-353: the OPEN is charged from its bytes before it is decoded, and released when it is.
            if (!TryChargeFrame(frame.Payload.Span, out var openCharge))
            {
                return;
            }

            var openReason = ProtocolCodec.ReadOpen(
                _transport.Codec,
                frame.Payload.Span,
                _catalog,
                out var open
            );
            ReleaseFrameCharge(openCharge);
            if (openReason == WireReason.UnknownMember)
            {
                await WriteStreamProblemAsync(
                        stream,
                        ProblemCodes.UnknownOperation,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (openReason != WireReason.None || open is null)
            {
                await WriteStreamProblemAsync(
                        stream,
                        ProblemCodes.Create(400, "invalid-data", openReason.ToCode()),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (!_catalog.TryGet(open.Operation, out var descriptor) || descriptor is null)
            {
                await WriteStreamProblemAsync(
                        stream,
                        ProblemCodes.UnknownOperation,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (descriptor.Shape == CallShape.Push)
            {
                await WriteStreamProblemAsync(stream, ProblemCodes.NotAllowed, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            SessionPrincipal? principal;
            bool anonymous;
            long principalVersion;
            lock (_gate)
            {
                principal = _principal;
                anonymous = _anonymous;
                principalVersion = _principalVersion;
            }

            if (descriptor.Roles is not null)
            {
                // OT-SES-316 before OT-SES-312: an operation with non-null roles (including empty deny-all []) requires
                // an authenticated principal first (401), then authorization (403).
                if (principal is null || anonymous)
                {
                    await WriteStreamProblemAsync(
                            stream,
                            ProblemCodes.Unauthenticated,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }
            }

            var authOutcome = await AuthorizeAsync(principal, descriptor, cancellationToken)
                .ConfigureAwait(false);
            if (authOutcome == AuthorizationOutcome.Ending)
            {
                return;
            }

            if (authOutcome == AuthorizationOutcome.Deny)
            {
                await WriteStreamProblemAsync(stream, ProblemCodes.Forbidden, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (authOutcome == AuthorizationOutcome.Fault)
            {
                await WriteStreamProblemAsync(stream, ProblemCodes.InternalError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // Per-call rate limit runs after authentication and role authorization, before handler / hub execution.
            if (_rateLimiter is { } rateLimiter)
            {
                if (IsEnding() || stream.PeerReset is not null)
                {
                    return;
                }

                using var limiterCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                Action<StreamResetCode>? onReset = null;
                if (stream is IResetObservable resetObservable)
                {
                    onReset = _ =>
                    {
                        try
                        {
                            limiterCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Limiter already returned.
                        }
                    };
                    resetObservable.ResetObserved += onReset;
                    if (stream.PeerReset is not null)
                    {
                        await limiterCts.CancelAsync().ConfigureAwait(false);
                    }
                }

                bool allowed;
                try
                {
                    allowed = await rateLimiter
                        .AllowAsync(
                            new CallRateLimitContext(
                                descriptor,
                                principal,
                                _transport.RemoteAddress,
                                CallContext.FromSession(_transport.Transport),
                                _transport.Codec
                            ),
                            limiterCts.Token
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (limiterCts.IsCancellationRequested
                        || IsEnding()
                        || stream.PeerReset is not null
                    )
                {
                    return;
                }
                catch (Exception)
                {
                    if (IsEnding() || stream.PeerReset is not null)
                    {
                        return;
                    }

                    await WriteStreamProblemAsync(
                            stream,
                            ProblemCodes.InternalError,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }
                finally
                {
                    if (onReset is not null && stream is IResetObservable observable)
                    {
                        observable.ResetObserved -= onReset;
                    }
                }

                if (IsEnding() || stream.PeerReset is not null)
                {
                    return;
                }

                if (!allowed)
                {
                    await WriteStreamProblemAsync(
                            stream,
                            ProblemCodes.TooManyCalls,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }
            }

            if (
                descriptor.IsRecordHub && _recordHubs.TryGetValue(descriptor.Key, out var recordHub)
            )
            {
                // The descriptor constructor refuses an anonymous record hub Open (OT-CAT-120), so the judging above
                // left a principal here. A record hub is never driven without one: fail closed.
                if (principal is null)
                {
                    await WriteStreamProblemAsync(
                            stream,
                            ProblemCodes.Unauthenticated,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }

                await DriveRecordAsync(
                        stream,
                        descriptor,
                        open,
                        principal,
                        principalVersion,
                        recordHub,
                        created => live = created,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (descriptor.Shape == CallShape.ClientChannel)
            {
                await DriveClientChannelAsync(
                        stream,
                        descriptor,
                        principalVersion,
                        created => live = created,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            live = CreateLive(descriptor, stream);
            BeforeLiveJoin?.Invoke();
            var (joinOutcome, joinedPrincipal, _) = await TryJoinLiveAsync(
                    live,
                    descriptor,
                    principalVersion,
                    principal,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (joinOutcome == AuthorizationOutcome.Ending)
            {
                return;
            }

            if (joinOutcome != AuthorizationOutcome.Allow)
            {
                await WriteStreamProblemAsync(
                        stream,
                        joinOutcome == AuthorizationOutcome.Deny
                            ? ProblemCodes.Forbidden
                            : ProblemCodes.InternalError,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            principal = joinedPrincipal;

            if (_handler is null)
            {
                await WriteEndOnceAsync(stream, live, cancellationToken).ConfigureAwait(false);
                return;
            }

            using var callLinked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                live.CallCts.Token
            );
            var call = new OperationCall(
                descriptor,
                open,
                principal,
                live.Gated,
                _transport.Codec,
                _transport.Transport,
                bytes => Retain(live, bytes),
                bytes => ReleaseKept(live, bytes),
                _transport.RemoteAddress
            );
            try
            {
                await _handler.HandleAsync(call, callLinked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is not OperationCanceledException || !callLinked.IsCancellationRequested)
            {
                // OT-SES-410: a handler that fails is 500 internal-error, including a cancellation
                // exception the call token did not cause. A re-judge, deadline, peer reset or session
                // close that cancelled the call writes nothing here, and the owner writes the one ending
                // (OT-SES-259, OT-SES-501). A handler that already started its own terminal frame (its
                // finish failed after it) gets no second one (OT-SES-330, OpenTransport.NET-archive#119). A session
                // that is closing ends every stream itself and is owed no frame (OT-SES-241).
                if (IsEnding())
                {
                    return;
                }

                if (call.ServerEnded || live.HandlerEnded)
                {
                    if (
                        _transport.Transport == SessionTransportKind.WebSocket
                        && !live.ClientEnded
                        && !live.ClientStopSent
                        && !live.Stopping
                    )
                    {
                        await StopClientSendingAsync(stream, live, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                BeforeIdleTerminalClaim?.Invoke();
                if (
                    !await WriteProblemOnceAsync(
                            stream,
                            live,
                            ProblemCodes.InternalError,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    await StopEndedWebSocketClientAsync(stream, live, cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            // OT-SES-334: a handler that returns without ending its call does not leave the stream open. The server ends the
            // direction itself, within the terminal write deadline: with END when the row of the shape is complete, and with
            // PROBLEM 500 internal-error when a unary or a client stream wrote no response. A direction that already has its
            // terminal frame, a reset stream and a stream a re-judge or the session ending owns are over.
            if (
                !live.Stopping
                && !call.ServerEnded
                && !live.ServerEnded
                && !live.HandlerEnded
                && !IsEnding()
            )
            {
                var complete =
                    descriptor.Shape is CallShape.ServerStream or CallShape.Duplex
                    || live.MessagesWritten > 0;
                BeforeIdleTerminalClaim?.Invoke();
                var claimed = complete
                    ? await WriteEndOnceAsync(stream, live, cancellationToken).ConfigureAwait(false)
                    : await WriteProblemOnceAsync(
                            stream,
                            live,
                            ProblemCodes.InternalError,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                if (!claimed)
                {
                    await StopEndedWebSocketClientAsync(stream, live, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else if (
                _transport.Transport == SessionTransportKind.WebSocket
                && (call.ServerEnded || live.HandlerEnded)
                && !live.ClientEnded
                && !live.ClientStopSent
                && !live.Stopping
                && !IsEnding()
            )
            {
                // The handler ended its own direction before the client ended its: nothing reads the client's direction any
                // more, and a WebSocket stream that kept it open would stay in the session until the client ended it
                // (OT-SES-332, #223). A WebTransport stream is released when its call ends, with STOP_SENDING cancel (OT-SES-951).
                await StopClientSendingAsync(stream, live, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The session is closing, or this call was cancelled for a re-judge.
        }
        finally
        {
            // Whatever ended the call, the frames the transport kept for it, which nobody reads now, go with their charge
            // (OT-SES-930): a refused OPEN, a stream the peer reset before it was read, a call that ended on a timeout.
            if ((live is null ? stream : live.Inner) is IDroppableStream unread)
            {
                unread.DropUnread();
            }

            live?.Completed.TrySetResult();
            var channelEnded = live?.Channel is not null;
            var releasedRecord = false;

            // The transport stream of the call stays with the cap until it is released: it leaves the open operations
            // and enters the releasing ones in one step, so it is never in neither count (OT-SES-951).
            var releasing = (live is null ? stream : live.Inner) is IReleasableStream;
            lock (_gate)
            {
                if (live is not null)
                {
                    _live.Remove(live);
                    releasedRecord = CloseRecordLocked(live);
                    ReleaseLiveQueueLocked(live);
                    live.RetainClosed = true;
                    ReleaseReadChargeLocked(live);
                    live.LastKept = 0;
                    if (live.Retained > 0)
                    {
                        ReleaseReservedLocked((int)live.Retained);
                        live.Retained = 0;
                    }

                    if (
                        live.Channel is { } channel
                        && _channels.TryGetValue(channel.HubKey, out var current)
                        && ReferenceEquals(current, live)
                    )
                    {
                        _channels.Remove(channel.HubKey);
                    }
                }

                _openOperations = Math.Max(0, _openOperations - 1);
                if (releasing)
                {
                    _releasing++;
                }

                if (_openOperations == 0)
                {
                    _idle?.TrySetResult();
                }
            }

            live?.Dispose();
            if (releasedRecord)
            {
                RecordStreamReleased?.Invoke();
            }

            if (channelEnded)
            {
                ChannelEnded?.TrySetResult();
            }

            // The transport stream goes with its call, or its stream credit never returns to the peer (OT-SES-951). A call
            // with a live stream is released when the live stream disposes, after the last writer of its ending is done.
            if (live is null && stream is IReleasableStream releasable)
            {
                await ReleaseTransportAsync(releasable).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Releases a transport stream whose call is over. The release waits on the peer for at most
    /// <see cref="SessionOptions.StreamResetDisposeTimeout"/>, then stops waiting, so a peer that does not end its
    /// direction cannot hold it for longer. Until it returns the stream counts with the operation streams of the cap
    /// (OT-SES-951), so the protocol layer refuses with <c>refused</c> before the transport has to refuse with its own
    /// limit. The stream was counted as releasing when its call ended, in the step that freed the slot of the call.
    /// </summary>
    private async Task ReleaseTransportAsync(IReleasableStream stream)
    {
        try
        {
            await stream.ReleaseAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _releasing--;
            }
        }
    }

    /// <summary>
    /// Writes the one <c>PROBLEM</c> that ends an operation stream and finishes it, within the terminal write deadline
    /// (OT-SES-944): when the transport has not taken the frame in time the stream is reset <c>internal-error</c> and nothing
    /// more is written on it.
    /// </summary>
    private async Task WriteStreamProblemAsync(
        IDuplexStream stream,
        Problem problem,
        CancellationToken cancellationToken
    )
    {
        using var deadline = new CancellationTokenSource(
            _options.TerminalWriteDeadline,
            _options.TimeProvider
        );
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token
        );
        try
        {
            await WriteStreamProblemCoreAsync(stream, problem, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await ResetAfterFailedEndingAsync(stream).ConfigureAwait(false);
        }
    }

    private async Task WriteStreamProblemCoreAsync(
        IDuplexStream stream,
        Problem problem,
        CancellationToken cancellationToken,
        bool stopSending = true
    )
    {
        var bytes = FrameBytes.Encode(
            FrameType.Problem,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
        );
        await stream.WriteAndFinishAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stopSending)
        {
            // OT-SES-332: a PROBLEM sent before the client's END stops the read.
            await stream
                .StopSendingAsync(StreamResetCode.Cancel, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask RefuseAuthenticateAsync()
    {
        try
        {
            await WriteProblemAsync(ProblemCodes.Unauthenticated, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The control stream write failed; the mandatory unauthenticated close still runs.
        }

        await CloseAsync(SessionCloseCode.Unauthenticated, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async ValueTask WriteProblemAsync(Problem problem, CancellationToken cancellationToken)
    {
        var bytes = FrameBytes.Encode(
            FrameType.Problem,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
        );
        await WriteControlAsync(bytes, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// The lifetime that is left at the send (OT-SES-224): the time to the token's expiry by the wall clock, and never
    /// more than the maximum lifetime from the moment the credential was accepted, counted on the monotonic clock, so
    /// a step of the wall clock between the two readings cannot stretch the cap.
    /// </summary>
    private TimeSpan LifetimeLeft(
        DateTimeOffset expiry,
        DateTimeOffset now,
        long acceptedTimestamp,
        long sentTimestamp
    )
    {
        var byExpiry = expiry - now;
        var byCap =
            _options.MaximumCredentialLifetime
            - _options.TimeProvider.GetElapsedTime(acceptedTimestamp, sentTimestamp);
        return byCap < byExpiry ? byCap : byExpiry;
    }

    private void ScheduleExpiry(ExpiryDeadline deadline)
    {
        if (_closing)
        {
            return;
        }

        _expiryTimer?.Dispose();
        _deadline = deadline;
        ArmExpiryTimer(++_expiryGeneration, deadline);
    }

    /// <summary>
    /// Arms the one-shot expiry timer of <paramref name="generation"/> for the time left until
    /// <paramref name="deadline"/>. The wait is rounded up to a whole millisecond, the unit of a system timer, which
    /// takes the whole milliseconds of a <see cref="TimeSpan"/> and drops the rest: a wait of 0.4 ms would be a timer
    /// of 0 ms that fires at once and, finding the clock still early, arms again until the clock passes the deadline.
    /// Call it under the lock.
    /// </summary>
    private void ArmExpiryTimer(long generation, ExpiryDeadline deadline)
    {
        var due = deadline.Remaining(_options.TimeProvider);
        due =
            due <= TimeSpan.Zero
                ? TimeSpan.Zero
                : TimeSpan.FromTicks(
                    (due.Ticks + TimeSpan.TicksPerMillisecond - 1)
                        / TimeSpan.TicksPerMillisecond
                        * TimeSpan.TicksPerMillisecond
                );
        _expiryTimer = _options.TimeProvider.CreateTimer(
            static state =>
            {
                var (server, generation) = ((SessionServer Server, long Generation))state!;
                server.OnExpiry(generation);
            },
            (this, generation),
            due,
            Timeout.InfiniteTimeSpan
        );
    }

    private void OnExpiry(long generation)
    {
        // The callback already captured `generation` when the timer was armed. A refresh may store a
        // newer expiry before this runs; the commit below re-reads under the same lock the refresh uses.
        BeforeExpiryCommit?.Invoke();
        lock (_gate)
        {
            var deadline = _deadline;
            if (_closing || _expiryGeneration != generation || deadline is null)
            {
                return;
            }

            // The timer can fire before the deadline (in the resolution of its clock). The session then waits for the
            // remainder: it ends at the deadline (OT-SES-225) and not at the next event that happens to close it. The
            // deadline counts on the monotonic clock from the send of the lifetime (OT-SES-224), so a step of the wall
            // clock moves it in neither direction. Each wait is at least one millisecond, so a timer that is early again
            // waits again and never spins.
            if (deadline.Value.Remaining(_options.TimeProvider) > TimeSpan.Zero)
            {
                _expiryTimer?.Dispose();
                ArmExpiryTimer(generation, deadline.Value);
                return;
            }

            _closing = true;
            EndChannelWaitsLocked();
        }

        CloseFireAndForget(SessionCloseCode.AuthExpired);
    }

    private void CloseFireAndForget(SessionCloseCode code) =>
        _ = CloseAsync(code, CancellationToken.None).AsTask();

    private async ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            EndChannelWaitsLocked();
            if (_closing && _transport.CloseCode is not null)
            {
                return;
            }

            _closing = true;
        }

        _handshakeTimer?.Dispose();
        _expiryTimer?.Dispose();
        try
        {
            await _transport.CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A close that was started ends the run, also when the transport failed it: the session is marked closing and
            // must not go on serving streams that nobody ends (OT-SES-241).
            try
            {
                await _runCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Dispose already released the source.
            }
        }
    }

    private enum AuthorizationOutcome
    {
        Allow = 0,
        Deny = 1,
        Fault = 2,
        Ending = 3,
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing authorizer fails closed as 500 internal-error (OT-SES-410); exception text is never a wire value."
    )]
    private async ValueTask<AuthorizationOutcome> AuthorizeAsync(
        SessionPrincipal? principal,
        OperationDescriptor descriptor,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var allowed = await _options
                .Authorizer.AuthorizeAsync(principal, descriptor, cancellationToken)
                .ConfigureAwait(false);
            if (IsEnding())
            {
                return AuthorizationOutcome.Ending;
            }

            return allowed ? AuthorizationOutcome.Allow : AuthorizationOutcome.Deny;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return IsEnding() ? AuthorizationOutcome.Ending : AuthorizationOutcome.Fault;
        }
    }

    /// <summary>
    /// Puts a stream into the re-judge's set (OT-SES-253). The open was judged with the principal of
    /// <paramref name="judgedVersion"/>; a refresh that stored since took its snapshot of the set without this stream,
    /// so no re-judge will visit it. The stream is judged again here, outside the lock, against the principal that
    /// holds the session until it matches the version added under the lock. A stream that joins after such a refresh
    /// runs with that newer principal (OT-SES-253).
    /// </summary>
    private async ValueTask<(
        AuthorizationOutcome Outcome,
        SessionPrincipal? Principal,
        long JoinedVersion
    )> TryJoinLiveAsync(
        LiveStream live,
        OperationDescriptor descriptor,
        long judgedVersion,
        SessionPrincipal? judged,
        CancellationToken cancellationToken
    )
    {
        var checkedVersion = judgedVersion;
        var candidate = judged;
        while (true)
        {
            SessionPrincipal? stored;
            long storedVersion;
            lock (_gate)
            {
                if (IsEnding())
                {
                    return (AuthorizationOutcome.Ending, null, checkedVersion);
                }

                stored = StoredSinceLocked(descriptor, checkedVersion);
                if (stored is null)
                {
                    _live.Add(live);
                    return (AuthorizationOutcome.Allow, candidate, checkedVersion);
                }

                storedVersion = _principalVersion;
            }

            var outcome = await AuthorizeAsync(stored, descriptor, cancellationToken)
                .ConfigureAwait(false);
            if (outcome != AuthorizationOutcome.Allow)
            {
                return (outcome, stored, storedVersion);
            }

            candidate = stored;
            checkedVersion = storedVersion;
        }
    }

    // The principal that holds the session when a refresh was stored since the open of a stream that lives on was
    // judged; null when none was. Only a stream that lives on is re-judged: a unary or client-stream call keeps the
    // principal it was opened with across a refresh (OT-SES-253).
    private SessionPrincipal? StoredSinceLocked(
        OperationDescriptor descriptor,
        long judgedVersion
    ) =>
        descriptor.IsLongLived && _principalVersion != judgedVersion && !_anonymous
            ? _principal
            : null;

    // The session is closing, its run has been cancelled or its transport is closed: the end of the session ends every
    // stream (OT-SES-241).
    private bool IsEnding() =>
        Volatile.Read(ref _closing)
        || _runCts.IsCancellationRequested
        || _sessionToken.IsCancellationRequested
        || _transport.CloseCode is not null;

    /// <summary>
    /// Charges what the application keeps of a call to the session budget, until the call ends (OT-SES-353). A charge that
    /// passes the budget closes the session <c>overloaded</c> and is refused; so is one after the call ended.
    /// </summary>
    private bool Retain(LiveStream live, int bytes)
    {
        lock (_gate)
        {
            if (live.RetainClosed)
            {
                return false;
            }

            // The message last read is charged already, from its bytes (OT-SES-353): keeping it adopts that charge, and
            // what the application counts beyond it is charged more. The charge then lasts until the call ends.
            var adopted = (int)Math.Min(live.ReadCharge, bytes);
            var more = bytes - adopted;
            if (more == 0 || TryReserveLocked(more))
            {
                live.ReadCharge -= adopted;
                live.Retained += bytes;
                live.LastKept = bytes;
                return true;
            }
        }

        CloseFireAndForget(SessionCloseCode.Overloaded);
        return false;
    }

    /// <summary>
    /// The call has handed on a message (OT-SES-353): at most what is charged for the message it read last and for what it
    /// kept goes back to the budget, and the message the call kept last is that much less. Nothing after the call ended.
    /// </summary>
    private void ReleaseKept(LiveStream live, int bytes)
    {
        lock (_gate)
        {
            if (live.RetainClosed)
            {
                return;
            }

            // What the call read last and has not kept is given back first, then what it kept.
            var fromRead = (int)Math.Min(bytes, live.ReadCharge);
            if (fromRead > 0)
            {
                ReleaseReservedLocked(fromRead);
                live.ReadCharge -= fromRead;
            }

            var given = (int)Math.Min(bytes - fromRead, live.Retained);
            if (given > 0)
            {
                ReleaseReservedLocked(given);
                live.Retained -= given;
                live.LastKept = Math.Max(0, live.LastKept - given);
            }
        }
    }

    /// <summary>
    /// Charges a frame a client sent, from its bytes, when the call reads it (OT-SES-353, OT-SES-354): the payload plus 64
    /// bytes for each value the walk counts, in place of the frame's own charge, until the call reads again, writes its
    /// <c>PROBLEM</c> or ends. Each read releases the charge of the message before it, which the call has decoded and handed
    /// on by then. False when the charge passes the budget: the session is closing <c>overloaded</c> and nothing is read.
    /// </summary>
    private bool ChargeRead(LiveStream live, ReadOnlyMemory<byte> raw)
    {
        long charge = 0;
        var ended = raw.Length == 0;
        if (
            raw.Length > 0
            && FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            ) == FrameReason.None
            && consumed == raw.Length
            && frame is not null
        )
        {
            ended = frame.Type == FrameType.End;
            if (frame.Type == FrameType.Message)
            {
                charge = MessageWalk.Charge(_transport.Codec, frame.Payload.Span);
            }
        }

        lock (_gate)
        {
            ReleaseReadChargeLocked(live);

            // The message a call kept last is the message a PROBLEM refuses only while nothing but the end of the request has
            // been read since: a frame that is read and not kept (a message over its limit, a frame out of order) is the one
            // that is refused then, and what the call kept before it stays charged (OT-SES-353).
            if (!ended)
            {
                live.LastKept = 0;
            }

            if (charge == 0)
            {
                return true;
            }

            if (live.RetainClosed)
            {
                return false;
            }

            if (TryReserveLocked((int)charge))
            {
                live.ReadCharge = charge;
                return true;
            }
        }

        CloseFireAndForget(SessionCloseCode.Overloaded);
        return false;
    }

    /// <summary>
    /// The call writes its <c>PROBLEM</c>: the message it refused is released before the <c>PROBLEM</c> is queued (OT-SES-353),
    /// the one it read last and the one it kept last, which is the refused one when the call keeps before it judges.
    /// </summary>
    private void ReleaseRefusedMessage(LiveStream live)
    {
        lock (_gate)
        {
            if (live.RetainClosed)
            {
                return;
            }

            ReleaseReadChargeLocked(live);
            if (live.LastKept > 0)
            {
                ReleaseReservedLocked((int)live.LastKept);
                live.Retained -= live.LastKept;
                live.LastKept = 0;
            }
        }
    }

    private void ReleaseReadChargeLocked(LiveStream live)
    {
        if (live.ReadCharge > 0)
        {
            ReleaseReservedLocked((int)live.ReadCharge);
            live.ReadCharge = 0;
        }
    }

    /// <summary>
    /// Charges the payload of a frame the server decodes outside a call's reads (an <c>OPEN</c>, a record patch) from its
    /// bytes, before it is decoded (OT-SES-353, OT-SES-354). False when the charge passes the budget: the session is closing
    /// <c>overloaded</c>. The caller releases the charge with <see cref="ReleaseFrameCharge"/> once the value is handed on.
    /// </summary>
    private bool TryChargeFrame(ReadOnlySpan<byte> payload, out int charge)
    {
        var wanted = (int)MessageWalk.Charge(_transport.Codec, payload);
        charge = 0;
        lock (_gate)
        {
            if (TryReserveLocked(wanted))
            {
                charge = wanted;
                return true;
            }
        }

        CloseFireAndForget(SessionCloseCode.Overloaded);
        return false;
    }

    private void ReleaseFrameCharge(int charge)
    {
        if (charge > 0)
        {
            lock (_gate)
            {
                ReleaseReservedLocked(charge);
            }
        }
    }

    private LiveStream CreateLive(OperationDescriptor descriptor, IDuplexStream inner)
    {
        var live = new LiveStream(
            descriptor,
            inner,
            ReleaseTransportAsync,
            _options.TimeProvider,
            _options.StreamResetDisposeTimeout,
            () => HeldBoundArmed?.Invoke(),
            _options.TerminalWriteDeadline
        )
        {
            SessionEnding = IsEnding,
        };
        live.ChargeRead = raw => ChargeRead(live, raw);
        live.ReleaseRead = () => ReleaseRefusedMessage(live);
        live.Abandon = token => AbandonAndStopWebSocketClientSendingAsync(live, token);
        if (inner is IResetObservable resets)
        {
            live.ObserveReset(resets);
        }

        if (inner.PeerReset is not null)
        {
            live.StopAndCancel();
        }

        lock (_gate)
        {
            live.ArmWriteGate(BlockNextOperationWrite, OperationWriteEntered);
            BlockNextOperationWrite = null;
            OperationWriteEntered = null;
        }

        return live;
    }

    /// <summary>
    /// The end of a session's credential plus grace, as a length counted on the monotonic clock from <see cref="Start"/>,
    /// the reading of <see cref="TimeProvider.GetTimestamp"/> taken when the lifetime was sent (OT-SES-224).
    /// </summary>
    private readonly record struct ExpiryDeadline(long Start, TimeSpan Length)
    {
        /// <summary>The time left, zero or less once the deadline has passed.</summary>
        internal TimeSpan Remaining(TimeProvider time) => Length - time.GetElapsedTime(Start);
    }

    private sealed class LiveStream
    {
        private readonly object _sync = new();
        private int _users;
        private bool _disposeRequested;
        private bool _disposed;
        private bool _abandoned;
        private bool _terminalClaimed;
        private bool _terminalWriting;
        private bool _stopClientAfterTerminal;
        private IResetObservable? _resets;
        private Action<StreamResetCode>? _onReset;

        private TaskCompletionSource? _blockWrite;
        private TaskCompletionSource? _writeEntered;

        private readonly Func<IReleasableStream, Task> _release;
        private readonly TimeProvider _clock;
        private readonly TimeSpan _heldBound;
        private readonly Action _heldBoundArmed;
        private readonly TimeSpan _terminalWriteDeadline;
        private CancellationTokenSource Ending { get; } = new();
        private ITimer? _endingTimer;
        private ITimer? _heldTimer;

        internal LiveStream(
            OperationDescriptor descriptor,
            IDuplexStream inner,
            Func<IReleasableStream, Task> release,
            TimeProvider clock,
            TimeSpan heldBound,
            Action heldBoundArmed,
            TimeSpan terminalWriteDeadline
        )
        {
            Descriptor = descriptor;
            Inner = inner;
            _release = release;
            _clock = clock;
            _heldBound = heldBound;
            _heldBoundArmed = heldBoundArmed;
            _terminalWriteDeadline = terminalWriteDeadline;
            Gated = new GatedStream(this);
            CallCts = new CancellationTokenSource();
            WriteLock = new SemaphoreSlim(1, 1);
            Completed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
        }

        internal void ArmWriteGate(TaskCompletionSource? block, TaskCompletionSource? entered)
        {
            _blockWrite = block;
            _writeEntered = entered;
        }

        internal bool TryEnterBlockedWrite(out TaskCompletionSource? block)
        {
            var entered = _writeEntered;
            _writeEntered = null;
            entered?.TrySetResult();
            block = _blockWrite;
            _blockWrite = null;
            return block is not null;
        }

        /// <summary>
        /// A source that cancels when <paramref name="cancellationToken"/> does, or when the terminal write deadline of
        /// OT-SES-944 has passed on the clock of the session, counted from now.
        /// </summary>
        internal (
            CancellationTokenSource Linked,
            CancellationTokenSource Deadline
        ) TerminalWriteScope(CancellationToken cancellationToken)
        {
            var deadline = new CancellationTokenSource(_terminalWriteDeadline, _clock);
            try
            {
                return (
                    CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        deadline.Token,
                        Ending.Token
                    ),
                    deadline
                );
            }
            catch
            {
                deadline.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Cancels when the terminal write deadline of OT-SES-944 has passed since <see cref="ArmEndingDeadline"/>: the writer
        /// of a queue (a client channel, a record) links it to every write, so a peer that never reads cannot hold the stream
        /// past the deadline counted from the moment the ending was decided.
        /// </summary>
        internal CancellationToken EndingToken => Ending.Token;

        /// <summary>Starts the terminal write deadline for the ending the server has just decided to write; once.</summary>
        internal void ArmEndingDeadline()
        {
            lock (_sync)
            {
                if (_endingTimer is not null || _disposed)
                {
                    return;
                }

                _endingTimer = _clock.CreateTimer(
                    static state => CancelQuietly((CancellationTokenSource)state!),
                    Ending,
                    _terminalWriteDeadline,
                    Timeout.InfiniteTimeSpan
                );
            }
        }

        private static void CancelQuietly(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The live stream was disposed first: nothing is left to cancel.
            }
        }

        /// <summary>True when a handler wrote its own <c>END</c> or <c>PROBLEM</c> frame, or finished the stream (OT-SES-334).</summary>
        internal bool HandlerEnded => Volatile.Read(ref _handlerEnded);

        internal void MarkHandlerFinished() => Volatile.Write(ref _handlerEnded, true);

        /// <summary>True for a frame that ends a direction: <c>END</c> or <c>PROBLEM</c>.</summary>
        internal static bool IsTerminalFrame(ReadOnlyMemory<byte> frame) =>
            frame.Length > 0 && frame.Span[0] is (byte)FrameType.End or (byte)FrameType.Problem;

        private bool _handlerEnded;

        internal OperationDescriptor Descriptor { get; }

        internal IDuplexStream Inner { get; }

        internal GatedStream Gated { get; }

        internal CancellationTokenSource CallCts { get; }

        internal SemaphoreSlim WriteLock { get; }

        internal TaskCompletionSource Completed { get; }

        internal bool ServerEnded
        {
            get => Volatile.Read(ref _serverEnded);
            set => Volatile.Write(ref _serverEnded, value);
        }

        private bool _serverEnded;

        /// <summary>True once the stop of the client's sending went out with the server's terminal frame (OT-SES-332).</summary>
        internal bool ClientStopSent => Volatile.Read(ref _clientStopSent) != 0;

        private int _clientStopSent;

        internal bool TryClaimClientStop() => Interlocked.Exchange(ref _clientStopSent, 1) == 0;

        /// <summary>What the application keeps of the call, charged to the session budget; guarded by the server's gate (OT-SES-353).</summary>
        internal long Retained { get; set; }

        /// <summary>The charge of the message the call read last, from its bytes (OT-SES-353); under the session's lock.</summary>
        internal long ReadCharge { get; set; }

        /// <summary>What the call kept of the message it kept last, which a <c>PROBLEM</c> on that message releases; under the session's lock.</summary>
        internal long LastKept { get; set; }

        /// <summary>Charges a frame the call read and releases the charge of the one before it; false when the session is closing.</summary>
        internal Func<ReadOnlyMemory<byte>, bool>? ChargeRead { get; set; }

        /// <summary>Releases the charge of the message the call read last: its <c>PROBLEM</c> is about to be queued (OT-SES-353).</summary>
        internal Action? ReleaseRead { get; set; }

        /// <summary>True once the call ended: nothing more is retained (OT-SES-353).</summary>
        internal bool RetainClosed { get; set; }

        /// <summary>The <c>MESSAGE</c> frames the application wrote on this stream (OT-SES-334).</summary>
        internal int MessagesWritten => Volatile.Read(ref _messagesWritten);

        private int _messagesWritten;

        internal void CountWrittenFrame(ReadOnlyMemory<byte> frame)
        {
            if (frame.Length == 0)
            {
                return;
            }

            if (frame.Span[0] == (byte)FrameType.Message)
            {
                Interlocked.Increment(ref _messagesWritten);
            }
        }

        /// <summary>True once a read of the call stream returned the client's <c>END</c> or its FIN.</summary>
        internal bool ClientEnded
        {
            get => Volatile.Read(ref _clientEnded);
            set => Volatile.Write(ref _clientEnded, value);
        }

        private bool _clientEnded;

        internal bool Stopping
        {
            get => Volatile.Read(ref _stopping);
            private set => Volatile.Write(ref _stopping, value);
        }

        private bool _stopping;

        internal IRecordHub? RecordHub { get; set; }

        internal Guid? RecordId { get; set; }

        internal RecordMailbox? Mailbox { get; set; }

        internal ClientChannelBox? Channel { get; set; }

        internal bool TryAddUser()
        {
            lock (_sync)
            {
                if (_disposed || _disposeRequested)
                {
                    return false;
                }

                _users++;
                return true;
            }
        }

        internal void ReleaseUser()
        {
            var disposeNow = false;
            lock (_sync)
            {
                if (_users == 0)
                {
                    throw new InvalidOperationException(
                        "The stream gate was released too many times."
                    );
                }

                _users--;
                if (_users == 0 && _disposeRequested && !_disposed)
                {
                    _disposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
            {
                DisposeCore();
            }
        }

        internal void StopAndCancel()
        {
            lock (_sync)
            {
                Stopping = true;
            }

            try
            {
                CallCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The live stream already disposed.
            }
        }

        internal void ObserveReset(IResetObservable source)
        {
            _onReset = OnPeerReset;
            _resets = source;
            source.ResetObserved += _onReset;
        }

        private void OnPeerReset(StreamResetCode code)
        {
            _ = code;
            StopAndCancel();
        }

        internal async Task<bool> WaitForWriteAsync(CancellationToken cancellationToken)
        {
            await WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        internal void MarkAbandoned()
        {
            lock (_sync)
            {
                _abandoned = true;
                Stopping = true;
            }
        }

        /// <summary>
        /// Whether a failure of a write of this stream leaves it with no ending, so the writer ends it with the reset of
        /// OT-SES-259. A cancellation of the call token is the owner's of the ending (a re-judge, a claim, a peer's
        /// reset); a peer's reset has ended it; a session that is ending ends every stream. A cancellation that no
        /// owner caused (the handler's own token, a transport that aborted) and any other failure leave nobody to end it.
        /// </summary>
        internal bool NoOneElseEnds(Exception failure) =>
            (failure is not OperationCanceledException || !CallCts.IsCancellationRequested)
            && Inner.PeerReset is null
            && SessionEnding?.Invoke() != true;

        internal Func<bool>? SessionEnding { get; set; }

        internal Func<CancellationToken, Task>? Abandon { get; set; }

        internal Task AbandonAsync(CancellationToken cancellationToken) =>
            Abandon is { } abandon
                ? abandon(cancellationToken)
                : ResetAbandonedCoreAsync().AsTask();

        /// <summary>
        /// Claims the one terminal for a handler or hub failure that no re-judge is ending (OT-SES-410).
        /// A demote or a deadline that already owns the stream returns false (OT-SES-259, OT-SES-501).
        /// After the claim the gate refuses every later write, reset and finish from the application,
        /// and the call token is cancelled so a pump the handler left behind stops.
        /// </summary>
        internal bool TryClaimIdleTerminal()
        {
            lock (_sync)
            {
                if (Stopping || ServerEnded || HandlerEnded || _abandoned || _terminalWriting)
                {
                    return false;
                }

                ServerEnded = true;
                _terminalClaimed = true;
                _ = TryClaimClientStop();
            }

            try
            {
                CallCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The live stream already disposed.
            }

            return true;
        }

        internal bool TryClaimClientStopIfEligible()
        {
            lock (_sync)
            {
                if (
                    ClientEnded
                    || Stopping
                    || _abandoned
                    || _terminalClaimed
                    || Inner.PeerReset is not null
                    || SessionEnding?.Invoke() == true
                )
                {
                    return false;
                }

                return TryClaimClientStop();
            }
        }

        internal StopClientTimeoutOutcome TryHandleStopClientTimeout()
        {
            lock (_sync)
            {
                if (Stopping || _abandoned || _terminalClaimed || _disposed)
                {
                    return StopClientTimeoutOutcome.Skip;
                }

                if (ServerEnded || HandlerEnded)
                {
                    return StopClientTimeoutOutcome.StopClientOnly;
                }

                if (_terminalWriting)
                {
                    _stopClientAfterTerminal = true;
                    return StopClientTimeoutOutcome.DeferredToTerminalWriter;
                }

                ServerEnded = true;
                _terminalClaimed = true;
                _ = TryClaimClientStop();
            }

            CancelCall();
            return StopClientTimeoutOutcome.ResetInternalError;
        }

        internal bool CompleteTerminalWriteAndTakeDeferredClientStop(
            bool hasExplicitStop,
            out bool claimExplicitStop
        )
        {
            lock (_sync)
            {
                if (_abandoned)
                {
                    ServerEnded = true;
                    _stopClientAfterTerminal = false;
                    claimExplicitStop = false;
                    return false;
                }

                claimExplicitStop = hasExplicitStop && !ClientEnded && TryClaimClientStop();
                var deferred =
                    !hasExplicitStop
                    && _stopClientAfterTerminal
                    && !ClientEnded
                    && TryClaimClientStop();
                _stopClientAfterTerminal = false;
                ServerEnded = true;
                return deferred;
            }
        }

        internal bool CompleteHandlerTerminalWriteAndTakeDeferredClientStop()
        {
            lock (_sync)
            {
                MarkHandlerFinished();
                if (_abandoned)
                {
                    _stopClientAfterTerminal = false;
                    return false;
                }

                var deferred = _stopClientAfterTerminal && !ClientEnded && TryClaimClientStop();
                _stopClientAfterTerminal = false;
                return deferred;
            }
        }

        internal bool TryGetEndedState(out bool stopClient, bool includeTerminalWriting = false)
        {
            lock (_sync)
            {
                if (!ServerEnded && !HandlerEnded && !(includeTerminalWriting && _terminalWriting))
                {
                    stopClient = false;
                    return false;
                }

                stopClient = !_terminalClaimed && !_abandoned;
                return true;
            }
        }

        /// <summary>
        /// Marks a terminal frame as being written, under the same lock as the claim, unless the stream is refused
        /// writes already (the same test as <see cref="RefuseWrite"/>) or the handler already completed a terminal
        /// write (<see cref="HandlerEnded"/>). The caller holds the write lock.
        /// </summary>
        internal bool TryBeginTerminalWrite()
        {
            lock (_sync)
            {
                if (
                    Stopping
                    || ServerEnded
                    || HandlerEnded
                    || _abandoned
                    || _disposed
                    || _terminalClaimed
                )
                {
                    return false;
                }

                _terminalWriting = true;
                return true;
            }
        }

        internal void EndTerminalWrite()
        {
            lock (_sync)
            {
                _terminalWriting = false;
                _stopClientAfterTerminal = false;
            }
        }

        private void CancelCall()
        {
            try
            {
                CallCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The live stream already disposed.
            }
        }

        internal ValueTask<bool> ResetAbandonedCoreAsync()
        {
            lock (_sync)
            {
                var wasAbandoned = _abandoned;
                _abandoned = true;
                Stopping = true;
                _stopClientAfterTerminal = false;
                // A terminal was already claimed. A second ending is forbidden (OT-SES-330, OT-SES-501).
                if (ServerEnded || HandlerEnded)
                {
                    ServerEnded = true;
                    return ValueTask.FromResult(!_terminalClaimed && !wasAbandoned);
                }

                // OT-SES-259: the reset ends this stream. A later refresh must not wait
                // on the abandoned handler (the stall of refresh-demote-deadline-expires).
                ServerEnded = true;
                _ = TryClaimClientStop();
            }

            // The call is over: a handler that observes its token stops, and its operation slot is released with it
            // (OT-SES-944, OT-SES-951).
            CancelCall();
            return ResetInternalErrorAsync();
        }

        private async ValueTask<bool> ResetInternalErrorAsync()
        {
            await Inner
                .ResetAsync(StreamResetCode.InternalError, CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }

        internal async Task WriteTerminalOnceAsync(
            ReadOnlyMemory<byte> frame,
            Action? onWaiting,
            CancellationToken cancellationToken
        )
        {
            await WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Stopping refuses the handler. This write is the re-judge's own terminal frame.
                bool skip;
                lock (_sync)
                {
                    skip = ServerEnded || HandlerEnded || _abandoned;
                }

                if (skip)
                {
                    return;
                }

                onWaiting?.Invoke();
                await Inner.WriteAndFinishAsync(frame, cancellationToken).ConfigureAwait(false);
                ServerEnded = true;
            }
            finally
            {
                WriteLock.Release();
            }
        }

        internal void Dispose()
        {
            var disposeNow = false;
            var held = false;
            lock (_sync)
            {
                _disposeRequested = true;
                if (_disposed)
                {
                    return;
                }

                if (_users > 0)
                {
                    held = Inner is IReleasableStream;
                }
                else
                {
                    _disposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
            {
                DisposeCore();
            }
            else if (held)
            {
                ArmHeldBound();
            }
        }

        /// <summary>
        /// The call is over and a user still holds the stream: a write the handler left running to a peer that does not
        /// read. That write is ended by nothing but the peer's flow control, and until it ends the stream is not released
        /// and counts with the cap (OT-SES-951). The same bound as the release of a stream applies: past it the stream
        /// is reset with <c>cancel</c>, which fails the write, and its user lets go.
        /// </summary>
        private void ArmHeldBound()
        {
            var timer = _clock.CreateTimer(
                static state => ((LiveStream)state!).ResetHeld(),
                this,
                _heldBound,
                Timeout.InfiniteTimeSpan
            );
            bool gone;
            lock (_sync)
            {
                gone = _disposed;
                if (!gone)
                {
                    _heldTimer = timer;
                }
            }

            if (gone)
            {
                timer.Dispose();
            }
            else
            {
                _heldBoundArmed();
            }
        }

        private void ResetHeld()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
            }

            _ = ResetHeldAsync();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "The stream is reset because a leaked write holds it. A transport that is already gone has no stream left to reset, and the failure is no wire value."
        )]
        private async Task ResetHeldAsync()
        {
            try
            {
                await Inner
                    .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The write that holds the stream fails with the transport, and its user lets go.
            }
        }

        internal bool RefuseWrite()
        {
            lock (_sync)
            {
                return Stopping || ServerEnded || _abandoned || _disposed || _terminalClaimed;
            }
        }

        private void DisposeCore()
        {
            if (_resets is not null && _onReset is not null)
            {
                _resets.ResetObserved -= _onReset;
            }

            ITimer? held;
            lock (_sync)
            {
                held = _heldTimer;
                _heldTimer = null;
            }

            held?.Dispose();
            ITimer? ending;
            lock (_sync)
            {
                ending = _endingTimer;
                _endingTimer = null;
            }

            ending?.Dispose();
            Ending.Dispose();
            CallCts.Dispose();
            WriteLock.Dispose();

            // No user is left: the call and every writer of its ending are done. What the stream still holds of the peer's
            // frames goes with it, or the session is charged for it as long as it lives (OT-SES-930), and the transport
            // stream, or its stream credit never returns to the peer (OT-SES-951).
            if (Inner is IDroppableStream droppable)
            {
                droppable.DropUnread();
            }

            if (Inner is IReleasableStream releasable)
            {
                _ = _release(releasable);
            }
        }

        internal sealed class GatedStream : IDuplexStream, ITerminalStream
        {
            private static readonly ReadOnlyMemory<byte> EndFrame = FrameBytes.Encode(
                SessionFrame.End
            );

            private readonly LiveStream _live;

            internal GatedStream(LiveStream live) => _live = live;

            public StreamResetCode? PeerReset => _live.Inner.PeerReset;

            public ValueTask WriteAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            ) => WriteCoreAsync(frame, charged: 0, cancellationToken);

            internal ValueTask WriteChargedAsync(
                ReadOnlyMemory<byte> frame,
                int charged,
                CancellationToken cancellationToken
            ) => WriteCoreAsync(frame, charged, cancellationToken);

            private async ValueTask WriteCoreAsync(
                ReadOnlyMemory<byte> frame,
                int charged,
                CancellationToken cancellationToken
            )
            {
                ReleaseReadForProblem(frame);
                if (!_live.TryAddUser())
                {
                    throw new OperationCanceledException();
                }

                var held = false;
                var writing = false;
                var refused = false;
                // An END or a PROBLEM a handler writes through the stream is a terminal frame like any other (OT-SES-944): the
                // wait for the writer and the write have the terminal write deadline, and a frame that misses it ends the stream
                // with the reset internal-error.
                var terminal = LiveStream.IsTerminalFrame(frame);
                CancellationTokenSource? linked = null;
                CancellationTokenSource? deadline = null;
                var token = cancellationToken;
                if (terminal)
                {
                    (linked, deadline) = _live.TerminalWriteScope(cancellationToken);
                    token = linked.Token;
                }

                try
                {
                    await _live.WriteLock.WaitAsync(token).ConfigureAwait(false);
                    held = true;
                    if (terminal)
                    {
                        if (!_live.TryBeginTerminalWrite())
                        {
                            refused = true;
                            token.ThrowIfCancellationRequested();
                            throw new OperationCanceledException();
                        }

                        writing = true;
                    }
                    else if (_live.RefuseWrite())
                    {
                        refused = true;
                        token.ThrowIfCancellationRequested();
                        throw new OperationCanceledException();
                    }

                    // A MESSAGE counts once its write is issued: a write that is still running is the response (OT-SES-334).
                    _live.CountWrittenFrame(frame);
                    if (_live.TryEnterBlockedWrite(out var block))
                    {
                        // The test holds this write so the queue can fill. Cancellation must not release it.
                        await block!.Task.ConfigureAwait(false);
                        await WriteInnerAsync(frame, charged, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteInnerAsync(frame, charged, token).ConfigureAwait(false);
                    }

                    if (terminal && _live.CompleteHandlerTerminalWriteAndTakeDeferredClientStop())
                    {
                        try
                        {
                            await _live
                                .Inner.StopSendingAsync(StreamResetCode.Cancel, token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // The terminal frame already went out; the detached WebSocket RESET cancel goes out without resetting.
                        }
                    }
                }
                catch (Exception ex) when (terminal && !refused && _live.NoOneElseEnds(ex))
                {
                    await _live.AbandonAsync(token).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    if (writing)
                    {
                        _live.EndTerminalWrite();
                    }

                    if (held)
                    {
                        _live.WriteLock.Release();
                    }

                    linked?.Dispose();
                    deadline?.Dispose();
                    _live.ReleaseUser();
                }
            }

            private ValueTask WriteInnerAsync(
                ReadOnlyMemory<byte> frame,
                int charged,
                CancellationToken cancellationToken
            )
            {
                if (charged > 0 && _live.Inner is IPrechargedWrite chargedWrite)
                {
                    // The session holds the frame's payload and 64 bytes for the object that holds it (OT-SES-930); the
                    // transport is told how much of the frame's charge the session already holds, and holds the rest.
                    return chargedWrite.WriteChargedAsync(frame, charged, cancellationToken);
                }

                return _live.Inner.WriteAsync(frame, cancellationToken);
            }

            public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(
                CancellationToken cancellationToken
            )
            {
                var raw = await _live.Inner.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (_live.ChargeRead is { } charge && !charge(raw))
                {
                    throw new OperationCanceledException(
                        "The session is closing: a message passed its budget."
                    );
                }

                if (raw.Length == 0 || raw.Span.SequenceEqual(EndFrame.Span))
                {
                    _live.ClientEnded = true;
                }

                return raw;
            }

            public async ValueTask FinishAsync(CancellationToken cancellationToken)
            {
                if (!_live.TryAddUser())
                {
                    throw new OperationCanceledException();
                }

                var held = false;
                try
                {
                    await _live.WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    held = true;
                    ThrowIfStopping(cancellationToken);
                    await _live.Inner.FinishAsync(cancellationToken).ConfigureAwait(false);
                    _live.MarkHandlerFinished();
                }
                finally
                {
                    if (held)
                    {
                        _live.WriteLock.Release();
                    }

                    _live.ReleaseUser();
                }
            }

            public ValueTask StopSendingAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            ) => _live.Inner.StopSendingAsync(code, cancellationToken);

            public async ValueTask ResetAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            )
            {
                // A re-judge owns the ending. A handler reset while that entry is in flight would close
                // the channel under the PROBLEM write or under disposal of the gate.
                if (!_live.TryAddUser())
                {
                    return;
                }

                var held = false;
                try
                {
                    await _live.WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    held = true;
                    // The handler's own reset is the stream's one ending (OT-SES-330, OT-SES-501): it is claimed
                    // under the lock, so a later write is refused and a re-judge writes no PROBLEM after it.
                    if (!_live.TryClaimIdleTerminal())
                    {
                        return;
                    }

                    await _live
                        .Inner.ResetAsync(code, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (held)
                    {
                        _live.WriteLock.Release();
                    }

                    _live.ReleaseUser();
                }
            }

            public ValueTask WriteTerminalAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            ) => WriteTerminalCoreAsync(frame, stopSending: null, cancellationToken);

            public ValueTask WriteProblemTerminalAsync(
                ReadOnlyMemory<byte> frame,
                StreamResetCode stopSending,
                CancellationToken cancellationToken
            ) => WriteTerminalCoreAsync(frame, stopSending, cancellationToken);

            // A message that is refused is released before the PROBLEM that answers it is queued (OT-SES-353).
            private void ReleaseReadForProblem(ReadOnlyMemory<byte> frame)
            {
                if (frame.Length > 0 && frame.Span[0] == (byte)FrameType.Problem)
                {
                    _live.ReleaseRead?.Invoke();
                }
            }

            private async ValueTask WriteTerminalCoreAsync(
                ReadOnlyMemory<byte> frame,
                StreamResetCode? stopSending,
                CancellationToken cancellationToken
            )
            {
                ReleaseReadForProblem(frame);
                if (!_live.TryAddUser())
                {
                    throw new OperationCanceledException();
                }

                var held = false;
                var writing = false;
                var refused = false;
                // OT-SES-944: one deadline for the whole terminal write, counted from now and including the wait for the
                // writer of the stream. When it passes, the failure below ends the stream with the reset internal-error.
                var (linked, deadline) = _live.TerminalWriteScope(cancellationToken);
                var bounded = linked.Token;
                try
                {
                    await _live.WriteLock.WaitAsync(bounded).ConfigureAwait(false);
                    held = true;
                    // The terminal in flight owns the stream's one ending: from here no reset or PROBLEM of the
                    // session's own claims the stream until this write has failed or finished (OT-SES-330).
                    if (!_live.TryBeginTerminalWrite())
                    {
                        refused = true;
                        bounded.ThrowIfCancellationRequested();
                        throw new OperationCanceledException();
                    }

                    writing = true;

                    await _live.Inner.WriteAndFinishAsync(frame, bounded).ConfigureAwait(false);
                    var stopClientAfterTerminal =
                        _live.CompleteTerminalWriteAndTakeDeferredClientStop(
                            hasExplicitStop: stopSending is not null,
                            out var claimExplicitStop
                        );
                    if (stopSending is { } code && claimExplicitStop)
                    {
                        // OT-SES-332: a PROBLEM sent before the client's END stops the client's sending.
                        await _live.Inner.StopSendingAsync(code, bounded).ConfigureAwait(false);
                    }
                    else if (stopClientAfterTerminal)
                    {
                        try
                        {
                            await _live
                                .Inner.StopSendingAsync(StreamResetCode.Cancel, bounded)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // The terminal frame already went out; the detached WebSocket RESET cancel goes out without resetting.
                        }
                    }
                }
                catch (Exception ex) when (!refused && _live.NoOneElseEnds(ex))
                {
                    // The terminal frame failed, so the stream has no ending: it ends with the reset of OT-SES-259 and
                    // the failure goes on to the caller (see LiveStream.NoOneElseEnds). A reset that fails in turn
                    // replaces the exception: the stream is marked ended before it is sent.
                    await _live.AbandonAsync(bounded).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    if (writing)
                    {
                        _live.EndTerminalWrite();
                    }

                    if (held)
                    {
                        _live.WriteLock.Release();
                    }

                    linked.Dispose();
                    deadline.Dispose();
                    _live.ReleaseUser();
                }
            }

            private void ThrowIfStopping(CancellationToken cancellationToken)
            {
                if (_live.RefuseWrite())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new OperationCanceledException();
                }
            }
        }
    }
}
