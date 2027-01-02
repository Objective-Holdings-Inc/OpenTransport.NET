// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// Accepts WebSocket upgrades and runs a <see cref="SessionServer"/> on each one the CONNECT checks accept.
/// Credentials travel in the <c>AUTHENTICATE</c> frame (OT-SES-013).
/// </summary>
public sealed class WebSocketSessionHost : IAsyncDisposable, IOpenTransportRevocationTarget
{
    private readonly string _mount;
    private readonly SessionOptions _options;
    private readonly ICredentialValidator _validator;
    private readonly IOperationCatalog _catalog;
    private readonly IOperationHandler? _handler;
    private readonly IReadOnlyList<IRecordHub>? _recordHubs;
    private readonly Func<SessionHandlerScope>? _scopeFactory;
    private readonly Func<
        SessionScopeContext,
        CancellationToken,
        ValueTask<SessionHandlerScope>
    >? _asyncScopeFactory;
    private readonly int _maxSessions;
    private readonly string? _corsPolicyName;
    private readonly Channel<WebSocketServerSession> _accepted;
    private readonly List<WebSocketServerSession> _tracked = [];
    private readonly HeldSessions _held = new();
    private readonly object _revocationGate = new();
    private IDisposable? _revocationAttachment;
    private SubjectRevoker? _attachedRevoker;
    private long _recoveryGeneration;
    private volatile bool _takingSessions = true;
    private int _sessions;
    private int _live;
    private int _disposed;
    private TimeProvider _silenceClock = TimeProvider.System;

