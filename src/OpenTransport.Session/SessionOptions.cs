// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;

namespace OpenTransport.Session;

// The session scope faults a host is told about; the wire never carries more than the close code.
internal enum SessionScopeFaultKind
{
    FactoryFailed,
    FactoryTimedOut,
    FactoryReturnedNull,
    AttachFailed,
    RefreshHookFailed,
    RefreshHookTimedOut,
    LateDisposalFailed,
    InvalidRecordHubs,
    AbandonedMoveFailed,
}

/// <summary>The server options of spec/session.md section 4.5 (informative) and section 12.</summary>
public sealed class SessionOptions
{
    /// <summary>The clock the handshake, expiry and refresh rate limits use. Tests inject a controllable provider.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// The cap of OT-SES-224, default one hour. A token without an expiry gets this lifetime from accept. It is at
    /// least 30 seconds, the floor of the refresh schedule, and at most 24 hours; a value outside that range throws,
    /// as the library does not cap it silently.
    /// </summary>
    public TimeSpan MaximumCredentialLifetime { get; init; } =
        TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours);

    /// <summary>
    /// The grace of OT-SES-225 after the credential's expiry, default five seconds, at most thirty. A value above the
    /// ceiling throws; the library does not cap it silently.
    /// </summary>
    public TimeSpan ExpiryGrace { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds);

    /// <summary>The handshake wait of OT-SES-222, default ten seconds.</summary>
    public TimeSpan HandshakeTimeout { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds);

    /// <summary>
    /// The WebTransport idle timeout of OT-SES-021, default thirty seconds. The floor is thirty seconds and the
    /// ceiling is one hour. A value outside that range throws; the library does not cap it silently. Zero is not a
    /// value of this option.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds);

    /// <summary>
    /// The WebTransport keep-alive interval of OT-SES-021, default ten seconds. The minimum is one second and ten
    /// seconds is also the maximum. A value outside that range throws; the library does not cap it silently. Zero is
    /// not a value of this option. The QUIC layer sends the PING. This is not a session frame.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds);

    /// <summary>
    /// The WebSocket ping interval of OT-SES-940, default fifteen seconds. The minimum is one second and fifteen
    /// seconds is also the maximum. A value outside that range throws; the library does not cap it silently. Zero is
    /// not a value of this option. The ping is an RFC 6455 control frame, not a session frame.
    /// </summary>
    public TimeSpan WebSocketPingInterval { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalSeconds);

    /// <summary>
    /// Seconds a stream reset may wait for the local abort to finish disposing the transport stream.
    /// The specification does not set this. The abort itself is immediate (OT-SES-500); this only bounds
    /// the dispose that follows it. Default <see cref="DefaultStreamResetDisposeSeconds"/>.
    /// </summary>
    public const int DefaultStreamResetDisposeSeconds = 5;

    /// <summary>
    /// How long disposal of an aborted stream may wait, and how long the release of an operation stream whose call is
    /// over may wait for the peer to end its direction and to receive ours before the stream is aborted with
    /// <c>cancel</c> and disposed. Zero or less throws. The library does not pick a specification limit: none exists.
    /// </summary>
    public TimeSpan StreamResetDisposeTimeout { get; init; } =
        TimeSpan.FromSeconds(DefaultStreamResetDisposeSeconds);

    /// <summary>After <c>DRAIN</c>, how long open streams may run before the session closes <c>going-away</c>.</summary>
    public TimeSpan DrainDeadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The re-judge deadline of OT-SES-259, default five seconds, greater than zero and at most thirty.
    /// A value outside that range throws; the library does not cap it silently. When the deadline passes,
    /// the server resets the stream <c>internal-error</c> and writes no <c>PROBLEM</c>.
    /// </summary>
    public TimeSpan RejudgeDeadline { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds);

    /// <summary>
    /// The refresh validation deadline of OT-SES-261, default ten seconds, greater than zero and at most thirty.
    /// A value outside that range throws; the library does not cap it silently. It starts when the credential
    /// validation of one <c>REFRESH</c> starts and covers that validation and <see cref="RefreshPolicy"/>. When it
    /// passes, or either throws, the session closes <c>internal-error</c> with no control <c>PROBLEM</c>, the
    /// principal is not replaced and a result that arrives later is discarded.
    /// </summary>
    public TimeSpan RefreshValidationDeadline { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineSeconds);

    /// <summary>
    /// The terminal write deadline of OT-SES-944, default five seconds, greater than zero and at most thirty. A value
    /// outside that range throws; the library does not cap it silently. It bounds every terminal frame (<c>END</c> or
    /// <c>PROBLEM</c>) written on an operation stream, by the server itself or by a handler, from the moment the write is
    /// decided and including the wait for the writer of the stream. When it passes before the transport took the whole
    /// frame, the server resets the stream <c>internal-error</c>, writes nothing more on it and releases its operation slot.
    /// </summary>
    public TimeSpan TerminalWriteDeadline { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);

    /// <summary>
    /// How long a server holds the input of a session that ended, and the calls of it that it has not started
    /// (OT-SES-266): default five seconds, greater than zero and at most thirty. A value outside that range throws; the
    /// library does not cap it silently. It counts from the moment the server learned of the end. When it passes, the
    /// input that no handler has taken is dropped, none of those calls is started and the request stream of a handler
    /// whose input was dropped fails. It applies when the peer closed the session with a code other than
    /// <c>protocol-violation</c> or the connection was lost; a session the server ends itself holds nothing.
    /// </summary>
    public TimeSpan HeldInputDeadline { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The per-session byte budget of OT-SES-930 and section 12, default 16 MiB, in bytes: what a session holds,
    /// received and queued to send. A server may lower it and never raise it: a value below one or above 16 MiB
    /// throws, as the library does not cap it silently. Past it the session closes <c>overloaded</c>. Only a server uses
    /// the option; a client holds 16 MiB. Every frame is charged its payload plus 64 bytes, so a value below the
    /// handshake frames plus 64 bytes each cannot serve a session.
    /// </summary>
    public int SessionBufferBytes { get; init; } = SessionLimits.SessionBufferedBytes;

    /// <summary>
    /// The operation message limit of a <c>file-download</c> and a <c>file-upload</c> in bytes (OT-SES-328), default 4 MiB.
    /// A server may lower a limit and never raise it (section 12), so the ceiling is 4 MiB and a value above it throws, and
    /// the floor is 98,304 bytes: a chunk of 65,536 bytes is 87,411 bytes of JSON. A value outside that range throws at
    /// construction, as the library does not cap it silently. It applies to the chunks a server writes and reads on those
    /// two operations only; a client reads them at the 4 MiB ceiling and writes chunks of 65,536 bytes, which fit at the floor.
    /// </summary>
    public int FileMessageLimitBytes { get; init; } = SessionLimits.FileMessageLimitBytes;

    /// <summary>Check 5 of OT-SES-252. Default: a newer <c>iat</c> when both credentials have one.</summary>
    public IRefreshPolicy RefreshPolicy { get; init; } = DefaultRefreshPolicy.Instance;

    /// <summary>
    /// Per-call authorizer invoked on every operation open and refresh re-judge. Default:
    /// <see cref="DefaultOpenTransportAuthorizer.Instance"/> (<see cref="SessionPrincipal.HoldsAny"/>, OT-SES-312).
    /// </summary>
    public IOpenTransportAuthorizer Authorizer { get; init; } =
        DefaultOpenTransportAuthorizer.Instance;

    /// <summary>
    /// The policy that decides a browser origin the host does not already allow (OT-SES-012). When
    /// <see langword="null"/> (the default), a session host uses the registration made by
    /// <c>AddOpenTransportCors</c> in <c>OpenTransport.Session.AspNetCore</c>, if the host is ASP.NET, and otherwise
    /// the origins it was given.
    /// </summary>
    public IOpenTransportOriginPolicy? OriginPolicy { get; init; }

    /// <summary>
    /// Optional per-call rate limiter invoked on every operation stream after authentication, authorization, and
    /// duplicate client-channel check (OT-SES-313), before request body reading and handler execution (OT-SES-317).
    /// When <see langword="null"/> (the default), WebSocket hosts and generated <c>Start*WebTransport</c> hosts fall
    /// back to an <see cref="IOpenTransportRateLimiter"/> registered in DI; direct non-DI
    /// <c>WebTransportSessionHost.ListenAsync</c>/<c>Start</c> and <see cref="SessionServer"/> perform no per-call
    /// rate limiting (refresh-only default).
    /// </summary>
    public IOpenTransportRateLimiter? RateLimiter { get; init; }

    /// <summary>
    /// Duration the server waits for an optional per-call rate-limit check on the session clock before signalling
    /// cancellation and treating the check as timed out (OT-SES-317, point P140). Default 20 ms;
    /// <see cref="TimeSpan.Zero"/> disables the timeout (infinite wait until return or call end); no upper bound.
    /// Values below zero throw <see cref="ArgumentOutOfRangeException"/> from <see cref="Validate"/>.
    /// </summary>
    public TimeSpan RateLimitTimeout { get; init; } =
        TimeSpan.FromMilliseconds(SessionLimits.RateLimitTimeoutMilliseconds);

    /// <summary>
    /// Governs what happens when the optional per-call rate-limit check times out or throws (OT-SES-317, point P140).
    /// Default <see langword="false"/> (fail-open: lets the call through). When <see langword="true"/>, answers
    /// <c>PROBLEM</c> 500 <c>internal-error</c> with <c>detail</c> null and does not invoke the handler.
    /// </summary>
    public bool FailureModeDeny { get; init; }

    /// <summary>
    /// Optional transport-neutral mapper invoked on unhandled application handler exceptions. When
    /// set explicitly, this mapper takes precedence over any DI registration. When
    /// <see langword="null"/>, WebSocket hosts and generated <c>Start*WebTransport</c> hosts fall
    /// back to an <see cref="IOpenTransportExceptionMapper"/> registered in DI; direct non-DI hosts
    /// answer 500 <c>internal-error</c>. Built-in <c>ILogger</c> reporting applies to the ASP.NET
    /// Core hosts (REST and <c>WebSocketSessionHost</c>). <c>WebTransportSessionHost</c> and direct
    /// <see cref="SessionServer"/> hosts observe exceptions through this mapper.
    /// </summary>
    public IOpenTransportExceptionMapper? ExceptionMapper { get; init; }

    /// <summary>
    /// The host's report hook for an unhandled exception that no mapper answered usably (none is
    /// configured, the mapper threw or gave up on a cancelled token, or its result collapsed to 500),
    /// for a failed handler <c>MESSAGE</c>, <c>END</c>, or <c>PROBLEM</c> write through
    /// <see cref="OperationCall"/> that the handler does not catch (one that misses the terminal write
    /// deadline included), for a failed <c>END</c> or <c>PROBLEM</c> write with which the session ends
    /// a handled call or a record open, and for a <see cref="ProblemException"/> thrown after the call
    /// had its ending, and for every exception of an <see cref="IOpenTransportCallScopeInitializer"/>,
    /// which no mapper is offered. Queued record and client channel writes, <c>OPEN</c> refusals made before a
    /// handler or record hub runs, and the 403 writes of an authorization re-judge are not reported
    /// through it. A failed stop of the client's sending (<c>StopSendingAsync</c>) after the terminal
    /// <c>END</c> or <c>PROBLEM</c> frame and finish have gone out is neither mapped nor reported. It
    /// runs on the call's execution context, so <c>Activity.Current</c> is the ambient activity of the
    /// call.
    /// </summary>
    internal Action<
        CallContext,
        Exception,
        ExceptionMappingOutcome
    >? OnExceptionMapped { get; init; }

    /// <summary>
    /// The host's report hook for a problem of an operation that could not be encoded or was over
    /// the payload limit and was sent as 500 <c>internal-error</c>. The argument is the operation
    /// key.
    /// </summary>
    internal Action<string>? OnProblemDowngraded { get; init; }

    /// <summary>
    /// The host's report hook for a failed session scope: its factory, record hub list, attach,
    /// refresh hook or late disposal. The exception is <see langword="null"/> for a timeout, for a
    /// factory that returned no scope and for a record hub list with a null hub, an empty operation
    /// key or a key used twice. A record hub list whose enumeration or operation key read threw is
    /// reported with that exception. A fault that closes the session is reported after the close. A
    /// file download whose pending chunk move or dispose faults after its write gave up waiting is
    /// reported as <see cref="SessionScopeFaultKind.AbandonedMoveFailed"/>. A host that reports sets
    /// it on the options it builds a server with.
    /// </summary>
    internal Action<SessionScopeFaultKind, Exception?>? OnSessionScopeFault { get; init; }

    /// <summary>
    /// The host's report hook for a per-call rate-limit check that timed out (<c>exception</c> is
    /// <see langword="null"/>) or threw (OT-SES-317), invoked in both fail-open and fail-closed modes.
    /// </summary>
    internal Action<string, Exception?>? OnRateLimiterFailed { get; init; }

    /// <summary>Returns a copy of these options with <see cref="OriginPolicy"/> set to <paramref name="originPolicy"/>.</summary>
    /// <param name="originPolicy">The browser origin policy to attach, or <see langword="null"/> for none.</param>
    /// <returns>A new <see cref="SessionOptions"/> carrying all other option values unchanged.</returns>
    public SessionOptions WithOriginPolicy(IOpenTransportOriginPolicy? originPolicy) =>
        Copy(
            originPolicy,
            RateLimiter,
            ExceptionMapper,
            OnExceptionMapped,
            OnProblemDowngraded,
            OnSessionScopeFault,
            OnRateLimiterFailed
        );

    /// <summary>Returns a copy of these options with <see cref="RateLimiter"/> set to <paramref name="rateLimiter"/>.</summary>
    /// <param name="rateLimiter">The per-call rate limiter to attach, or <see langword="null"/> for none.</param>
    /// <returns>A new <see cref="SessionOptions"/> carrying all other option values unchanged.</returns>
    public SessionOptions WithRateLimiter(IOpenTransportRateLimiter? rateLimiter) =>
        Copy(
            OriginPolicy,
            rateLimiter,
            ExceptionMapper,
            OnExceptionMapped,
            OnProblemDowngraded,
            OnSessionScopeFault,
            OnRateLimiterFailed
        );

    /// <summary>Returns a copy of these options with <see cref="ExceptionMapper"/> set to <paramref name="exceptionMapper"/>.</summary>
    /// <param name="exceptionMapper">The unhandled exception mapper to attach, or <see langword="null"/> for none.</param>
    /// <returns>A new <see cref="SessionOptions"/> carrying all other option values unchanged.</returns>
    public SessionOptions WithExceptionMapper(IOpenTransportExceptionMapper? exceptionMapper) =>
        Copy(
            OriginPolicy,
            RateLimiter,
            exceptionMapper,
            OnExceptionMapped,
            OnProblemDowngraded,
            OnSessionScopeFault,
            OnRateLimiterFailed
        );

    internal SessionOptions WithReports(
        Action<CallContext, Exception, ExceptionMappingOutcome> onExceptionMapped,
        Action<string> onProblemDowngraded,
        Action<SessionScopeFaultKind, Exception?> onSessionScopeFault,
        Action<string, Exception?>? onRateLimiterFailed = null
    ) =>
        Copy(
            OriginPolicy,
            RateLimiter,
            ExceptionMapper,
            onExceptionMapped,
            onProblemDowngraded,
            onSessionScopeFault,
            onRateLimiterFailed
        );

    private SessionOptions Copy(
        IOpenTransportOriginPolicy? originPolicy,
        IOpenTransportRateLimiter? rateLimiter,
        IOpenTransportExceptionMapper? exceptionMapper,
        Action<CallContext, Exception, ExceptionMappingOutcome>? onExceptionMapped,
        Action<string>? onProblemDowngraded,
        Action<SessionScopeFaultKind, Exception?>? onSessionScopeFault,
        Action<string, Exception?>? onRateLimiterFailed
    ) =>
        new()
        {
            TimeProvider = TimeProvider,
            MaximumCredentialLifetime = MaximumCredentialLifetime,
            ExpiryGrace = ExpiryGrace,
            HandshakeTimeout = HandshakeTimeout,
            IdleTimeout = IdleTimeout,
            KeepAliveInterval = KeepAliveInterval,
            WebSocketPingInterval = WebSocketPingInterval,
            StreamResetDisposeTimeout = StreamResetDisposeTimeout,
            DrainDeadline = DrainDeadline,
            RejudgeDeadline = RejudgeDeadline,
            RefreshValidationDeadline = RefreshValidationDeadline,
            TerminalWriteDeadline = TerminalWriteDeadline,
            HeldInputDeadline = HeldInputDeadline,
            SessionBufferBytes = SessionBufferBytes,
            FileMessageLimitBytes = FileMessageLimitBytes,
            RefreshPolicy = RefreshPolicy,
            Authorizer = Authorizer,
            OriginPolicy = originPolicy,
            RateLimiter = rateLimiter,
            RateLimitTimeout = RateLimitTimeout,
            FailureModeDeny = FailureModeDeny,
            ExceptionMapper = exceptionMapper,
            OnExceptionMapped = onExceptionMapped,
            OnProblemDowngraded = onProblemDowngraded,
            OnSessionScopeFault = onSessionScopeFault,
            OnRateLimiterFailed = onRateLimiterFailed,
            AllowAnonymous = AllowAnonymous,
            OnCredentialRefreshed = OnCredentialRefreshed,
            HoldAuthentication = HoldAuthentication,
        };

    /// <summary>
    /// When <see langword="true"/>, a null <c>AUTHENTICATE</c> token opens an anonymous session (OT-SES-226): no
    /// principal, the validator is not called, <c>AUTHENTICATED</c> carries <see cref="MaximumCredentialLifetime"/>,
    /// every <c>OPEN</c> of an operation whose effective <c>security.roles</c> is not <see langword="null"/> is 401
    /// <c>unauthenticated</c> (OT-SES-316, including empty deny-all <c>[]</c>), and a <c>REFRESH</c> closes the session
    /// <c>protocol-violation</c> (OT-SES-250). An anonymous session opens only an operation with
    /// <c>security.roles</c> set to <see langword="null"/> (OT-CAT-120), with no principal and no role gate; the client
    /// channel of a hub is never anonymous. This option gates only null-token <c>AUTHENTICATE</c>: authenticated
    /// sessions (even with zero roles) may still call <c>roles: null</c> operations when it is <see langword="false"/>.
    /// Default <see langword="false"/>: a null token is refused as a bad token (OT-SES-221).
    /// </summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>Raised after an accepted <c>REFRESH</c> (informative <c>onCredentialRefreshed</c>).</summary>
    /// <remarks>
    /// Order: the server stores the new principal (<see cref="SessionServer.Principal"/>), starts to write
    /// <c>REFRESHED</c>, then runs this hook, then the re-judge (OT-SES-253, OT-SES-260). This hook may run before the
    /// <c>REFRESHED</c> write completes, and the client can read <c>REFRESHED</c> and raise
    /// <see cref="SessionClient.AuthenticationRefreshed"/> before this hook has run or finished; state that only this
    /// hook sets is not yet visible at that moment. If this hook throws while <c>REFRESHED</c> is still not taken by
    /// the transport, the server closes <c>internal-error</c> at once without waiting for the re-judge (OT-SES-260).
    /// </remarks>
    public Action<SessionPrincipal>? OnCredentialRefreshed { get; init; }

    /// <summary>
    /// When set, the server waits for this task after it has judged <c>AUTHENTICATE</c> and before it writes
    /// <c>AUTHENTICATED</c>. Tests use it for OT-SES-223 (a stream that arrives before readiness).
    /// </summary>
    public Task? HoldAuthentication { get; init; }

    /// <summary>Throws when a value is outside the specification's ceiling.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The grace is negative or above 30 s, the idle timeout is below 30 s or above one hour, the keep-alive
    /// interval is below 1 s or above 10 s, the WebSocket ping interval is below 1 s or above 15 s, the re-judge
    /// deadline or the refresh validation deadline is not greater than zero and at most 30 s, a lifetime is not
    /// positive, the maximum credential lifetime is below 30 s or above 24 hours, the session buffer is below one byte or
    /// above 16 MiB, the file message limit is below 98,304 bytes or above 4 MiB, or the stream-reset dispose bound is
    /// not positive.
    /// </exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(RefreshPolicy);
        ArgumentNullException.ThrowIfNull(Authorizer);
        CredentialBounds.CheckExpiryGrace(ExpiryGrace, nameof(ExpiryGrace));
        CredentialBounds.CheckMaximumCredentialLifetime(
            MaximumCredentialLifetime,
            nameof(MaximumCredentialLifetime)
        );

        if (SessionBufferBytes < 1 || SessionBufferBytes > SessionLimits.SessionBufferedBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SessionBufferBytes),
                SessionBufferBytes,
                "sessionBufferBytes is at least one byte and at most 16 MiB (OT-SES-930)."
            );
        }

        if (
            FileMessageLimitBytes < SessionLimits.FileMessageLimitFloorBytes
            || FileMessageLimitBytes > SessionLimits.FileMessageLimitBytes
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(FileMessageLimitBytes),
                FileMessageLimitBytes,
                "fileMessageLimitBytes is at least 98,304 bytes and at most 4 MiB (OT-SES-328, section 12)."
            );
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HandshakeTimeout, TimeSpan.Zero);
        if (
            IdleTimeout < TimeSpan.FromSeconds(SessionLimits.IdleTimeoutFloorSeconds)
            || IdleTimeout > TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(IdleTimeout),
                IdleTimeout,
                "idleTimeout is at least 30 seconds and at most one hour (OT-SES-021)."
            );
        }

        if (
            KeepAliveInterval < TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMinimumSeconds)
            || KeepAliveInterval
                > TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMaximumSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(KeepAliveInterval),
                KeepAliveInterval,
                "keepAliveInterval is at least 1 second and at most 10 seconds (OT-SES-021)."
            );
        }

        if (
            WebSocketPingInterval
                < TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds)
            || WebSocketPingInterval
                > TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMaximumSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(WebSocketPingInterval),
                WebSocketPingInterval,
                "webSocketPingInterval is at least 1 second and at most 15 seconds (OT-SES-940)."
            );
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            StreamResetDisposeTimeout,
            TimeSpan.Zero
        );
        if (
            RejudgeDeadline <= TimeSpan.Zero
            || RejudgeDeadline > TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(RejudgeDeadline),
                RejudgeDeadline,
                "rejudgeDeadline is greater than zero and at most 30 seconds (OT-SES-259)."
            );
        }

        CredentialBounds.CheckTerminalWriteDeadline(
            TerminalWriteDeadline,
            nameof(TerminalWriteDeadline)
        );

        if (HeldInputDeadline <= TimeSpan.Zero || HeldInputDeadline > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(
                nameof(HeldInputDeadline),
                HeldInputDeadline,
                "heldInputDeadline is greater than zero and at most 30 seconds (OT-SES-266)."
            );
        }

        if (
            RefreshValidationDeadline <= TimeSpan.Zero
            || RefreshValidationDeadline
                > TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(RefreshValidationDeadline),
                RefreshValidationDeadline,
                "refreshValidationDeadline is greater than zero and at most 30 seconds (OT-SES-261)."
            );
        }

        if (DrainDeadline < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DrainDeadline));
        }

        if (RateLimitTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RateLimitTimeout),
                RateLimitTimeout,
                "rateLimitTimeout must be zero or greater (OT-SES-317)."
            );
        }
    }
}

