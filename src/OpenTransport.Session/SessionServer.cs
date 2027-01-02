// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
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
    private Func<SessionScopeContext, CancellationToken, ValueTask>? _hostScopeRefresh;

    // Under _gate. Set from the store of an accepted REFRESH until the scope refresh hook has
    // settled, so that no new hub call starts with the new principal over the old scoped state. The
    // wait covers the REFRESHED write, the concurrent re-judge of the live streams (one
    // RejudgeDeadline per stream) and the hook; RefreshValidationDeadline bounds the hook only.
    private TaskCompletionSource? _scopeRefreshPending;

    // A scope refresh hook that was still running when the session stopped waiting for it. The
    // scope it uses is not disposed before it has finished.
    private Task? _abandonedScopeRefresh;
    private readonly Dictionary<string, IRecordHub> _recordHubs;
    private readonly Dictionary<string, LiveStream> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _channelWaits = new(
        StringComparer.Ordinal
    );

    // Never disposed: an abandoned HELLO (or other control) write may still Release after DisposeAsync, and a
    // DrainAsync waiting on the gate must not hang on ObjectDisposedException (same pattern as SessionClient).
    private readonly ControlWriteLock _controlWrite = new();
    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _refreshReceipts = [];
    private readonly List<LiveStream> _live = [];
    private readonly CancellationTokenSource _runCts = new();
    private CancellationToken _sessionToken;

    // OT-SES-266. _holdCts stops what starts calls: the accept loop, the read of an OPEN and the judging of a call. A
    // handler's token is the session's own and is cancelled at once; this one is cancelled only when nothing more may
    // start: at an end this side made, and for an end that delivers when heldInputDeadline passed or the credential
    // lapsed. _settled completes when no call of the ended session is waiting for anything, and the handler scope is
    // not disposed before. All under _gate.
    private readonly CancellationTokenSource _holdCts = new();

    // Read once: calls outlive the source, which goes when the session is disposed and nothing of it waits.
    private readonly CancellationToken _holdToken;
    private Task _holdCancel = Task.CompletedTask;
    private bool _holdReleased;
    private readonly TaskCompletionSource _settled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private ITimer? _holdTimer;
    private bool _holding;
    private bool _holdOver;
    private bool _credentialRevoked;
    private bool _acceptDrained;
    private SessionPrincipal? _principal;

    // Set under _gate as soon as ValidateAsync returns a non-null principal, before HoldAuthentication /
    // scope factory / AwaitServerHelloAsync. Cleared when the principal commits or the session ends.
    private SessionPrincipal? _pendingPrincipal;
    private Func<long>? _captureRecoveryGeneration;
    private Action? _requestRecoveryAfterAuthRace;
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
    private Func<IOpenTransportExceptionMapper?> _resolveExceptionMapper;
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
    private bool _ran;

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
        _holdToken = _holdCts.Token;
        _buffer = new LocalSessionBuffer(options.SessionBufferBytes);
        _rateLimiter = options.RateLimiter;
        var configuredMapper = options.ExceptionMapper;
        _resolveExceptionMapper = () => configuredMapper;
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
    /// Attaches the lookup of an unhandled exception mapper of the hosting binding (for example
    /// from DI) when <see cref="SessionOptions.ExceptionMapper"/> was left unset. The lookup runs
    /// for each mapped exception, inside the fail-closed guard. Call before <see cref="Start"/>.
    /// </summary>
    internal void UseExceptionMapper(Func<IOpenTransportExceptionMapper?> resolveMapper)
    {
        ArgumentNullException.ThrowIfNull(resolveMapper);
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException(
                    "The exception mapper is attached before the server starts."
                );
            }

            _resolveExceptionMapper = resolveMapper;
        }
    }

    // A ProblemException is the handler's own answer and a failed transport write is not a handler
    // exception: neither is offered to the mapper. peerStream is the call's stream where its
    // MESSAGE, END and PROBLEM writes can fail. willWriteProblem is false when the call already has its ending: the
    // exception is then only observed, and a ProblemException is reported as unhandled.
    private async ValueTask<Problem> MapUnhandledExceptionAsync(
        OperationDescriptor descriptor,
        CallContext context,
        Exception exception,
        bool transportWriteFault,
        bool willWriteProblem,
        IDuplexStream? peerStream,
        bool ownerStopping,
        CancellationToken cancellationToken
    )
    {
        if (exception is ProblemException raised)
        {
            if (!willWriteProblem)
            {
                _options.OnExceptionMapped?.Invoke(
                    context,
                    raised,
                    new ExceptionMappingOutcome(
                        ProblemCodes.InternalError,
                        MapperFound: false,
                        MapperException: null,
                        ResultCollapsed: false
                    )
                );
                return ProblemCodes.InternalError;
            }

            return EncodableOrInternal(
                descriptor.Key,
                ProblemCodes.FilterHandlerProblem(descriptor, raised.Problem)
            );
        }

        ThrowIfEndedByOwner(exception, transportWriteFault, peerStream, ownerStopping);
        if (transportWriteFault)
        {
            _options.OnExceptionMapped?.Invoke(
                context,
                exception,
                new ExceptionMappingOutcome(
                    ProblemCodes.InternalError,
                    MapperFound: false,
                    MapperException: null,
                    ResultCollapsed: false,
                    TransportWriteFault: true
                )
            );
            return ProblemCodes.InternalError;
        }

        ExceptionMappingOutcome outcome;
        try
        {
            outcome = await ExceptionMapping
                .MapWithOutcomeAsync(
                    _resolveExceptionMapper,
                    descriptor,
                    context,
                    exception,
                    cancellationToken,
                    willWriteProblem
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The mapper gave up on the cancelled token: the host still reports what it was given.
            ThrowIfEndedByOwner(exception, transportWriteFault, peerStream, ownerStopping);
            _options.OnExceptionMapped?.Invoke(
                context,
                exception,
                new ExceptionMappingOutcome(
                    ProblemCodes.InternalError,
                    MapperFound: true,
                    MapperException: null,
                    ResultCollapsed: false
                )
            );
            if (willWriteProblem)
            {
                throw;
            }

            return ProblemCodes.InternalError;
        }

        ThrowIfEndedByOwner(exception, transportWriteFault, peerStream, ownerStopping);
        if (outcome.ShouldReport)
        {
            _options.OnExceptionMapped?.Invoke(context, exception, outcome);
        }

        return willWriteProblem
            ? EncodableOrInternal(descriptor.Key, outcome.Problem)
            : outcome.Problem;
    }

    // A failed END or PROBLEM with which the session itself ends a call's stream: reported, never mapped.
    private void ReportTransportWriteFault(CallContext context, Exception exception) =>
        _options.OnExceptionMapped?.Invoke(
            context,
            exception,
            new ExceptionMappingOutcome(
                ProblemCodes.InternalError,
                MapperFound: false,
                MapperException: null,
                ResultCollapsed: false,
                TransportWriteFault: true
            )
        );

    // A failed call scope initializer is only reported: it is never offered to the mapper, and a
    // ProblemException it raises is not an application problem.
    private void ReportCallScopeInitializerFailure(
        CallContext context,
        Exception exception,
        IDuplexStream peerStream,
        bool ownerStopping
    )
    {
        ThrowIfEndedByOwner(exception, transportWriteFault: false, peerStream, ownerStopping);
        _options.OnExceptionMapped?.Invoke(
            context,
            exception,
            new ExceptionMappingOutcome(
                ProblemCodes.InternalError,
                MapperFound: false,
                MapperException: null,
                ResultCollapsed: false,
                CallScopeInitializerFault: true
            )
        );
    }

    // A failed hub operation hook is only reported: it is never offered to the mapper, and a
    // ProblemException it raises is not an application problem.
    private void ReportHubOperationHookFailure(
        CallContext context,
        Exception exception,
        IDuplexStream peerStream,
        bool ownerStopping
    )
    {
        ThrowIfEndedByOwner(exception, transportWriteFault: false, peerStream, ownerStopping);
        _options.OnExceptionMapped?.Invoke(
            context,
            exception,
            new ExceptionMappingOutcome(
                ProblemCodes.InternalError,
                MapperFound: false,
                MapperException: null,
                ResultCollapsed: false,
                HubOperationHookFault: true
            )
        );
    }

    // A cancellation while the session is ending, of a write the peer's reset stopped, or while the
    // call is Stopping from an owner path before CallCts cancels, is no handler failure: it goes on
    // as the cancellation it is, unmapped and unreported (OT-SES-410). ownerStopping is
    // live.Stopping && !(transportWriteFault && live.TerminalWriteAbandoned) so OT-SES-944 abandoned
    // terminal writes still report.
    private void ThrowIfEndedByOwner(
        Exception exception,
        bool transportWriteFault,
        IDuplexStream? peerStream,
        bool ownerStopping
    )
    {
        if (
            exception is OperationCanceledException
            && (
                IsEnding()
                || ownerStopping
                || (transportWriteFault && peerStream?.PeerReset is not null)
            )
        )
        {
            ExceptionDispatchInfo.Throw(exception);
        }
    }

    private Problem EncodableOrInternal(string operationKey, Problem problem)
    {
        var sent = ProblemCodes.EncodeOrInternal(_transport.Codec, problem).Problem;
        if (ProblemCodes.IsDowngrade(problem, sent))
        {
            _options.OnProblemDowngraded?.Invoke(operationKey);
        }

        return sent;
    }

    /// <summary>
    /// Attaches the refresh hook of a scope the hosting binding built itself and owns
    /// (<see cref="SessionHandlerScope.OnCredentialRefreshed"/>). Call before <see cref="Start"/>.
    /// </summary>
    internal void UseScopeRefresh(
        Func<SessionScopeContext, CancellationToken, ValueTask> onCredentialRefreshed
    )
    {
        ArgumentNullException.ThrowIfNull(onCredentialRefreshed);
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException(
                    "The scope refresh hook is attached before the server starts."
                );
            }

            _hostScopeRefresh = onCredentialRefreshed;
        }
    }

    /// <summary>
    /// Disposes a session scope. When an abandoned refresh hook of this session still runs, the
    /// scope is disposed after the hook has finished, and this returns without waiting for it.
    /// </summary>
    internal ValueTask DisposeAfterScopeRefreshAsync(IAsyncDisposable scope)
    {
        Task? hook;
        lock (_gate)
        {
            hook = _abandonedScopeRefresh;
        }

        // A call of an ended session that still waits for its handler or its input keeps the scope (OT-SES-266).
        bool held;
        lock (_gate)
        {
            held = !_settled.Task.IsCompleted && (_holding || Delivers);
        }

        if (held)
        {
            hook = hook is null ? _settled.Task : Task.WhenAll(hook, _settled.Task);
        }

        if (hook is null || hook.IsCompleted)
        {
            return scope.DisposeAsync();
        }

        _ = DisposeAfterAbandonedHookAsync(hook, scope, _options.OnSessionScopeFault);
        return ValueTask.CompletedTask;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The session is already gone when this disposal runs; a failure is reported, and nothing awaits this task to receive it."
    )]
    private static async Task DisposeAfterAbandonedHookAsync(
        Task hook,
        IAsyncDisposable scope,
        Action<SessionScopeFaultKind, Exception?>? onFault
    )
    {
        await hook.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Fire-and-forget: a throw would only surface as an unobserved task exception, so the
            // report is where this failure ends.
            onFault?.Invoke(SessionScopeFaultKind.LateDisposalFailed, ex);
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

    internal SessionCodecKind Codec => _transport.Codec;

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
    /// Tests observe the session as the calls and record patches held for a scope refresh are about
    /// to be released. Production leaves it null.
    /// </summary>
    internal Action? BeforeReleaseScopeRefreshHold;

    /// <summary>
    /// The disposal of a scope whose factory the handshake stopped waiting for;
    /// <see langword="null"/> when there was none. Tests await it.
    /// </summary>
    internal Task? LateScopeDisposal { get; private set; }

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
    /// Tests observe that <see cref="RejudgeLiveAsync"/> has finished every branch of one refresh pass.
    /// Production leaves it null.
    /// </summary>
    internal Action? OnRejudgeLiveFinished;

    /// <summary>
    /// Tests run here once the credential is accepted and the handshake timer is disposed, before the pending
    /// server <c>HELLO</c> write is awaited (and before <see cref="IsReady"/>). Production leaves it null.
    /// </summary>
    internal Action? OnBecameReady;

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
    /// Test hook: runs on the pool task started by <c>MarkStoppingAndEnsureCancelStarted</c> before
    /// <c>CancelCall</c>, so a demote/reset can leave <c>Stopping</c> true while <c>CallCts</c> is still live.
    /// </summary>
    internal Action? BeforeCancelCall;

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
        Volatile.Write(ref _ran, true);
        _transport.DatagramReceived += OnDatagram;
        _sessionToken = linked.Token;
        var accept = AcceptLoopAsync(_holdToken);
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
                EndHold();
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

                lock (_gate)
                {
                    _acceptDrained = true;
                    SettleIfIdleLocked();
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

        // Before the handlers are cancelled: a call that is still to start learns that it may (OT-SES-266).
        EndHold();
        try
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Dispose already released the source.
        }
    }

    // The end of the session delivers: the peer closed with a code other than protocol-violation, or the connection was
    // lost (OT-SES-266).
    private bool Delivers =>
        _transport.CloseCode is not null && _transport is IDeliveringSession { Delivers: true };

    // Once the credential's expiry plus grace has passed, or the server has learned of its revocation, no handler of the
    // session starts or is given more (OT-SES-225, OT-SES-266).
    private bool CredentialLapsed =>
        Volatile.Read(ref _credentialRevoked) || CredentialRemaining <= TimeSpan.Zero;

    // What is left of the credential's lifetime and grace; no bound for a session that has none. A deadline is several
    // words, so it is read under the lock that a refresh writes it under.
    private TimeSpan CredentialRemaining
    {
        get
        {
            lock (_gate)
            {
                return _deadline is { } deadline
                    ? deadline.Remaining(_options.TimeProvider)
                    : TimeSpan.MaxValue;
            }
        }
    }

    // The session ended and nothing of what had arrived is given to anyone (OT-SES-266).
    private bool Withholds =>
        _transport.CloseCode is not null
        && (!Delivers || Volatile.Read(ref _holdOver) || CredentialLapsed);

    // No call starts: the session is ending and is not one whose held calls still run (OT-SES-266).
    private bool Refusing => IsEnding() && (!Delivers || Withholds);

    /// <summary>True while calls of a session that ended delivering may still wait (OT-SES-266).</summary>
    internal bool MayHold => Delivers && !_settled.Task.IsCompleted;

    /// <summary>True once an end that delivers armed its <c>heldInputDeadline</c>.</summary>
    internal bool Holding
    {
        get
        {
            lock (_gate)
            {
                return _holding;
            }
        }
    }

    /// <summary>Completes when no call of the ended session waits for its handler or its input (OT-SES-266).</summary>
    internal Task WhenHeldSettled => _settled.Task;

    // Called once the session is ending. An end that delivers holds what arrived for heldInputDeadline; any other holds
    // nothing.
    private void EndHold()
    {
        if (!Delivers)
        {
            StopHolding();
            return;
        }

        lock (_gate)
        {
            if (_holding || _holdOver)
            {
                return;
            }

            // Held no longer than the credential holds: at its end what is held goes (OT-SES-266).
            var due = CredentialRemaining;
            if (due > _options.HeldInputDeadline)
            {
                due = _options.HeldInputDeadline;
            }

            if (due > TimeSpan.Zero)
            {
                _holding = true;
                _holdTimer = _options.TimeProvider.CreateTimer(
                    static state => ((SessionServer)state!).StopHolding(),
                    this,
                    due,
                    Timeout.InfiniteTimeSpan
                );
                return;
            }
        }

        StopHolding();
    }

    // Drops the input no handler has taken and starts no further call of the session (OT-SES-266).
    private void StopHolding()
    {
        LiveStream[] live;
        ITimer? timer;
        lock (_gate)
        {
            if (_holdOver)
            {
                return;
            }

            Volatile.Write(ref _holdOver, true);
            timer = _holdTimer;
            _holdTimer = null;
            live = [.. _live];
        }

        timer?.Dispose();

        // Input of a session that has not ended is untouched: this also runs as the session starts its own close.
        if (_transport.CloseCode is not null)
        {
            foreach (var stream in live)
            {
                (stream.Inner as IDroppableStream)?.DropUnread();
            }
        }

        lock (_gate)
        {
            if (!_holdReleased)
            {
                // The callbacks run on the pool: a revocation calls this under the lock of its host's sessions.
                _holdCancel = _holdCts.CancelAsync();
            }

            _settled.TrySetResult();
            ReleaseHoldLocked();
        }
    }

    // Releases the source once the session is disposed and no call of it waits. StopHolding cancels only before this.
    private void ReleaseHoldLocked()
    {
        if (_disposed == 0 || _holdReleased || !_settled.Task.IsCompleted)
        {
            return;
        }

        _holdReleased = true;
        _ = DisposeHoldAsync(_holdCancel);
    }

    private async Task DisposeHoldAsync(Task cancel)
    {
        try
        {
            await cancel.ConfigureAwait(false);
        }
        finally
        {
            _holdCts.Dispose();
        }
    }

    private void SettleIfIdleLocked()
    {
        if (_acceptDrained && _openOperations == 0)
        {
            _holdTimer?.Dispose();
            _holdTimer = null;
            _settled.TrySetResult();
            ReleaseHoldLocked();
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
            // OT-SES-945: DRAIN hit the 30 s bound and closed overloaded — do not wait DrainDeadline.
            if (_transport.CloseCode is not null)
            {
                return;
            }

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
    public ValueTask RevokeAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _credentialRevoked, true);
        if (_transport.CloseCode is not null)
        {
            StopHolding();
        }

        return CloseAsync(SessionCloseCode.AuthExpired, cancellationToken);
    }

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
    /// Whether this session has a non-anonymous principal available for outage recovery collect
    /// (#251 R7), including ready sessions, post-auth pre-ready handshakes, and held sessions that
    /// still retain their principal.
    /// </summary>
    internal bool TryGetAuthenticatedSubject(
        [NotNullWhen(true)] out string? subject,
        [NotNullWhen(true)] out string? issuer
    )
    {
        lock (_gate)
        {
            var principal = _principal ?? _pendingPrincipal;
            if (_disposed != 0 || _anonymous || principal is null)
            {
                subject = null;
                issuer = null;
                return false;
            }

            subject = principal.Subject;
            issuer = principal.Issuer;
            return true;
        }
    }

    /// <summary>
    /// Wires the host's recovery-generation counter so a mid-validation race with
    /// <see cref="IOpenTransportRevocationTarget.CollectActiveSubjects"/> schedules another R7 pass.
    /// </summary>
    internal void UseSubjectRevocationRaceGuard(
        Func<long> captureGeneration,
        Action requestRecovery
    )
    {
        ArgumentNullException.ThrowIfNull(captureGeneration);
        ArgumentNullException.ThrowIfNull(requestRecovery);
        _captureRecoveryGeneration = captureGeneration;
        _requestRecoveryAfterAuthRace = requestRecovery;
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
        var closed = false;
        lock (_gate)
        {
            var matches =
                !_anonymous && _principal is not null && _principal.MatchesSubject(subject, issuer);
            if (matches)
            {
                // Whatever the state: a peer close that arrives before a close of this side delivers nothing.
                Volatile.Write(ref _credentialRevoked, true);
            }

            // Read once: a close that arrives after this is met by the mark above.
            if (_transport.CloseCode is not null)
            {
                closed = matches;
            }
            else if (_disposed != 0 || _closing)
            {
                return false;
            }
            else if (!_ready)
            {
                _revokedSubjects ??= [];
                _revokedSubjects.Add((subject, issuer));
                return false;
            }
            else if (!matches)
            {
                return false;
            }
            else
            {
                _closing = true;
                EndChannelWaitsLocked();
                return true;
            }
        }

        if (closed)
        {
            // The session is closed already, so it is not counted; what it holds goes (OT-SES-266).
            StopHolding();
        }

        return false;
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
            _pendingPrincipal = null;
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
            if (run is null && !Volatile.Read(ref _ran))
            {
                // A server that never ran holds nothing.
                StopHolding();
            }

            StopTimers();
            SessionHandlerScope? ownedScope;
            lock (_gate)
            {
                ownedScope = _ownedScope;
                _ownedScope = null;
            }

            try
            {
                if (ownedScope is not null)
                {
                    await DisposeAfterScopeRefreshAsync(ownedScope).ConfigureAwait(false);
                }
            }
            finally
            {
                _runCts.Dispose();
                lock (_gate)
                {
                    ReleaseHoldLocked();
                }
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
    /// <paramref name="onFailure"/> is told the exception, or <see langword="null"/> when the deadline
    /// passed, after the close.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-222 and OT-SES-261 bound application credential work. Expiry or any throw closes internal-error and the text is not a wire value. A result that arrives later is not applied."
    )]
    private async Task<bool> CompletesWithinDeadlineAsync(
        Task work,
        CancellationToken deadline,
        CancellationToken sessionToken,
        Action<Exception?>? onFailure = null,
        Func<SessionCloseCode>? expiredClose = null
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
        catch (Exception ex)
        {
            Observe(work);
            // A cancellation at the passed deadline is the timeout, also from work that obeyed it.
            var expired = ex is OperationCanceledException && deadline.IsCancellationRequested;
            // The report comes after the close: a report that throws leaves no session open.
            try
            {
                if (_transport.CloseCode is null)
                {
                    // OT-SES-222 / P148: when the answering HELLO is still untaken, a handshake-budget expiry
                    // during validation closes handshake-timeout (the HELLO bound), not internal-error.
                    var code =
                        expired && expiredClose is not null
                            ? expiredClose()
                            : SessionCloseCode.InternalError;
                    await CloseAsync(code, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                onFailure?.Invoke(expired ? null : ex);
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

    // Records the task so tests can await it; returning void transfers ownership of cts cleanly.
    private void ScheduleLateScopeDisposal(
        Task<SessionHandlerScope> task,
        CancellationTokenSource? cts,
        Action<SessionScopeFaultKind, Exception?>? onFault,
        bool reportFactoryFailure
    ) => LateScopeDisposal = DisposeLateScopeAsync(task, cts, onFault, reportFactoryFailure);

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A late scope disposal runs after the handshake gave up on the factory; a failure is reported, and nothing awaits this task to receive it."
    )]
    private static async Task DisposeLateScopeAsync(
        Task<SessionHandlerScope> task,
        CancellationTokenSource? cts,
        Action<SessionScopeFaultKind, Exception?>? onFault,
        bool reportFactoryFailure
    )
    {
        // The report is the host's code: the source is released also when it throws.
        try
        {
            SessionHandlerScope? scope;
            try
            {
                scope = await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The factory honored the cancellation after the handshake gave up on it; the
                // timeout or shutdown already ended the session.
                return;
            }
            catch (Exception ex)
            {
                // Fire-and-forget: a throw would only surface as an unobserved task exception, so
                // the report is where this failure ends.
                if (reportFactoryFailure)
                {
                    onFault?.Invoke(SessionScopeFaultKind.FactoryFailed, ex);
                }

                return;
            }

            try
            {
                if (scope is not null)
                {
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Fire-and-forget: a throw would only surface as an unobserved task exception, so
                // the report is where this failure ends.
                onFault?.Invoke(SessionScopeFaultKind.LateDisposalFailed, ex);
            }
        }
        finally
        {
            cts?.Dispose();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A record hub list or operation key that throws closes the session internal-error and disposes the scope; the exception text is not a wire value."
    )]
    private static bool TryCollectRecordHubs(
        IReadOnlyList<IRecordHub>? recordHubs,
        out Dictionary<string, IRecordHub> map,
        out Exception? fault
    )
    {
        map = new Dictionary<string, IRecordHub>(StringComparer.Ordinal);
        fault = null;
        if (recordHubs is null)
        {
            return true;
        }

        try
        {
            foreach (var hub in recordHubs)
            {
                if (hub is null)
                {
                    return false;
                }

                var operationKey = hub.OperationKey;
                if (string.IsNullOrEmpty(operationKey) || !map.TryAdd(operationKey, hub))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            fault = ex;
            return false;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failing scope attach closes the session internal-error and disposes the scope; the exception text is not a wire value."
    )]
    private bool TryAttachScope(SessionHandlerScope scope, out Exception? fault)
    {
        fault = null;
        if (scope.Attach is null)
        {
            return true;
        }

        try
        {
            scope.Attach(this);
            return true;
        }
        catch (Exception ex)
        {
            fault = ex;
            return false;
        }
    }

    // Closes before it reports: a report that throws leaves no session open and cannot change the
    // close code.
    private async ValueTask CloseForScopeFaultAsync(
        SessionScopeFaultKind kind,
        Exception? exception,
        CancellationToken cancellationToken
    )
    {
        // CloseAsync returns before the WebTransport close capsule finishes; do not retain a caller
        // token that SessionServer.CloseAsync / RunAsync will cancel or dispose (OT-SES-240 / N19).
        _ = cancellationToken;
        try
        {
            await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _options.OnSessionScopeFault?.Invoke(kind, exception);
        }
    }

    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? ownedHandshakeCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var handshakeCts = ownedHandshakeCts;
        var handshakeGate = new object();
        var handshakeDisposed = false;
        // Disposed here until the session takes ownership of it.
        SessionHandlerScope? createdScope = null;
        Task? serverHelloWrite = null;
        var serverHelloAwaited = false;
        try
        {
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
            // OT-SES-211 / OT-SES-222 (P148): hand HELLO to the transport without awaiting it so AUTHENTICATE can still
            // arrive under the handshake deadline. The answering HELLO write is bounded by that deadline (handshakeCts),
            // not by OT-SES-945. _controlWrite keeps later control frames behind this write.
            serverHelloWrite = WriteControlAsync(
                    serverHello,
                    handshakeCts.Token,
                    ControlWriteBound.AnsweringHello
                )
                .AsTask();
            async ValueTask AwaitServerHelloAsync()
            {
                serverHelloAwaited = true;
                // WaitAsync so a transport write that ignores cancellation still yields at the handshake deadline
                // (OT-SES-222 / P148), including on the WebSocket where OT-SES-943's stuck-frame timer is longer.
                await serverHelloWrite!.WaitAsync(handshakeCts.Token).ConfigureAwait(false);
                // Taken HELLO: drop the handshake timer on every path (accepted, refused, version-mismatch).
                _handshakeTimer?.Dispose();
                _handshakeTimer = null;
            }

            if (versionMismatch)
            {
                // OT-SES-210 / OT-SES-222 (P148): the answering HELLO stays under the handshake deadline. A stalled write
                // closes handshake-timeout; only a taken HELLO is followed by version-mismatch.
                try
                {
                    await AwaitServerHelloAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (handshakeCts.IsCancellationRequested
                        && !cancellationToken.IsCancellationRequested
                    )
                {
                    if (_transport.CloseCode is null)
                    {
                        await CloseAsync(SessionCloseCode.HandshakeTimeout, CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The control stream write failed; the mandatory version-mismatch close below still runs.
                }

                await CloseAsync(SessionCloseCode.VersionMismatch, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            SessionFrame? second;
            try
            {
                second = await ReadControlAsync(handshakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!serverHelloAwaited)
                {
                    Observe(serverHelloWrite!);
                    serverHelloAwaited = true;
                }

                throw;
            }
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
                    // OT-SES-221 / OT-SES-222 (P148): a refused AUTHENTICATE waits for the answering HELLO under the
                    // handshake deadline. A stalled HELLO closes handshake-timeout with no PROBLEM; only a taken HELLO
                    // is followed by the refusing PROBLEM 401.
                    try
                    {
                        await AwaitServerHelloAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (handshakeCts.IsCancellationRequested
                            && !cancellationToken.IsCancellationRequested
                        )
                    {
                        if (_transport.CloseCode is null)
                        {
                            await CloseAsync(
                                    SessionCloseCode.HandshakeTimeout,
                                    CancellationToken.None
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }
                    catch (OperationCanceledException)
                        when (!cancellationToken.IsCancellationRequested)
                    {
                        // The control stream write failed; the mandatory Unauthenticated close below still runs.
                    }

                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                    return;
                }

                principal = null;
            }
            else
            {
                // Like the refresh validation (OT-SES-261), the validator runs on the thread pool: one that blocks
                // its caller or throws before it returns a task still leaves the control loop at the handshake budget.
                var validateToken = handshakeCts.Token;
                var recoveryGeneration = _captureRecoveryGeneration?.Invoke() ?? 0L;
                var validating = Task.Run(
                    () => _validator.ValidateAsync(token, now, validateToken).AsTask(),
                    CancellationToken.None
                );
                if (
                    !await CompletesWithinDeadlineAsync(
                            validating,
                            handshakeCts.Token,
                            cancellationToken,
                            expiredClose: () =>
                                serverHelloWrite is { IsCompletedSuccessfully: false }
                                    ? SessionCloseCode.HandshakeTimeout
                                    : SessionCloseCode.InternalError
                        )
                        .ConfigureAwait(false)
                )
                {
                    return;
                }

                var validation = await validating.ConfigureAwait(false);

                if (!validation.Accepted || validation.Principal is null)
                {
                    // OT-SES-221 / OT-SES-222 (P148): a refused AUTHENTICATE waits for the answering HELLO under the
                    // handshake deadline. A stalled HELLO closes handshake-timeout with no PROBLEM; only a taken HELLO
                    // is followed by the refusing PROBLEM 401.
                    try
                    {
                        await AwaitServerHelloAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (handshakeCts.IsCancellationRequested
                            && !cancellationToken.IsCancellationRequested
                        )
                    {
                        if (_transport.CloseCode is null)
                        {
                            await CloseAsync(
                                    SessionCloseCode.HandshakeTimeout,
                                    CancellationToken.None
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }
                    catch (OperationCanceledException)
                        when (!cancellationToken.IsCancellationRequested)
                    {
                        // The control stream write failed; the mandatory Unauthenticated close below still runs.
                    }

                    await RefuseAuthenticateAsync().ConfigureAwait(false);
                    return;
                }

                principal = validation.Principal;
                lock (_gate)
                {
                    if (_disposed == 0 && !_closing)
                    {
                        _pendingPrincipal = principal;
                    }
                }

                if (
                    _captureRecoveryGeneration is not null
                    && _captureRecoveryGeneration() != recoveryGeneration
                )
                {
                    _requestRecoveryAfterAuthRace?.Invoke();
                }

                expiry = CredentialExpiry.Cap(
                    now,
                    validation.Expiry,
                    _options.MaximumCredentialLifetime
                );
                if (!CredentialExpiry.IsLaterThan(expiry, now))
                {
                    lock (_gate)
                    {
                        _pendingPrincipal = null;
                    }

                    // OT-SES-221 / OT-SES-222 (P148): a refused AUTHENTICATE waits for the answering HELLO under the
                    // handshake deadline. A stalled HELLO closes handshake-timeout with no PROBLEM; only a taken HELLO
                    // is followed by the refusing PROBLEM 401.
                    try
                    {
                        await AwaitServerHelloAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (handshakeCts.IsCancellationRequested
                            && !cancellationToken.IsCancellationRequested
                        )
                    {
                        if (_transport.CloseCode is null)
                        {
                            await CloseAsync(
                                    SessionCloseCode.HandshakeTimeout,
                                    CancellationToken.None
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }
                    catch (OperationCanceledException)
                        when (!cancellationToken.IsCancellationRequested)
                    {
                        // The control stream write failed; the mandatory Unauthenticated close below still runs.
                    }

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
                        _pendingPrincipal = null;
                        preScopeClosing = true;
                    }
                    else if (
                        principal is not null
                        && _revokedSubjects is not null
                        && _revokedSubjects.Contains((principal.Subject, principal.Issuer))
                    )
                    {
                        _revokedSubjects = null;
                        _pendingPrincipal = null;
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
                var handshakeToken = handshakeCts.Token;
                var scopeTask = Task.Run(
                    () => _scopeFactory(scopeContext, handshakeToken).AsTask(),
                    CancellationToken.None
                );
                var completed = false;
                var reportedFactoryFailure = false;
                try
                {
                    completed = await CompletesWithinDeadlineAsync(
                            scopeTask,
                            handshakeCts.Token,
                            cancellationToken,
                            ex =>
                            {
                                if (ex is not null)
                                {
                                    reportedFactoryFailure = true;
                                }

                                _options.OnSessionScopeFault?.Invoke(
                                    ex is null
                                        ? SessionScopeFaultKind.FactoryTimedOut
                                        : SessionScopeFaultKind.FactoryFailed,
                                    ex
                                );
                            },
                            expiredClose: () =>
                                serverHelloWrite is { IsCompletedSuccessfully: false }
                                    ? SessionCloseCode.HandshakeTimeout
                                    : SessionCloseCode.InternalError
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    // Also when the close above threw: a scope that may still arrive is disposed.
                    if (!completed)
                    {
                        _handshakeTimer?.Dispose();
                        _handshakeTimer = null;
                        lock (handshakeGate)
                        {
                            handshakeDisposed = true;
                        }

                        // Not awaited: a factory that never completes must not hold up the end of
                        // the session. Ownership of handshakeCts transfers so a still-running
                        // factory cannot observe a disposed CancellationTokenSource.
                        var lateCts = ownedHandshakeCts;
                        ownedHandshakeCts = null;
                        ScheduleLateScopeDisposal(
                            scopeTask,
                            lateCts,
                            _options.OnSessionScopeFault,
                            reportFactoryFailure: !reportedFactoryFailure
                        );
                    }
                }

                if (!completed)
                {
                    return;
                }

                createdScope = await scopeTask.ConfigureAwait(false);
                if (createdScope is null)
                {
                    await CloseForScopeFaultAsync(
                            SessionScopeFaultKind.FactoryReturnedNull,
                            null,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    return;
                }

                if (
                    !TryCollectRecordHubs(
                        createdScope.RecordHubs,
                        out scopedRecordHubs,
                        out var hubFault
                    )
                )
                {
                    await CloseForScopeFaultAsync(
                            SessionScopeFaultKind.InvalidRecordHubs,
                            hubFault,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    return;
                }

                if (!TryAttachScope(createdScope, out var attachFault))
                {
                    await CloseForScopeFaultAsync(
                            SessionScopeFaultKind.AttachFailed,
                            attachFault,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    return;
                }
            }

            // OT-SES-222 (P148): AUTHENTICATE has arrived, but the answering HELLO is still under the handshake
            // deadline until the transport has taken it. AwaitServerHelloAsync disposes the timer once taken.
            OnBecameReady?.Invoke();

            // HELLO must finish (or hit the handshake deadline) before AUTHENTICATED: same _controlWrite order.
            // OT-SES-224 / OT-SES-226: expiresIn counts from the send, so the remaining lifetime is taken only after
            // HELLO completes.
            await AwaitServerHelloAsync().ConfigureAwait(false);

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
                await RefuseAuthenticateAsync().ConfigureAwait(false);
                return;
            }

            var alreadyClosing = false;
            var revokedDuringHandshake = false;
            lock (_gate)
            {
                if (_disposed != 0 || _closing)
                {
                    _revokedSubjects = null;
                    _pendingPrincipal = null;
                    alreadyClosing = true;
                }
                else if (
                    principal is not null
                    && _revokedSubjects is not null
                    && _revokedSubjects.Contains((principal.Subject, principal.Issuer))
                )
                {
                    _revokedSubjects = null;
                    _pendingPrincipal = null;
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
                        createdScope = null;
                        if (scopedRecordHubs is not null)
                        {
                            foreach (var entry in scopedRecordHubs)
                            {
                                _recordHubs[entry.Key] = entry.Value;
                            }
                        }
                    }

                    _revokedSubjects = null;
                    _pendingPrincipal = null;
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
                return;
            }

            if (revokedDuringHandshake)
            {
                await CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var microseconds = left.Ticks / TimeSpan.TicksPerMicrosecond;
            var authenticated = FrameBytes.Encode(
                FrameType.Authenticated,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticated(codec, output, new Authenticated(microseconds))
            );
            await WriteControlAsync(authenticated, cancellationToken).ConfigureAwait(false);
            _authenticatedWritten.TrySetResult();
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested
                && handshakeCts.IsCancellationRequested
                && _transport.CloseCode is null
            )
        {
            // OT-SES-222: HELLO or AUTHENTICATE has not arrived, or the answering HELLO was not taken (handshake timer).
            // A post-authentication control abort must not close HandshakeTimeout (OT-SES-202 / OT-SES-945).
            await CloseAsync(SessionCloseCode.HandshakeTimeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            if (serverHelloWrite is not null && !serverHelloAwaited)
            {
                Observe(serverHelloWrite);
            }

            _handshakeTimer?.Dispose();
            _handshakeTimer = null;
            lock (handshakeGate)
            {
                handshakeDisposed = true;
            }

            ownedHandshakeCts?.Dispose();

            lock (_gate)
            {
                _pendingPrincipal = null;
            }

            // Last, after the closes above, so that a failing disposal stops none of them.
            if (createdScope is not null)
            {
                await createdScope.DisposeAsync().ConfigureAwait(false);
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
        Func<SessionScopeContext, CancellationToken, ValueTask>? scopeRefresh = null;
        TaskCompletionSource? scopeRefreshPending = null;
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

                // Set in the step that stores the principal, so no new hub call can see one without
                // the other.
                scopeRefresh = _ownedScope?.OnCredentialRefreshed ?? _hostScopeRefresh;
                if (scopeRefresh is not null)
                {
                    scopeRefreshPending = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    _scopeRefreshPending = scopeRefreshPending;
                }
            }
        }

        AfterRefreshLocked?.Invoke(stored);
        if (!stored)
        {
            return;
        }

        Task? refreshedWrite = null;
        try
        {
            var microseconds = left.Ticks / TimeSpan.TicksPerMicrosecond;
            var refreshed = FrameBytes.Encode(
                FrameType.Refreshed,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(microseconds))
            );
            // Start REFRESHED without awaiting it before the hook, re-judge, and scope hook: on
            // WebTransport a peer can withhold flow-control credit on the control stream alone,
            // so waiting on the write first would keep demoted streams open until expiry plus
            // grace (OT-SES-253). WriteControlAsync bounds the write itself (OT-SES-945).
            refreshedWrite = WriteControlAsync(refreshed, cancellationToken).AsTask();

            // Keep OnCredentialRefreshed before the re-judge (matching main and
            // CancelUnderWriteTests), without awaiting REFRESHED first. The hook is informative
            // (appendix A). OT-SES-260: a throw does not undo the credential.
            var hookFailed = InvokeRefreshedHook(incoming);

            // OT-SES-260 / N18: if the hook throws while REFRESHED is still not taken, close
            // internal-error at once without waiting for the re-judge, the write, or OT-SES-945.
            // The close cancels every call (OT-SES-241).
            if (hookFailed && !refreshedWrite.IsCompletedSuccessfully)
            {
                await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            // The re-judge starts when the credential is replaced and never waits for REFRESHED
            // to be taken (OT-SES-253, OT-SES-259). It runs before the scope hook: a slow scope
            // hook must not keep a stream open for a principal that lost it (OT-SES-260).
            await RejudgeLiveAsync(live, incoming, cancellationToken).ConfigureAwait(false);
            var scopeFault =
                scopeRefresh is not null && !IsEnding()
                    ? await InvokeScopeRefreshedAsync(scopeRefresh, incoming, cancellationToken)
                        .ConfigureAwait(false)
                    : null;

            // OT-SES-260 / N18: a scope-hook fault while REFRESHED is still untaken closes internal-error at once
            // without waiting for the 30 s control-write bound (same as the options hook above).
            if (scopeFault is { } fault)
            {
                if (!refreshedWrite.IsCompletedSuccessfully)
                {
                    await CloseForScopeFaultAsync(
                            fault.Kind,
                            fault.Exception,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    return;
                }

                await refreshedWrite.ConfigureAwait(false);
                refreshedWrite = null;
                await CloseForScopeFaultAsync(fault.Kind, fault.Exception, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                await refreshedWrite.ConfigureAwait(false);
                refreshedWrite = null;
                if (hookFailed)
                {
                    await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (!IsEnding())
        {
            // The new principal is stored but the scoped state may not have followed it.
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (refreshedWrite is not null)
            {
                Observe(refreshedWrite);
            }

            // After the close of a failed refresh, or with the run already cancelled, so that a
            // held call finds the session ending and never runs.
            if (scopeRefreshPending is not null)
            {
                lock (_gate)
                {
                    _scopeRefreshPending = null;
                }

                BeforeReleaseScopeRefreshHold?.Invoke();
                scopeRefreshPending.TrySetResult();
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-260: every throw or timeout from the scope refresh hook is an internal-error after the re-judge; the exception text is not a wire value."
    )]
    private async ValueTask<ScopeFault?> InvokeScopeRefreshedAsync(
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
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AbandonScopeRefresh(work);
            throw;
        }
        catch (Exception ex)
        {
            var expired = ex is OperationCanceledException && linked.IsCancellationRequested;
            AbandonScopeRefresh(work);
            return expired
                ? new ScopeFault(SessionScopeFaultKind.RefreshHookTimedOut, null)
                : new ScopeFault(SessionScopeFaultKind.RefreshHookFailed, ex);
        }
    }

    private void AbandonScopeRefresh(Task work)
    {
        Observe(work);
        lock (_gate)
        {
            _abandonedScopeRefresh = work;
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
        Justification = "OT-SES-259, OT-SES-253: the re-judge of one stream ends on its own. A transport that failed an ending (a reset that throws) must not skip the other streams, so the failure is observed here, the exception text is not a wire value, and the session closes internal-error after every stream has been judged."
    )]
    private async Task RejudgeLiveAsync(
        IReadOnlyList<LiveStream> live,
        SessionPrincipal next,
        CancellationToken cancellationToken
    )
    {
        // Each stream keeps one writer (RejudgeOneAsync / WriteLock). OT-SES-259's "goes on to the
        // next stream" means leaving a stalled stream after its own deadline, not starting demotes
        // one after another. Each branch decides (role, authorizer, MayRead) and cancels where the
        // sequential path did, on the pool so one stream's synchronous prelude cannot delay
        // scheduling the others. Call cancellation is marked Stopping then awaited under
        // rejudgeDeadline (like AuthorizeAsync / MayRead). Task count is bounded by the live
        // snapshot (at most OperationStreams).
        List<Task>? work = null;
        var failed = 0;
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

            // Pin before Task.Run (and before role-demote Cancel) so RunOperationAsync's finally cannot
            // Dispose the gate before RejudgeOneAsync enters (OT-SES-253).
            if (!stream.TryAddUser())
            {
                continue;
            }

            var roleDemoteCancel = !runAuthorizer && !checkRead;
            if (roleDemoteCancel)
            {
                // Already-decided role demote: mark Stopping and start Cancel on the pool before Task.Run
                // so handlers cannot pass RefuseWrite / read held input under pool pressure (OT-SES-253/266).
                Observe(stream.MarkStoppingAndEnsureCancelStarted());
            }

            work ??= [];
            var captured = stream;
            var capturedCheckRead = checkRead;
            var capturedAuthorizer = runAuthorizer;
            work.Add(
                Task.Run(
                    () =>
                        RejudgeOneTrackedAsync(
                            captured,
                            next,
                            capturedCheckRead,
                            capturedAuthorizer,
                            cancellationToken
                        ),
                    CancellationToken.None
                )
            );
        }

        if (work is not null)
        {
            await Task.WhenAll(work).ConfigureAwait(false);
        }

        OnRejudgeLiveFinished?.Invoke();

        if (failed != 0)
        {
            // A stream whose ending the transport refused may still be open for a principal that lost it. Every other
            // stream has been judged; the session ends, since no other ending reaches that stream. A throwing
            // cancellation callback on one CallCts is observed here as InternalError, not a faulted RunAsync.
            await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                .ConfigureAwait(false);
        }

        async Task RejudgeOneTrackedAsync(
            LiveStream stream,
            SessionPrincipal principal,
            bool readCheck,
            bool authorizer,
            CancellationToken token
        )
        {
            try
            {
                await RejudgeOneAsync(
                        stream,
                        principal,
                        readCheck,
                        authorizer,
                        token,
                        userPinned: true
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Interlocked.Exchange(ref failed, 1);
            }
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
        CancellationToken cancellationToken,
        bool userPinned = false
    )
    {
        if (!userPinned && !stream.TryAddUser())
        {
            return;
        }

        var holdLock = false;
        try
        {
            BeforeRejudgeEntry?.Invoke();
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

                    StopAndObserveCancel(stream);
                    await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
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

                    try
                    {
                        await StopAndCancelBoundedAsync(stream, bound.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancel abandoned under the re-judge deadline; reset without waiting on it.
                    }
                    catch (Exception)
                    {
                        await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                            .ConfigureAwait(false);
                        throw;
                    }

                    await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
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
                    StopAndObserveCancel(stream);
                    await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    Observe(read);
                    try
                    {
                        await StopAndCancelBoundedAsync(stream, bound.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancel abandoned under the re-judge deadline; reset without waiting on it.
                    }
                    catch (Exception)
                    {
                        await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                            .ConfigureAwait(false);
                        throw;
                    }

                    await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (allowed)
                {
                    return;
                }
            }

            // Cancel before any wait on the write lock, so a write blocked on the call token releases it.
            // Stopping is marked at once; CallCts.Cancel runs on the pool under the same rejudgeDeadline.
            try
            {
                await StopAndCancelBoundedAsync(stream, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                // A throwing Cancel callback (AggregateException) must still reset the stream at once
                // before RejudgeOneTrackedAsync records failed and WhenAll finishes (OT-SES-253).
                await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                throw;
            }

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
                    await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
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
                await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (stream.TryGetEndedState(out var stopClient))
            {
                if (stopClient)
                {
                    await StopWebSocketClientSendingAsync(stream, cancellationToken)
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
                await StopWebSocketClientSendingAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // The same deadline that armed `bound` expired while PROBLEM waited on a full stream.
                await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The transport failed the write. The stream ends with the reset of OT-SES-259, and the failure does
                // not reach the control loop (OT-SES-330, OT-SES-501).
                await AbandonAndStopWebSocketClientSendingAsync(stream, cancellationToken)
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

    /// <summary>
    /// Marks the stream stopping and awaits <c>CallCts.Cancel</c> under <paramref name="bound"/>, as
    /// AuthorizeAsync and MayRead are bounded. A blocking cancellation callback cannot outlast the
    /// re-judge deadline or stall siblings / shutdown.
    /// </summary>
    private static async Task StopAndCancelBoundedAsync(LiveStream stream, CancellationToken bound)
    {
        var cancel = stream.MarkStoppingAndEnsureCancelStarted();
        try
        {
            await cancel.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            Observe(cancel);
            throw;
        }
    }

    /// <summary>
    /// Marks stopping and starts <c>CallCts.Cancel</c> without awaiting it: used when the re-judge
    /// deadline already passed and the abandon/reset path must not block on a cancellation callback.
    /// </summary>
    private static void StopAndObserveCancel(LiveStream stream) =>
        Observe(stream.MarkStoppingAndEnsureCancelStarted());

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
            var delivers = Delivers;
            lock (_gate)
            {
                // OT-SES-266: a call whose OPEN had arrived when the session ended is taken; a queued one after DRAIN is not.
                if (
                    !_ready
                    || (_closing && !delivers)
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
        Action<StreamResetCode>? onClaimReset = null;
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

            // Step 5 (OT-SES-313): for a client channel, claim the hub's channel atomically before OT-SES-317 so a
            // second OPEN gets 409 client-already-open (not 429) and never reaches the rate-limit hook.
            LiveStream? claimedChannel = null;
            string? claimedHubKey = null;
            if (descriptor.Shape == CallShape.ClientChannel)
            {
                if (IsEnding())
                {
                    return;
                }

                claimedHubKey =
                    descriptor.HubKey
                    ?? throw new InvalidOperationException("A client channel names its hub.");

                var occupied = false;
                lock (_gate)
                {
                    if (IsEnding())
                    {
                        return;
                    }

                    if (_channels.ContainsKey(claimedHubKey))
                    {
                        occupied = true;
                    }
                    else
                    {
                        claimedChannel = CreateLive(descriptor, stream);
                        claimedChannel.Channel = new ClientChannelBox(claimedHubKey);
                        live = claimedChannel;
                        _channels.Add(claimedHubKey, claimedChannel);
                    }
                }

                if (occupied)
                {
                    await WriteStreamProblemAsync(
                            stream,
                            ProblemCodes.ClientAlreadyOpen,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }

                // OT-SES-313: release the channel claim as soon as a peer reset is read, across OT-SES-317, any
                // post-refresh OT-SES-312, and DriveClientChannelAsync join waits, until the channel joins _live.
                if (stream is IResetObservable claimResetObservable)
                {
                    var hubKeyForReset = claimedHubKey;
                    var claimedForReset = claimedChannel;
                    onClaimReset = _ => ReleaseChannelClaim(hubKeyForReset, claimedForReset);
                    claimResetObservable.ResetObserved += onClaimReset;
                    if (stream.PeerReset is not null)
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        return;
                    }
                }
            }

            // Step 6 (OT-SES-317): optional per-call rate limit runs after authentication (OT-SES-316),
            // authorization (OT-SES-312), drain (OT-SES-230), operation cap (OT-SES-951), and OT-SES-313, before
            // request body reading (OT-SES-314) and handler / hub / channel invocation.
            if (_rateLimiter is { } rateLimiter)
            {
                if (ShouldDropRateLimitCall(descriptor, stream))
                {
                    ReleaseChannelClaim(claimedHubKey, claimedChannel);
                    return;
                }

                using var serverCancelCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken
                );
                using var timeoutCts =
                    _options.RateLimitTimeout > TimeSpan.Zero
                    && _options.RateLimitTimeout <= MaxRateLimitTimerDelay
                        ? new CancellationTokenSource(
                            _options.RateLimitTimeout,
                            _options.TimeProvider
                        )
                        : null;
                using var checkCts = timeoutCts is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(
                        serverCancelCts.Token,
                        timeoutCts.Token
                    )
                    : CancellationTokenSource.CreateLinkedTokenSource(serverCancelCts.Token);

                Action<StreamResetCode>? onReset = null;
                if (stream is IResetObservable resetObservable)
                {
                    onReset = _ =>
                    {
                        // OT-SES-313: on a reset, release the claim when the server reads the reset, before signalling
                        // cancellation to the check and without waiting for the check to return.
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        CancelIgnoringDisposed(serverCancelCts);
                    };
                    resetObservable.ResetObserved += onReset;
                    if (stream.PeerReset is not null)
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        await serverCancelCts.CancelAsync().ConfigureAwait(false);
                    }
                }

                using var sessionEndRegistration = _sessionToken.Register(
                    static state =>
                    {
                        var (self, desc, strm, hubKey, claimed, cts) = ((
                            SessionServer,
                            OperationDescriptor,
                            IDuplexStream,
                            string?,
                            LiveStream?,
                            CancellationTokenSource
                        ))
                            state!;
                        if (desc.Shape == CallShape.ClientChannel)
                        {
                            self.ReleaseChannelClaim(hubKey, claimed);
                            CancelIgnoringDisposed(cts);
                        }
                        else if (
                            desc.Shape
                                is CallShape.Unary
                                    or CallShape.ServerStream
                                    or CallShape.FileDownload
                            && (
                                strm is not IPeerEndObservable endObservable
                                || !endObservable.PeerEndArrived
                            )
                        )
                        {
                            // OT-SES-317 / OT-SES-266 / OT-SES-321: a unary, server-stream, or file-download call
                            // whose END had not arrived when the session ended will not start; cancel the check
                            // immediately and drop the call.
                            CancelIgnoringDisposed(cts);
                        }
                    },
                    (this, descriptor, stream, claimedHubKey, claimedChannel, serverCancelCts)
                );

                if (
                    serverCancelCts.IsCancellationRequested
                    || ShouldDropRateLimitCall(descriptor, stream)
                )
                {
                    if (onReset is not null && stream is IResetObservable earlyObservable)
                    {
                        earlyObservable.ResetObserved -= onReset;
                    }

                    ReleaseChannelClaim(claimedHubKey, claimedChannel);
                    return;
                }

                // Invoke AllowAsync: if it completes synchronously (without yielding), honor its result/exception
                // directly without applying the async timeout bound (OT-SES-317, IOpenTransportRateLimiter).
                var allowed = false;
                var timedOut = false;
                Exception? hookException = null;
                try
                {
                    ValueTask<bool> pending;
                    try
                    {
                        pending = rateLimiter.AllowAsync(
                            new CallRateLimitContext(
                                descriptor,
                                principal,
                                _transport.RemoteAddress,
                                CallContext.FromSession(_transport.Transport),
                                _transport.Codec
                            ),
                            checkCts.Token
                        );
                    }
                    catch (Exception ex)
                    {
                        hookException = ex;
                        pending = default;
                    }

                    if (hookException is null)
                    {
                        if (pending.IsCompleted)
                        {
                            try
                            {
                                allowed = pending.GetAwaiter().GetResult();
                            }
                            catch (Exception ex)
                            {
                                hookException = ex;
                            }
                        }
                        else
                        {
                            var checkTask = pending.AsTask();
                            // winner: 0 = pending, 1 = check completed before timeout, 2 = timed out, 3 = server cancelled.
                            // RunContinuationsAsynchronously ensures the call resumes outside cancellation callbacks so
                            // earlier hook registrations observe cancellation before the handler starts (OT-SES-317).
                            var winnerBox = new StrongBoxInt();
                            var gate = new TaskCompletionSource<int>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            );
                            using var serverCancelReg = serverCancelCts.Token.Register(
                                static state =>
                                {
                                    var (w, g) = ((StrongBoxInt, TaskCompletionSource<int>))state!;
                                    if (Interlocked.CompareExchange(ref w.Value, 3, 0) == 0)
                                    {
                                        g.TrySetResult(3);
                                    }
                                },
                                (winnerBox, gate)
                            );
                            using var timeoutReg = timeoutCts is not null
                                ? timeoutCts.Token.Register(
                                    static state =>
                                    {
                                        var (w, g) = ((StrongBoxInt, TaskCompletionSource<int>))
                                            state!;
                                        if (Interlocked.CompareExchange(ref w.Value, 2, 0) == 0)
                                        {
                                            g.TrySetResult(2);
                                        }
                                    },
                                    (winnerBox, gate)
                                )
                                : default;
                            _ = checkTask.ContinueWith(
                                static (completed, state) =>
                                {
                                    _ = completed.Exception;
                                    var (w, g, tCts) = ((
                                        StrongBoxInt,
                                        TaskCompletionSource<int>,
                                        CancellationTokenSource?
                                    ))
                                        state!;
                                    var outcome = tCts is { IsCancellationRequested: true } ? 2 : 1;
                                    if (Interlocked.CompareExchange(ref w.Value, outcome, 0) == 0)
                                    {
                                        g.TrySetResult(outcome);
                                    }
                                },
                                (winnerBox, gate, timeoutCts),
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default
                            );

                            var outcome = await gate.Task.ConfigureAwait(false);
                            if (outcome == 3)
                            {
                                Observe(checkTask);
                                ReleaseChannelClaim(claimedHubKey, claimedChannel);
                                return;
                            }

                            if (outcome == 2)
                            {
                                Observe(checkTask);
                                timedOut = true;
                            }
                            else
                            {
                                try
                                {
                                    allowed = await checkTask.ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    hookException = ex;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (onReset is not null && stream is IResetObservable observable)
                    {
                        observable.ResetObserved -= onReset;
                    }
                }

                if (
                    serverCancelCts.IsCancellationRequested
                    || ShouldDropRateLimitCall(descriptor, stream)
                )
                {
                    ReleaseChannelClaim(claimedHubKey, claimedChannel);
                    return;
                }

                if (timedOut)
                {
                    ReportRateLimitFault(descriptor.Key, exception: null);
                    if (_options.FailureModeDeny)
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        if (!IsEnding() && stream.PeerReset is null)
                        {
                            await WriteStreamProblemAsync(
                                    stream,
                                    ProblemCodes.InternalError,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }

                    // failureModeDeny is false (default): fail-open on timeout.
                    allowed = true;
                }
                else if (hookException is not null)
                {
                    ReportRateLimitFault(descriptor.Key, hookException);
                    if (_options.FailureModeDeny)
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        if (!IsEnding() && stream.PeerReset is null)
                        {
                            await WriteStreamProblemAsync(
                                    stream,
                                    ProblemCodes.InternalError,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }

                    // failureModeDeny is false (default): fail-open on hook exception.
                    allowed = true;
                }

                if (!allowed)
                {
                    ReleaseChannelClaim(claimedHubKey, claimedChannel);
                    if (!IsEnding() && stream.PeerReset is null)
                    {
                        await WriteStreamProblemAsync(
                                stream,
                                ProblemCodes.TooManyCalls,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    return;
                }

                // OT-SES-317: if a REFRESH replaced the principal while OT-SES-317 ran and the call is let through,
                // re-run OT-SES-312 with the new principal at once before OT-SES-314 (without repeating OT-SES-317).
                while (true)
                {
                    SessionPrincipal? refreshedPrincipal = null;
                    var refreshedVersion = principalVersion;
                    lock (_gate)
                    {
                        if (_principalVersion != principalVersion)
                        {
                            refreshedPrincipal = _principal;
                            refreshedVersion = _principalVersion;
                        }
                    }

                    if (refreshedVersion == principalVersion)
                    {
                        break;
                    }

                    principal = refreshedPrincipal;
                    principalVersion = refreshedVersion;

                    var reauthOutcome = await AuthorizeAsync(
                            principal,
                            descriptor,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    if (
                        reauthOutcome == AuthorizationOutcome.Ending
                        || ShouldDropRateLimitCall(descriptor, stream)
                    )
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        return;
                    }

                    if (reauthOutcome != AuthorizationOutcome.Allow)
                    {
                        ReleaseChannelClaim(claimedHubKey, claimedChannel);
                        if (!IsEnding() && stream.PeerReset is null)
                        {
                            await WriteStreamProblemAsync(
                                    stream,
                                    reauthOutcome == AuthorizationOutcome.Deny
                                        ? ProblemCodes.Forbidden
                                        : ProblemCodes.InternalError,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }

                        return;
                    }
                }
            }

            // OT-SES-266: a credential that lapsed, or a heldInputDeadline that passed, starts no handler. A client channel
            // of an ended session has nothing left to carry.
            if (Refusing || (descriptor.Shape == CallShape.ClientChannel && IsEnding()))
            {
                ReleaseChannelClaim(claimedHubKey, claimedChannel);
                return;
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
                // A client channel holds no input: it ends with the session.
                await DriveClientChannelAsync(
                        claimedChannel!,
                        descriptor,
                        principalVersion,
                        () =>
                        {
                            if (
                                onClaimReset is not null
                                && stream is IResetObservable joinedObservable
                            )
                            {
                                joinedObservable.ResetObserved -= onClaimReset;
                                onClaimReset = null;
                            }
                        },
                        _sessionToken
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
            var reportContext = new CallContext(
                descriptor.Key,
                principal,
                CallContext.FromSession(_transport.Transport),
                _transport.Codec,
                _transport.RemoteAddress
            );

            if (_handler is null)
            {
                await WriteEndOnceAsync(stream, live, cancellationToken, reportContext)
                    .ConfigureAwait(false);
                return;
            }

            using var callLinked = CancellationTokenSource.CreateLinkedTokenSource(
                _sessionToken,
                live.CallCts.Token
            );
            using var inputLinked = CancellationTokenSource.CreateLinkedTokenSource(
                _holdToken,
                live.CallCts.Token
            );
            if (_transport.CloseCode is not null)
            {
                // The handler of a session that ended starts with its cancellation signalled (OT-SES-266).
                await callLinked.CancelAsync().ConfigureAwait(false);
            }

            var call = new OperationCall(
                descriptor,
                open,
                principal,
                live.Gated,
                _transport.Codec,
                _transport.Transport,
                bytes => Retain(live, bytes),
                bytes => ReleaseKept(live, bytes),
                _transport.RemoteAddress,
                (ex, ctx, writeFault, willWrite, ct) =>
                    MapUnhandledExceptionAsync(
                        descriptor,
                        ctx,
                        ex,
                        writeFault,
                        willWrite && !live.HandlerEnded,
                        stream,
                        live.Stopping && !(writeFault && live.TerminalWriteAbandoned),
                        ct
                    ),
                _options.OnProblemDowngraded,
                () => live.ServerEnded || live.HandlerEnded || live.Stopping,
                (ex, ctx) => ReportCallScopeInitializerFailure(ctx, ex, stream, live.Stopping),
                ex =>
                    _options.OnSessionScopeFault?.Invoke(
                        SessionScopeFaultKind.AbandonedMoveFailed,
                        ex
                    ),
                _options.FileMessageLimitBytes,
                (ex, ctx) => ReportHubOperationHookFailure(ctx, ex, stream, live.Stopping),
                inputLinked.Token
            );
            try
            {
                await _handler.HandleAsync(call, callLinked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is not OperationCanceledException
                    || !callLinked.IsCancellationRequested
                    || (call.IsTransportWriteFault(ex) && live.TerminalWriteAbandoned)
                )
            {
                // OT-SES-410: a handler that fails is 500 internal-error, including a cancellation
                // exception the call token did not cause. A re-judge, deadline, peer reset or session
                // close that cancelled the call writes nothing here, and the owner writes the one ending
                // (OT-SES-259, OT-SES-501). A handler that already started its own terminal frame (its
                // finish failed after it) gets no second one (OT-SES-330, OpenTransport.NET-archive#119). A session
                // that is closing ends every stream itself and is owed no frame (OT-SES-241). A terminal write of the
                // call that missed its deadline cancelled the call itself (OT-SES-944) and is reported here.
                if (IsEnding() || call.IsPostFrameStopFault(ex))
                {
                    return;
                }

                // OT-SES-410: peer-reset / role-demote cancel may mark Stopping and queue CancelCall on the
                // pool before callLinked is cancelled. An OCE that arrives in that window (read or write) is
                // owner-caused — never MapUnhandledExceptionAsync / OnExceptionMapped. A transport write that
                // missed its own deadline (OT-SES-944, TerminalWriteAbandoned) still reports.
                if (
                    ex is OperationCanceledException
                    && live.Stopping
                    && !(call.IsTransportWriteFault(ex) && live.TerminalWriteAbandoned)
                )
                {
                    return;
                }

                // A call that already has its ending is still observed, and gets no second one.
                var mapped = await MapUnhandledExceptionAsync(
                        descriptor,
                        reportContext,
                        ex,
                        call.IsTransportWriteFault(ex),
                        willWriteProblem: !(
                            call.ServerEnded
                            || live.ServerEnded
                            || live.HandlerEnded
                            || live.Stopping
                        ),
                        stream,
                        live.Stopping
                            && !(call.IsTransportWriteFault(ex) && live.TerminalWriteAbandoned),
                        callLinked.Token
                    )
                    .ConfigureAwait(false);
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
                            mapped,
                            cancellationToken,
                            reportContext: reportContext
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
                var complete = descriptor.Shape switch
                {
                    CallShape.ServerStream or CallShape.Duplex => true,
                    CallShape.FileDownload => live.IsFileDownloadComplete,
                    _ => live.MessagesWritten > 0,
                };
                BeforeIdleTerminalClaim?.Invoke();
                var claimed = complete
                    ? await WriteEndOnceAsync(stream, live, cancellationToken, reportContext)
                        .ConfigureAwait(false)
                    : await WriteProblemOnceAsync(
                            stream,
                            live,
                            ProblemCodes.InternalError,
                            cancellationToken,
                            reportContext: reportContext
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
            if (onClaimReset is not null && stream is IResetObservable claimObservable)
            {
                claimObservable.ResetObserved -= onClaimReset;
            }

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
                SettleIfIdleLocked();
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

    private static readonly TimeSpan MaxRateLimitTimerDelay = TimeSpan.FromMilliseconds(
        uint.MaxValue - 1
    );

    private bool ShouldDropRateLimitCall(OperationDescriptor descriptor, IDuplexStream stream) =>
        Refusing
        || stream.PeerReset is not null
        || (descriptor.Shape == CallShape.ClientChannel && IsEnding())
        || (
            IsEnding()
            && descriptor.Shape
                is CallShape.Unary
                    or CallShape.ServerStream
                    or CallShape.FileDownload
            && (stream is not IPeerEndObservable endObservable || !endObservable.PeerEndArrived)
        );

    private void ReleaseChannelClaim(string? hubKey, LiveStream? claimed)
    {
        if (hubKey is null || claimed is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_channels.TryGetValue(hubKey, out var current) && ReferenceEquals(current, claimed))
            {
                _channels.Remove(hubKey);
            }
        }
    }

    private sealed class StrongBoxInt
    {
        public int Value;
    }

    private void ReportRateLimitFault(string operationKey, Exception? exception)
    {
        SessionTelemetry.RateLimitFault(
            _transport.Transport,
            operationKey,
            _options.FailureModeDeny,
            exception
        );
        _options.OnRateLimiterFailed?.Invoke(operationKey, exception);
    }

    private static void CancelIgnoringDisposed(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Check already completed.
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
        var wroteProblem = false;
        try
        {
            await WriteStreamProblemCoreAsync(stream, problem, linked.Token).ConfigureAwait(false);
            wroteProblem = true;
            // OT-SES-332: a PROBLEM sent before the client's END stops the read.
            await stream
                .StopSendingAsync(StreamResetCode.Cancel, linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // A PROBLEM that went out with its FIN is the stream's ending: a late stop resets nothing.
            if (!wroteProblem)
            {
                await ResetAfterFailedEndingAsync(stream).ConfigureAwait(false);
            }
        }
    }

    private async Task WriteStreamProblemCoreAsync(
        IDuplexStream stream,
        Problem problem,
        CancellationToken cancellationToken
    )
    {
        var bytes = FrameBytes.Encode(
            FrameType.Problem,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
        );
        await stream.WriteAndFinishAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask RefuseAuthenticateAsync()
    {
        try
        {
            await WriteProblemAsync(
                    ProblemCodes.Unauthenticated,
                    CancellationToken.None,
                    ControlWriteBound.RefusingProblem401
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The control stream write failed or hit OT-SES-221's 5 s bound (already closed overloaded);
            // the unauthenticated close below runs only when the transport is still open.
        }

        if (_transport.CloseCode is null)
        {
            await CloseAsync(SessionCloseCode.Unauthenticated, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask WriteProblemAsync(
        Problem problem,
        CancellationToken cancellationToken,
        ControlWriteBound bound = ControlWriteBound.PostAuthentication
    )
    {
        var bytes = FrameBytes.Encode(
            FrameType.Problem,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
        );
        await WriteControlAsync(bytes, cancellationToken, bound).ConfigureAwait(false);
    }

    private enum ControlWriteBound
    {
        /// <summary>OT-SES-945 / post-auth OT-SES-943: 30 s, then <c>overloaded</c>.</summary>
        PostAuthentication = 0,

        /// <summary>OT-SES-222: answering <c>HELLO</c>; bounded by the caller's handshake token, no 30 s timer.</summary>
        AnsweringHello = 1,

        /// <summary>OT-SES-221: refusing <c>PROBLEM</c> 401 after a taken answering <c>HELLO</c>; fixed 5 s.</summary>
        RefusingProblem401 = 2,
    }

    private async ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken,
        ControlWriteBound bound = ControlWriteBound.PostAuthentication
    )
    {
        await _controlWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A prior control write may have closed Overloaded (OT-SES-945 / OT-SES-221) while we waited; do not arm
            // another bound or write onto a closing session.
            if (IsEnding())
            {
                throw new OperationCanceledException();
            }

            if (bound == ControlWriteBound.AnsweringHello)
            {
                // OT-SES-222 / P148: answering HELLO is bounded by the caller's handshake token on every transport,
                // not by OT-SES-945 / OT-SES-943's 30 s. WaitAsync releases _controlWrite when the handshake
                // deadline passes even if the transport WriteAsync ignores cancellation (WebSocket gate).
                // The suppress is per-write (IControlStreamWriteBound.WriteControlAsync): a concurrent ping or
                // pre-ready RESET cannot steal or inherit it.
                ValueTask helloVt = _transport is IControlStreamWriteBound answeringHelloBound
                    ? answeringHelloBound.WriteControlAsync(
                        frame,
                        stuckFrameBound: null,
                        suppressBound: true,
                        SessionCloseCode.Overloaded,
                        cancellationToken
                    )
                    : _transport.Control.WriteAsync(frame, cancellationToken);
                var helloWrite = helloVt.AsTask();
                try
                {
                    await helloWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (!helloWrite.IsCompletedSuccessfully)
                    {
                        Observe(helloWrite);
                    }
                }

                return;
            }

            if (_transport.Transport == SessionTransportKind.WebSocket)
            {
                // OT-SES-945 / OT-SES-943: priority on the write lock; the stuck-frame bound is armed on the duplex
                // for this write only. A refusing PROBLEM 401 arms 5 s (OT-SES-221). Post-authentication keeps the
                // duplex default of 30 s via Control.WriteAsync.
                if (
                    bound == ControlWriteBound.RefusingProblem401
                    && _transport is IControlStreamWriteBound writeBound
                )
                {
                    await writeBound
                        .WriteControlAsync(
                            frame,
                            TimeSpan.FromSeconds(SessionLimits.RefusingProblemWriteSeconds),
                            suppressBound: false,
                            SessionCloseCode.Overloaded,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return;
                }

                await _transport.Control.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                return;
            }

            var seconds =
                bound == ControlWriteBound.RefusingProblem401
                    ? SessionLimits.RefusingProblemWriteSeconds
                    : SessionLimits.ControlStreamWriteSeconds;
            // OT-SES-945 / OT-SES-221: arm before WriteAsync so ManualTimeProvider tests cannot advance past an
            // unarmed deadline. WaitAsync enforces the bound even when the transport WriteAsync ignores cancellation.
            using var deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(seconds),
                _options.TimeProvider
            );
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                deadline.Token
            );
            var write = _transport.Control.WriteAsync(frame, cancellationToken).AsTask();
            try
            {
                await write.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                )
            {
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                if (!write.IsCompletedSuccessfully)
                {
                    Observe(write);
                }
            }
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
        var due = CredentialBounds.TimerWait(deadline.Remaining(_options.TimeProvider));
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

    // A failed refresh hook, reported after the close it causes.
    private readonly record struct ScopeFault(SessionScopeFaultKind Kind, Exception? Exception);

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
            if (Refusing)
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
            return Refusing ? AuthorizationOutcome.Ending : AuthorizationOutcome.Fault;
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
            SessionPrincipal? stored = null;
            long storedVersion = 0;
            Task? refreshing;
            lock (_gate)
            {
                if (Refusing)
                {
                    return (AuthorizationOutcome.Ending, null, checkedVersion);
                }

                refreshing = _scopeRefreshPending?.Task;
                if (refreshing is null)
                {
                    stored = StoredSinceLocked(descriptor, checkedVersion);
                    if (stored is null)
                    {
                        _live.Add(live);
                        return (AuthorizationOutcome.Allow, candidate, checkedVersion);
                    }

                    storedVersion = _principalVersion;
                }
            }

            if (refreshing is not null)
            {
                await refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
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
    /// passes the budget closes the session <c>overloaded</c> and is refused; so is one after the call ended, and one of a
    /// call whose input is withheld (OT-SES-266). A charge of zero only asks.
    /// </summary>
    private bool Retain(LiveStream live, int bytes)
    {
        if (live.InputWithheld)
        {
            return false;
        }

        lock (_gate)
        {
            if (live.RetainClosed)
            {
                return false;
            }

            if (bytes == 0)
            {
                return true;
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
        var frameLimit = live.Descriptor.Shape is CallShape.FileDownload or CallShape.FileUpload
            ? live.FileMessageLimit
            : SessionLimits.MessagePayload;
        if (
            raw.Length > 0
            && FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                frameLimit,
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
            else if (frame.Type == FrameType.Data)
            {
                // A DATA holds no value and is not walked: its payload plus the charge of one value (OT-SES-353).
                charge = frame.Payload.Length + MessageWalk.BytesPerValue;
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
            SessionClosed = () => _transport.CloseCode,
            SessionWithholds = () => Withholds,
            Transport = _transport.Transport,
            Codec = _transport.Codec,
            FileMessageLimit = _options.FileMessageLimitBytes,
        };
        live.ChargeRead = raw => ChargeRead(live, raw);
        live.ReleaseRead = () => ReleaseRefusedMessage(live);
        live.Abandon = token => AbandonAndStopWebSocketClientSendingAsync(live, token);
        live.BeforeCancelCall = () => BeforeCancelCall?.Invoke();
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

        /// <summary>
        /// The one off-thread <see cref="CancelCall"/> for this stream, started at most once under
        /// <see cref="_sync"/>. <see cref="DisposeCore"/> chains <c>CallCts.Dispose</c> onto it when set.
        /// </summary>
        private Task? _cancelTask;

        private TaskCompletionSource? _blockWrite;
        private TaskCompletionSource? _writeEntered;

        private readonly Func<IReleasableStream, Task> _release;
        private readonly TimeProvider _clock;
        private readonly TimeSpan _heldBound;
        private readonly Action _heldBoundArmed;
        private readonly TimeSpan _terminalWriteDeadline;
        private readonly FileTransferJudge? _fileDownloadJudge;
        private bool _fileDownloadInvalid;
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
            if (descriptor.Shape == CallShape.FileDownload && descriptor.File is not null)
            {
                _fileDownloadJudge = new FileTransferJudge(descriptor.File, isDownload: true);
            }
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

        /// <summary>
        /// True once a terminal frame written through the gate failed with nobody else to end the stream, so the gate
        /// reset it (OT-SES-944).
        /// </summary>
        internal bool TerminalWriteAbandoned => Volatile.Read(ref _terminalWriteAbandoned);

        private bool _terminalWriteAbandoned;

        internal void MarkTerminalWriteAbandoned() =>
            Volatile.Write(ref _terminalWriteAbandoned, true);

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

        internal SessionCodecKind Codec { get; set; }

        /// <summary>The <c>MESSAGE</c> frames the application wrote on this stream (OT-SES-334).</summary>
        internal int MessagesWritten => Volatile.Read(ref _messagesWritten);

        private int _messagesWritten;

        internal bool IsFileDownloadComplete
        {
            get
            {
                if (_fileDownloadJudge is null)
                {
                    return false;
                }

                lock (_fileDownloadJudge)
                {
                    return !Volatile.Read(ref _fileDownloadInvalid)
                        && _fileDownloadJudge.OnEnd() is null;
                }
            }
        }

        internal void CountWrittenFrame(ReadOnlyMemory<byte> frame)
        {
            if (frame.Length == 0)
            {
                return;
            }

            var type = frame.Span[0];
            if (type == (byte)FrameType.Message)
            {
                Interlocked.Increment(ref _messagesWritten);
            }

            if (
                _fileDownloadJudge is null
                || (type != (byte)FrameType.Message && type != (byte)FrameType.Data)
            )
            {
                return;
            }

            lock (_fileDownloadJudge)
            {
                if (_fileDownloadInvalid)
                {
                    return;
                }

                var reason = FrameCodec.TryRead(
                    frame.Span,
                    Transport,
                    FileMessageLimit,
                    out var parsed,
                    out var consumed
                );
                if (reason != FrameReason.None || parsed is null || consumed != frame.Length)
                {
                    Volatile.Write(ref _fileDownloadInvalid, true);
                    return;
                }

                // A DATA is the bytes of the file (OT-SES-114); a MESSAGE is its FileHead (OT-SES-113).
                FilePart? part;
                if (parsed.Type == FrameType.Data)
                {
                    part = new FilePart.Chunk(parsed.Payload);
                }
                else if (
                    ProtocolCodec.ReadFilePart(Codec, parsed.Payload.Span, out part)
                    != WireReason.None
                )
                {
                    part = null;
                }

                if (part is null || _fileDownloadJudge.OnPart(part) is not null)
                {
                    Volatile.Write(ref _fileDownloadInvalid, true);
                }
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

        internal SessionTransportKind Transport { get; init; }

        // The server's file message limit (OT-SES-328): the written file chunks of this stream are judged against it.
        internal int FileMessageLimit { get; init; } = SessionLimits.FileMessageLimitBytes;

        /// <summary>The close code once the session ended.</summary>
        internal Func<SessionCloseCode?> SessionClosed { get; init; } = static () => null;

        /// <summary>True once the session ended and gives its handlers nothing more (OT-SES-266).</summary>
        internal Func<bool> SessionWithholds { get; init; } = static () => false;

        // A write of a handler fails from the moment the server learned that the session ended (OT-SES-266).
        internal void ThrowIfSessionClosed()
        {
            if (SessionClosed() is { } code)
            {
                throw new OperationCanceledException(
                    "The session ended.",
                    new SessionClosedException(code)
                );
            }
        }

        // OT-SES-266: a request stream from which anything is withheld or dropped, an item or its END, fails and never
        // completes, whether or not the END had arrived. A call a re-judge cancelled is given nothing after the close.
        internal bool InputWithheld =>
            SessionClosed() is not null
            && (SessionWithholds() || (Stopping && Inner.PeerReset is null));

        internal void ThrowIfInputWithheld()
        {
            if (InputWithheld)
            {
                (Inner as IDroppableStream)?.DropUnread();
                throw new OperationCanceledException("The input of the ended session is dropped.");
            }
        }

        // The session ended before the client's END: the request stream fails after the last item that had arrived, so a
        // cut stream never looks complete (OT-SES-266). A part of a frame is discarded and is no fault. The inner
        // SessionClosedException tells the generated dispatcher that what was read before it is delivered.
        internal void ThrowIfInputCut(ReadOnlyMemory<byte> raw)
        {
            // The session is asked first: an open session's read looks at nothing else of the stream.
            if (ClientEnded || SessionClosed() is not { } code || Inner.PeerReset is not null)
            {
                return;
            }

            if (
                raw.Length == 0
                || FrameCodec.TryRead(
                    raw.Span,
                    Transport,
                    SessionLimits.MessagePayload,
                    out _,
                    out _
                ) == FrameReason.UnderRead
            )
            {
                throw new OperationCanceledException(
                    "The session ended before the END of the request.",
                    new SessionClosedException(code)
                );
            }
        }

        internal void MarkStopping()
        {
            lock (_sync)
            {
                Stopping = true;
            }
        }

        /// <summary>
        /// Marks <see cref="Stopping"/> and starts <see cref="CancelCall"/> on the pool at most once.
        /// Peer-reset and abandon paths use this so a blocking cancel callback cannot hang the caller;
        /// <see cref="StopAndCancel"/> / synchronous <see cref="CancelCall"/> sites still cancel inline.
        /// </summary>
        internal Task MarkStoppingAndEnsureCancelStarted()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return Task.CompletedTask;
                }

                Stopping = true;
                return _cancelTask ??= Task.Run(
                    () =>
                    {
                        BeforeCancelCall?.Invoke();
                        CancelCall();
                    },
                    CancellationToken.None
                );
            }
        }

        internal void CancelCall()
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

        internal void StopAndCancel()
        {
            MarkStopping();
            CancelCall();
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
            // Prefer the one _cancelTask on the peer-reset path so DisposeCallCtsAsync does not race
            // this Cancel; other sites may still CancelCall() synchronously via StopAndCancel.
            var cancel = MarkStoppingAndEnsureCancelStarted();
            _ = cancel.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously
                    | TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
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

        internal Action? BeforeCancelCall { get; set; }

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

            CancelCall();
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

            // Start ResetAsync(InternalError) before scheduling CancelCall so the peer observes
            // internal-error rather than cancel (OT-SES-612). Cancel runs on the pool via
            // MarkStoppingAndEnsureCancelStarted (OT-SES-253 / OT-SES-259) — never synchronously
            // under _sync, and never a second inline Cancel when _cancelTask already exists.
            ValueTask<bool> reset;
            try
            {
                reset = ResetInternalErrorAsync();
            }
            finally
            {
                Observe(MarkStoppingAndEnsureCancelStarted());
            }

            return reset;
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
            Task? cancel;
            lock (_sync)
            {
                held = _heldTimer;
                _heldTimer = null;
                cancel = _cancelTask;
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
            // CallCts.Dispose is not safe concurrent with Cancel: dispose at once only when no
            // off-thread CancelCall is in flight; otherwise chain dispose onto that task (as
            // DisposeHoldAsync does for _holdCts). WriteLock and transport release do not wait.
            if (cancel is null)
            {
                CallCts.Dispose();
            }
            else
            {
                Observe(DisposeCallCtsAsync(cancel));
            }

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

        private async Task DisposeCallCtsAsync(Task cancel)
        {
            try
            {
                await cancel.ConfigureAwait(false);
            }
            finally
            {
                CallCts.Dispose();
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
                _live.ThrowIfSessionClosed();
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
                _live.ThrowIfInputWithheld();
                if (_live.SessionClosed() is null && _live.Inner.PeerReset is null)
                {
                    // A cancelled call of an open session reads no more, buffered or not. After the end of a session
                    // what had arrived is read with the call's cancellation already signalled (OT-SES-266).
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var raw = await _live.Inner.ReadAsync(cancellationToken).ConfigureAwait(false);
                _live.ThrowIfInputWithheld();
                _live.ThrowIfInputCut(raw);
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
                Action? frameWritten,
                CancellationToken cancellationToken
            ) => WriteTerminalCoreAsync(frame, stopSending: null, frameWritten, cancellationToken);

            public ValueTask WriteProblemTerminalAsync(
                ReadOnlyMemory<byte> frame,
                StreamResetCode stopSending,
                Action? frameWritten,
                CancellationToken cancellationToken
            ) => WriteTerminalCoreAsync(frame, stopSending, frameWritten, cancellationToken);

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
                Action? frameWritten,
                CancellationToken cancellationToken
            )
            {
                ReleaseReadForProblem(frame);
                _live.ThrowIfSessionClosed();
                if (!_live.TryAddUser())
                {
                    throw new OperationCanceledException();
                }

                var held = false;
                var writing = false;
                var wroteFrame = false;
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
                    wroteFrame = true;
                    frameWritten?.Invoke();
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
                catch (Exception ex) when (!refused && !wroteFrame && _live.NoOneElseEnds(ex))
                {
                    // The terminal frame failed, so the stream has no ending: it ends with the reset of OT-SES-259 and
                    // the failure goes on to the caller (see LiveStream.NoOneElseEnds). A reset that fails in turn
                    // replaces the exception: the stream is marked ended before it is sent.
                    _live.MarkTerminalWriteAbandoned();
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