    private WebSocketSessionHost(
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler,
        IReadOnlyList<IRecordHub>? recordHubs,
        Func<SessionHandlerScope>? scopeFactory,
        Func<
            SessionScopeContext,
            CancellationToken,
            ValueTask<SessionHandlerScope>
        >? asyncScopeFactory,
        int maxSessions,
        string? corsPolicyName = null
    )
    {
        _mount = mount;
        _options = options;
        _validator = validator;
        _catalog = catalog;
        _handler = handler;
        _recordHubs = recordHubs;
        _scopeFactory = scopeFactory;
        _asyncScopeFactory = asyncScopeFactory;
        _maxSessions = maxSessions;
        _corsPolicyName = corsPolicyName;
        _accepted = Channel.CreateBounded<WebSocketServerSession>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            }
        );
    }

    /// <summary>Whether another session is accepted. False answers 503 (OT-SES-005).</summary>
    public bool TakingSessions
    {
        get => _takingSessions;
        set => _takingSessions = value;
    }

    /// <summary>Sessions still referenced because they have not ended.</summary>
    internal int TrackedSessions
    {
        get
        {
            lock (_tracked)
            {
                return _tracked.Count;
            }
        }
    }

    /// <summary>Places under the session cap held now: one per upgrade request that has not ended.</summary>
    internal int ActiveSessions => Volatile.Read(ref _sessions);

    /// <summary>Sessions built and not yet disposed.</summary>
    internal int LiveSessions => Volatile.Read(ref _live);

    /// <summary>Runs after a request that held a place under the cap ended and freed it. Tests wait on it.</summary>
    internal Action? AfterRequestEnded { get; set; }

    internal TimeSpan PingInterval => _options.WebSocketPingInterval;

    /// <summary>Clock for the 30 s silence close and the keep-alive ping (OT-SES-940). Tests replace it; production uses the system clock.</summary>
    internal TimeProvider SilenceClock
    {
        get => _silenceClock;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _silenceClock = value;
        }
    }

    /// <summary>
    /// Sessions the CONNECT checks accepted. The caller disposes each one; its place under the session cap is free
    /// when its transport has ended. A session whose transport closes before it is yielded here is
    /// disposed by the host and never yielded.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The sessions.</returns>
    public async IAsyncEnumerable<WebSocketServerSession> AcceptAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        while (await _accepted.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_accepted.Reader.TryRead(out var session))
            {
                if (session.TryClaim())
                {
                    yield return session;
                }
            }
        }
    }

    /// <summary>
    /// Counts active sessions on this host whose principal matches <paramref name="subject"/> and
    /// <paramref name="issuer"/> (ordinal, OT-SES-252). Host-local only. Anonymous sessions never match (OT-SES-226).
    /// Sessions already closing or closed (for any reason) and sessions still handshaking are excluded.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <returns>The number of matching active sessions on this host.</returns>
    public int CountBySubject(string subject, string issuer) =>
        SubjectRevocation.Count(_tracked, static s => s.Server, subject, issuer);

    /// <summary>
    /// Closes every active session on this host whose principal matches <paramref name="subject"/> and
    /// <paramref name="issuer"/> as <c>auth-expired</c> (OT-SES-225, OT-SES-240). Host-local only; anonymous sessions
    /// never match (OT-SES-226). Record the revocation in the credential validator store before calling this method
    /// so new handshakes and refreshes are refused; pending handshakes that overlap this call are closed
    /// <c>auth-expired</c> before becoming ready if their principal matches. All matching sessions are marked closing
    /// before any close write begins, then closed concurrently; cancellation does not stop marking targets closing,
    /// and a failing close does not skip other targets (failures are thrown after all targets are awaited).
    /// Sessions already closing or closed (for any reason) are skipped, so repeated calls are idempotent.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <param name="cancellationToken">Cancels the close writes; sessions already marked closing still end.</param>
    /// <returns>The number of matching active sessions marked closing and asked to revoke.</returns>
    /// <remarks>
    /// If a single close fails with a non-cancellation exception, that exception is rethrown unchanged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> or <paramref name="issuer"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled and every failing close failed with cancellation.</exception>
    /// <exception cref="AggregateException">More than one close failed, and not all failures were due to cancellation of <paramref name="cancellationToken"/>.</exception>
    public ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    ) =>
        SubjectRevocation.RevokeAsync(
            _tracked,
            _held,
            static s => s.Server,
            subject,
            issuer,
            cancellationToken
        );

    /// <inheritdoc />
    public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Interlocked.Increment(ref _recoveryGeneration);
        lock (_tracked)
        {
            foreach (var session in _tracked)
            {
                if (session.Server.TryGetAuthenticatedSubject(out var subject, out var issuer))
                {
                    destination.Add((subject, issuer));
                }
            }
        }

        _held.CollectActiveSubjects(destination);
    }

    internal void AttachSubjectRevoker(SubjectRevoker revoker)
    {
        ArgumentNullException.ThrowIfNull(revoker);
        lock (_revocationGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_revocationAttachment is not null)
            {
                if (!ReferenceEquals(Volatile.Read(ref _attachedRevoker), revoker))
                {
                    throw new InvalidOperationException(
                        "This host is already attached to a different SubjectRevoker."
                    );
                }

                return;
            }
        }

        var genBefore = Volatile.Read(ref _recoveryGeneration);
        var created = revoker.Attach(this);
        try
        {
            lock (_revocationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (_revocationAttachment is null)
                {
                    _revocationAttachment = created;
                    Volatile.Write(ref _attachedRevoker, revoker);
                    created = null;
                }
                else if (!ReferenceEquals(Volatile.Read(ref _attachedRevoker), revoker))
                {
                    throw new InvalidOperationException(
                        "This host is already attached to a different SubjectRevoker."
                    );
                }
            }
        }
        finally
        {
            created?.Dispose();
        }

        if (Volatile.Read(ref _recoveryGeneration) != genBefore)
        {
            revoker.RequestRecovery();
        }
    }

    private void WireRevocationRaceGuard(SessionServer server) =>
        server.UseSubjectRevocationRaceGuard(
            () => Volatile.Read(ref _recoveryGeneration),
            RequestRecoveryIfAttached
        );

    private void RequestRecoveryIfAttached() =>
        Volatile.Read(ref _attachedRevoker)?.RequestRecovery();

    /// <summary>Stops accepting and disposes sessions the caller has not disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        IDisposable? attachment;
        lock (_revocationGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            attachment = _revocationAttachment;
            _revocationAttachment = null;
            Volatile.Write(ref _attachedRevoker, null);
        }

        attachment?.Dispose();
        _accepted.Writer.TryComplete();
        WebSocketServerSession[] tracked;
        lock (_tracked)
        {
            tracked = [.. _tracked];
        }

        foreach (var session in tracked)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static WebSocketSessionHost Create(
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler,
        IReadOnlyList<IRecordHub>? recordHubs,
        int maxSessions,
        string? corsPolicyName = null
    ) =>
        Create(
            mount,
            options,
            validator,
            catalog,
            handler,
            recordHubs,
            scopeFactory: null,
            maxSessions,
            asyncScopeFactory: null,
            corsPolicyName
        );

    internal static WebSocketSessionHost Create(
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler,
        IReadOnlyList<IRecordHub>? recordHubs,
        Func<SessionHandlerScope>? scopeFactory,
        int maxSessions,
        Func<
            SessionScopeContext,
            CancellationToken,
            ValueTask<SessionHandlerScope>
        >? asyncScopeFactory = null,
        string? corsPolicyName = null
    )
    {
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        if (corsPolicyName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(corsPolicyName);
        }

        options.Validate();
        return new WebSocketSessionHost(
            mount,
            options,
            validator,
            catalog,
            handler,
            recordHubs,
            scopeFactory,
            asyncScopeFactory,
            maxSessions,
            corsPolicyName
        );
    }

    // The origin policy of this request: SessionOptions.OriginPolicy when set, else the configured allowed-origin list
    // of the CORS registration for this host's named policy (or default when null). With neither, a browser origin is
    // refused.
    private IOpenTransportOriginPolicy? OriginPolicyFor(HttpContext context)
    {
        if (_options.OriginPolicy is { } policy)
        {
            return policy;
        }

        var source = context.RequestServices.GetService<OpenTransportOriginSource>();
        return source is null
            ? null
            : new OpenTransportOriginPolicy(source, context, _corsPolicyName);
    }

    // A policy that throws is a fault, not an answer: it is recorded and the upgrade is refused with 403 (design section 5).
    private async Task<SessionConnectResponse> JudgeAsync(
        HttpContext context,
        SessionConnectRequest connect
    )
    {
        try
        {
            return await SessionConnect
                .AcceptAsync(
                    connect,
                    _mount,
                    [],
                    OriginPolicyFor(context),
                    TakingSessions,
                    context.RequestAborted
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !context.RequestAborted.IsCancellationRequested
            )
        {
            SessionTelemetry.RecordAcceptFault(
                SessionTransportKind.WebSocket,
                context.Request.Protocol == "HTTP/2" ? "2" : "1",
                SessionTelemetry.OriginPolicyFaultStage,
                exception
            );
            return new SessionConnectResponse(StatusCodes.Status403Forbidden, null);
        }
    }

    internal async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var originHeaders = context.Request.Headers.Origin;
        if (originHeaders.Count > 1)
        {
            // Several Origin headers are not one origin (design section 5): refused before the list is consulted.
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var origin = originHeaders.Count == 0 ? null : originHeaders[0];
        var connect = new SessionConnectRequest(
            SessionTransportKind.WebSocket,
            context.Request.Path + context.Request.QueryString,
            [.. context.WebSockets.WebSocketRequestedProtocols],
            origin,
            context.Request.Headers.Authorization.Count > 0,
            RequestOrigin.OwnOrigin(context)
        );
        var response = await JudgeAsync(context, connect).ConfigureAwait(false);
        if (!response.Accepted || response.Protocol is null || response.Codec is not { } codec)
        {
            context.Response.StatusCode = response.Status;
            return;
        }

        // The session cap (OT-SES-005): the place is taken before the upgrade, so a refused
        // upgrade builds nothing. It is free when the transport has ended, or when the request ends
        // without a session.
        if (!TryReserveSlot())
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var held = 1;
        void FreeSlot()
        {
            if (Interlocked.Exchange(ref held, 0) == 1)
            {
                Interlocked.Decrement(ref _sessions);
            }
        }

        try
        {
            await ServeAsync(context, response.Protocol, codec, FreeSlot).ConfigureAwait(false);
        }
        finally
        {
            FreeSlot();
            AfterRequestEnded?.Invoke();
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "StartServer transfers the wire to WebSocketServerSession."
    )]
    private async Task ServeAsync(
        HttpContext context,
        string protocol,
        SessionCodecKind codec,
        Action freeSlot
    )
    {
        var diRateLimiter = _options.RateLimiter is null
            ? context.RequestServices?.GetService(typeof(IOpenTransportRateLimiter))
                as IOpenTransportRateLimiter
            : null;
        // Looked up when an exception is mapped, inside the fail-closed guard: a throwing DI
        // factory does not refuse the upgrade. The request, and so its services, lasts as long as
        // the session.
        Func<IOpenTransportExceptionMapper?>? diExceptionMapper = null;
        if (_options.ExceptionMapper is null && context.RequestServices is { } services)
        {
            diExceptionMapper = () =>
                services.GetService(typeof(IOpenTransportExceptionMapper))
                as IOpenTransportExceptionMapper;
        }

        var sessionOptions = SessionOptionsFor(context.RequestServices);
        WebSocketWire? wire = await WebSocketWire
            .AcceptAsync(context, protocol)
            .ConfigureAwait(false);
        var acceptedWire = wire;
        WebSocketServerSession? wrapped = null;

        try
        {
            try
            {
                wrapped = StartServer(
                    wire,
                    codec,
                    SessionTelemetry.HttpVersion(context.Request.Protocol),
                    context.Connection.RemoteIpAddress,
                    sessionOptions,
                    diRateLimiter,
                    diExceptionMapper
                );
                wire = null;
            }
            catch (ArgumentException)
            {
                if (wire is not null)
                {
                    await wire.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }

            // A session whose transport closes while it waits for room in the accept channel stops waiting.
            var closed = wrapped.Transport.WhenClosed;
            using (
                var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
            )
            {
                var write = _accepted.Writer.WriteAsync(wrapped, stop.Token).AsTask();
                if (await Task.WhenAny(write, closed).ConfigureAwait(false) != write)
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }

                try
                {
                    await write.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await wrapped.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                catch (ChannelClosedException)
                {
                    await wrapped.DisposeAsync().ConfigureAwait(false);
                    return;
                }
            }

            // The HttpContext owns the WebSocket. Returning here disposes it; wait until the session is
            // disposed so the close handshake can finish. A session that closes before the caller took it
            // from AcceptAsync is the host's: it is disposed here and never yielded.
            await Task.WhenAny(wrapped.WhenDisposed, closed).ConfigureAwait(false);
            var disposing =
                !wrapped.WhenDisposed.IsCompleted && wrapped.TryClaim()
                    ? wrapped.DisposeAsync().AsTask()
                    : Task.CompletedTask;
            // OT-SES-005: the place is held until the connection has ended, whether or not the application has disposed
            // the session yet. A close of this side is "closed" before the peer has answered it.
            await Task.WhenAny(wrapped.WhenDisposed, wrapped.ConnectionEnded).ConfigureAwait(false);
            freeSlot();
            await disposing.ConfigureAwait(false);
            await wrapped.WhenDisposed.ConfigureAwait(false);
        }
        finally
        {
            acceptedWire.DetachAbort();
            wrapped?.SignalConnectionEnded();
        }
    }

    // The logger factory is a singleton, so the logger outlives the request's service scope.
    internal SessionOptions SessionOptionsFor(IServiceProvider? services)
    {
        if (services?.GetService(typeof(ILoggerFactory)) is not ILoggerFactory factory)
        {
            return _options;
        }

        var logger = factory.CreateLogger(WebSocketLog.Category);
        return _options.WithReports(
            (context, exception, outcome) =>
                WebSocketLog.Report(logger, context, exception, outcome),
            operationKey => WebSocketLog.ProblemDowngraded(logger, operationKey),
            (kind, exception) => WebSocketLog.ReportScopeFault(logger, kind, exception),
            (operationKey, exception) =>
                WebSocketLog.ReportRateLimiterFailure(logger, operationKey, exception)
        );
    }

    /// <summary>Takes a place under the cap, or false when every place is held. No check-then-add race.</summary>
    private bool TryReserveSlot()
    {
        var held = Volatile.Read(ref _sessions);
        while (held < _maxSessions)
        {
            var seen = Interlocked.CompareExchange(ref _sessions, held + 1, held);
            if (seen == held)
            {
                return true;
            }

            held = seen;
        }

        return false;
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebSocketServerSession.DisposeAsync disposes the server and the duplex. A constructor failure disposes both before the exception leaves."
    )]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A session that fails to start must release the duplex it already started. The exception still leaves this method."
    )]
    private WebSocketServerSession StartServer(
        WebSocketWire wire,
        SessionCodecKind codec,
        string httpVersion,
        IPAddress? remoteAddress,
        SessionOptions sessionOptions,
        IOpenTransportRateLimiter? diRateLimiter,
        Func<IOpenTransportExceptionMapper?>? diExceptionMapper
    )
    {
        var duplex = WebSocketDuplex.ForServer(
            wire,
            codec,
            _options.TimeProvider,
            _options.StreamResetDisposeTimeout,
            SilenceClock,
            _options.WebSocketPingInterval,
            _options.SessionBufferBytes,
            remoteAddress,
            payload =>
                OperationMessageLimit.Judge(
                    codec,
                    _catalog,
                    _options.FileMessageLimitBytes,
                    payload.Span
                )
        );
        SessionServer? server = null;
        Activity? activity = null;
        SessionHandlerScope? scope = null;
        WebSocketServerSession? wrapped = null;
        try
        {
            // The activity of the session runs until its transport closes (SessionTelemetry).
            activity = SessionTelemetry.Establish(SessionTransportKind.WebSocket, httpVersion);
            if (_asyncScopeFactory is not null)
            {
                server = new SessionServer(
                    duplex,
                    sessionOptions,
                    _validator,
                    _catalog,
                    _asyncScopeFactory
                );
            }
            else
            {
                if (_scopeFactory is not null)
                {
                    scope = _scopeFactory();
                    ArgumentNullException.ThrowIfNull(scope);
                }

                server = new SessionServer(
                    duplex,
                    sessionOptions,
                    _validator,
                    _catalog,
                    scope?.Handler ?? _handler,
                    scope?.RecordHubs ?? _recordHubs
                );
            }

            server.UseSessionBuffer(duplex.Budget);
            WireRevocationRaceGuard(server);
            if (diRateLimiter is not null)
            {
                server.UseRateLimiter(diRateLimiter);
            }

            if (diExceptionMapper is not null)
            {
                server.UseExceptionMapper(diExceptionMapper);
            }

            if (scope?.OnCredentialRefreshed is { } onCredentialRefreshed)
            {
                server.UseScopeRefresh(onCredentialRefreshed);
            }

            scope?.Attach?.Invoke(server);
            wrapped = new WebSocketServerSession(
                server,
                duplex,
                ended =>
                {
                    Interlocked.Decrement(ref _live);
                    Forget(ended);
                },
                scope
            );
            server = null;
            scope = null;
            Interlocked.Increment(ref _live);
            lock (_tracked)
            {
                _tracked.Add(wrapped);
            }

            duplex.AttachClosed(() =>
            {
                _held.Keep(wrapped.Server);
                Forget(wrapped);
                SessionTelemetry.End(activity);
            });
            wrapped.Server.Start();
            return wrapped;
        }
        catch
        {
            SessionTelemetry.End(activity);
            if (wrapped is not null)
            {
                wrapped.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            else
            {
                if (server is not null)
                {
                    server.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                if (scope is not null)
                {
                    scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                duplex.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            throw;
        }
    }

    private void Forget(WebSocketServerSession session)
    {
        lock (_tracked)
        {
            _tracked.Remove(session);
        }
    }
}

/// <summary>Maps the session WebSocket upgrade onto an ASP.NET Core endpoint (OT-SES-001, 005, 010, 012, 013).</summary>
public static class WebSocketSessionEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <c>/{mount}-ws</c>. The pipeline must already call <c>UseWebSockets</c>. Credentials are not read
    /// from the URL, query or headers (OT-SES-013).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: upgraded sessions whose transport has not ended. An upgrade over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1. For HTTP/1.1 upgrades, set Kestrel's
    /// <c>MaxConcurrentUpgradedConnections</c> to at least this value: below it, Kestrel fails HTTP/1.1 upgrades with 500
    /// (HTTP/2 RFC 8441 Extended CONNECT streams are not counted against <c>MaxConcurrentUpgradedConnections</c>, so
    /// <paramref name="maxSessions"/> remains the binding cap for both HTTP/1.1 and HTTP/2).
    /// </param>
    /// <param name="handler">The application handler. Omit when the caller only handshakes.</param>
    /// <param name="recordHubs">Record operations this host drives. Omit when none are registered.</param>
    /// <param name="corsPolicyName">Optional named CORS policy for this host; defaults to the default policy when null.</param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        string? corsPolicyName = null
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (corsPolicyName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(corsPolicyName);
            OpenTransportCorsServiceCollectionExtensions.RecordBoundPolicyName(
                endpoints.ServiceProvider,
                corsPolicyName
            );
        }

        var host = WebSocketSessionHost.Create(
            mount,
            options,
            validator,
            catalog,
            handler,
            recordHubs,
            maxSessions,
            corsPolicyName
        );
        endpoints
            .Map("/" + mount + "-ws", host.HandleAsync)
            .WithMetadata(OpenTransportEndpointMarker.Instance);
        TryAttachSubjectRevoker(endpoints.ServiceProvider, host);
        return host;
    }

    /// <summary>
    /// Maps <c>/{mount}-ws</c> and builds one <see cref="SessionHandlerScope"/> per accepted session (OT-SES-600).
    /// The pipeline must already call <c>UseWebSockets</c>. Credentials are not read from the URL, query or headers
    /// (OT-SES-013).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: upgraded sessions whose transport has not ended. An upgrade over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">Creates the handler, record hubs and owner of one session. Disposed when the session ends.</param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionHandlerScope> scopeFactory
    ) =>
        MapOpenTransportWebSocket(
            endpoints,
            mount,
            options,
            validator,
            catalog,
            maxSessions,
            scopeFactory,
            corsPolicyName: null
        );

    /// <summary>
    /// Maps <c>/{mount}-ws</c> and builds one <see cref="SessionHandlerScope"/> per accepted session (OT-SES-600).
    /// The pipeline must already call <c>UseWebSockets</c>. Credentials are not read from the URL, query or headers
    /// (OT-SES-013).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: upgraded sessions whose transport has not ended. An upgrade over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">Creates the handler, record hubs and owner of one session. Disposed when the session ends.</param>
    /// <param name="corsPolicyName">Optional named CORS policy for this host; defaults to the default policy when null.</param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionHandlerScope> scopeFactory,
        string? corsPolicyName
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        if (corsPolicyName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(corsPolicyName);
            OpenTransportCorsServiceCollectionExtensions.RecordBoundPolicyName(
                endpoints.ServiceProvider,
                corsPolicyName
            );
        }

        var host = WebSocketSessionHost.Create(
            mount,
            options,
            validator,
            catalog,
            handler: null,
            recordHubs: null,
            scopeFactory,
            maxSessions,
            asyncScopeFactory: null,
            corsPolicyName
        );
        endpoints
            .Map("/" + mount + "-ws", host.HandleAsync)
            .WithMetadata(OpenTransportEndpointMarker.Instance);
        TryAttachSubjectRevoker(endpoints.ServiceProvider, host);
        return host;
    }

    /// <summary>
    /// Maps <c>/{mount}-ws</c> and builds one <see cref="SessionHandlerScope"/> per accepted session after
    /// authentication completes (OT-SES-600).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: upgraded sessions whose transport has not ended. An upgrade over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs, refresh hook, and owner of one session after authentication completes.
    /// Disposed when the session ends.
    /// </param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory
    ) =>
        MapOpenTransportWebSocket(
            endpoints,
            mount,
            options,
            validator,
            catalog,
            maxSessions,
            scopeFactory,
            corsPolicyName: null
        );

    /// <summary>
    /// Maps <c>/{mount}-ws</c> and builds one <see cref="SessionHandlerScope"/> per accepted session after
    /// authentication completes (OT-SES-600).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: upgraded sessions whose transport has not ended. An upgrade over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs, refresh hook, and owner of one session after authentication completes.
    /// Disposed when the session ends.
    /// </param>
    /// <param name="corsPolicyName">Optional named CORS policy for this host; defaults to the default policy when null.</param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
        string? corsPolicyName
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        if (corsPolicyName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(corsPolicyName);
            OpenTransportCorsServiceCollectionExtensions.RecordBoundPolicyName(
                endpoints.ServiceProvider,
                corsPolicyName
            );
        }

        var host = WebSocketSessionHost.Create(
            mount,
            options,
            validator,
            catalog,
            handler: null,
            recordHubs: null,
            scopeFactory: null,
            maxSessions,
            asyncScopeFactory: scopeFactory,
            corsPolicyName
        );
        endpoints
            .Map("/" + mount + "-ws", host.HandleAsync)
            .WithMetadata(OpenTransportEndpointMarker.Instance);
        TryAttachSubjectRevoker(endpoints.ServiceProvider, host);
        return host;
    }

    private static void TryAttachSubjectRevoker(
        IServiceProvider services,
        WebSocketSessionHost host
    )
    {
        if (services.GetService<SubjectRevoker>() is { } revoker)
        {
            host.AttachSubjectRevoker(revoker);
        }
    }
}