/// <summary>The client options of OT-SES-258 and appendix A.</summary>
public sealed class SessionClientOptions
{
    /// <summary>The clock the handshake budget and the refresh schedule use.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Whether the client sends <c>REFRESH</c> by itself. Default true (appendix A <c>enableAutoRefresh</c>).</summary>
    public bool EnableAutoRefresh { get; init; } = true;

    /// <summary>The margin of OT-SES-258, default five minutes.</summary>
    public TimeSpan RefreshBeforeExpiration { get; init; } =
        TimeSpan.FromMinutes(SessionLimits.RefreshBeforeExpirationMinutes);

    /// <summary>
    /// The client's WebTransport idle timeout (OT-SES-021). The default, floor and ceiling are the server's:
    /// thirty seconds, thirty seconds and one hour. Any other value throws before a session is opened.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds);

    /// <summary>
    /// The client's WebTransport keep-alive interval (OT-SES-021). A client that controls its QUIC stack sends the
    /// same traffic as the server. The default is ten seconds, the minimum one second and the maximum ten seconds.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds);

    /// <summary>
    /// The client-side handshake budget of OT-SES-228: default 10 seconds, greater than zero and at most 30 seconds.
    /// Any other value throws before a session is opened. Counted from session establishment on
    /// <see cref="TimeProvider"/> (for a <see cref="SessionClient"/> constructed directly, from its construction).
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds);

    /// <summary>The catalog version the client writes in <c>HELLO</c>.</summary>
    public required string CatalogVersion { get; init; }

    /// <summary>
    /// Throws when <see cref="HandshakeTimeout"/> is outside OT-SES-228, or when <see cref="IdleTimeout"/> or
    /// <see cref="KeepAliveInterval"/> is outside OT-SES-021.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The handshake timeout is not greater than zero and at most 30 s, the idle timeout is below 30 s or above one
    /// hour, or the keep-alive interval is below 1 s or above 10 s.
    /// </exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider);
        if (
            HandshakeTimeout <= TimeSpan.Zero
            || HandshakeTimeout > TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(HandshakeTimeout),
                HandshakeTimeout,
                "handshakeTimeout is greater than zero and at most 30 seconds (OT-SES-228)."
            );
        }

        if (
            IdleTimeout < TimeSpan.FromSeconds(SessionLimits.IdleTimeoutFloorSeconds)
            || IdleTimeout > TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(IdleTimeout),
                IdleTimeout,
                "idleTimeout is at least 30 seconds and at most one hour (OT-SES-021)."
            );
        }

        if (
            KeepAliveInterval < TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMinimumSeconds)
            || KeepAliveInterval
                > TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMaximumSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(KeepAliveInterval),
                KeepAliveInterval,
                "keepAliveInterval is at least 1 second and at most 10 seconds (OT-SES-021)."
            );
        }
    }
}