/// <summary>One accepted server session. Dispose closes the transport, then the <see cref="SessionServer"/>.</summary>
public sealed class WebSocketServerSession : IAsyncDisposable
{
    private readonly WebSocketDuplex _transport;
    private readonly Action<WebSocketServerSession> _forget;
    private readonly IAsyncDisposable? _scope;
    private readonly TaskCompletionSource _disposedWait = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _disposed;
    private int _claimed;

    internal Task WhenDisposed => _disposedWait.Task;

    internal Task ConnectionEnded => _transport.WhenConnectionEnded;

    internal void SignalConnectionEnded() => _transport.SignalConnectionEnded();

    /// <summary>True once, for whichever takes the session first: <c>AcceptAsync</c> or the host.</summary>
    internal bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    internal WebSocketServerSession(
        SessionServer server,
        WebSocketDuplex transport,
        Action<WebSocketServerSession> forget,
        IAsyncDisposable? scope = null
    )
    {
        Server = server;
        _transport = transport;
        _forget = forget;
        _scope = scope;
    }

    /// <summary>The session protocol.</summary>
    public SessionServer Server { get; }

    /// <summary>The abstract duplex session.</summary>
    public IDuplexSession Transport => _transport;

    /// <summary>
    /// The WebSocket. Not public (OpenTransport.NET-archive#90): it takes one send at a time, and the session mux guards that with its
    /// write lock and charges each send to the session budget, so any send beside the mux breaks both. Tests
    /// that play a hostile peer send on it while the mux is idle.
    /// </summary>
    internal System.Net.WebSockets.WebSocket Socket => _transport.Socket;

    internal int BufferedBytes => _transport.BufferedBytes;

    /// <summary>Tests observe the host as this session's transport is about to be disposed. Production leaves it null.</summary>
    internal Action? BeforeTransportDispose { get; set; }

    /// <summary>Closes the WebSocket, then disposes the <see cref="SessionServer"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            try
            {
                BeforeTransportDispose?.Invoke();
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                // Only now: a revocation by subject reaches the session until its transport has ended.
                _forget(this);
                // The server owns the scope it created after authentication.
                await Server.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (_scope is not null)
                {
                    await Server.DisposeAfterScopeRefreshAsync(_scope).ConfigureAwait(false);
                }
            }
            finally
            {
                _disposedWait.TrySetResult();
            }
        }
    }
}
