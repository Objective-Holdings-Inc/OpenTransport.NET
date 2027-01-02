// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>
/// Accepts WebTransport sessions and runs a <see cref="SessionServer"/> on each one the CONNECT checks accept.
/// The caller owns <see cref="Listener"/>.
/// </summary>
public sealed class WebTransportSessionHost : IAsyncDisposable, IOpenTransportRevocationTarget
{
    private readonly WebTransportListener _listener;
    private readonly string _mount;
    private readonly string[] _allowedOrigins;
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
    private static readonly TimeSpan AcceptTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefusalTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _run = new();
    private readonly Channel<WebTransportServerSession> _accepted;
    private readonly List<WebTransportServerSession> _tracked = [];
    private readonly HashSet<Task> _pending = [];
    private readonly Lock _capacityLock = new();
    private readonly HeldSessions _held = new();
    private readonly Task[] _workers;
    private readonly int _maxSessions;
    private readonly object _revocationGate = new();
    private IDisposable? _revocationAttachment;
    private SubjectRevoker? _attachedRevoker;
    private long _recoveryGeneration;
    private volatile bool _takingSessions = true;
    private int _runningWorkers;
    private int _sessions;
    private int _queuedAccepted;
    private int _disposed;
    private readonly OriginWaitPlaces _originPlaces = new();
    private readonly ListenerCertificateNames? _certificateNames;

    private WebTransportSessionHost(
        WebTransportListener listener,
        string mount,
        string[] allowedOrigins,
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
        ListenerCertificateNames? certificateNames = null
    )
    {
        _listener = listener;
        _maxSessions = maxSessions;
        _mount = mount;
        _allowedOrigins = allowedOrigins;
        _options = options;
        _certificateNames = certificateNames;
        _validator = validator;
        _catalog = catalog;
        _handler = handler;
        _recordHubs = recordHubs;
        _scopeFactory = scopeFactory;
        _asyncScopeFactory = asyncScopeFactory;
        _accepted = Channel.CreateUnbounded<WebTransportServerSession>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }
        );
        _runningWorkers = ConnectWorkerCount;
        _workers = new Task[ConnectWorkerCount];
        for (var i = 0; i < _workers.Length; i++)
        {
            _workers[i] = Task.Run(() => ServeWorkerAsync(_run.Token));
        }
    }

    /// <summary>
    /// Accepted sessions waiting for the caller. A further CONNECT is refused with 503 (OT-SES-005)
    /// instead of waiting on this queue.
    /// </summary>
    internal const int AcceptQueueCapacity = 16;

    /// <summary>
    /// Fixed number of workers that read CONNECT requests from the listener and judge them before
    /// handing refusals and accepts off to tracked background tasks. Bounds concurrent origin-policy
    /// predicate calls so a blocking predicate backs up in the listener's bounded queues.
    /// </summary>
    internal const int ConnectWorkerCount = 4;

    /// <summary>CONNECTs that may wait on an origin load at once (design section 4); the listener's default queue depth.</summary>
    internal const int OriginWaitCapacity = 128;

    /// <summary>The listener this host accepts from. Disposing the host does not dispose it.</summary>
    public WebTransportListener Listener => _listener;

    /// <summary>Whether another session is accepted. False answers 503 (OT-SES-005).</summary>
    public bool TakingSessions
    {
        get => _takingSessions;
        set => _takingSessions = value;
    }

    /// <summary>Places taken under the session cap: sessions accepted and not yet closed.</summary>
    internal int ActiveSessions
    {
        get
        {
            lock (_capacityLock)
            {
                return _sessions;
            }
        }
    }

    /// <summary>Started sessions currently queued in the accept channel waiting for <see cref="AcceptAsync"/>.</summary>
    internal int QueuedSessions
    {
        get
        {
            lock (_capacityLock)
            {
                return _queuedAccepted;
            }
        }
    }

    /// <summary>Sessions still referenced because they have not ended. Tests assert a long-lived host drops them.</summary>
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

    /// <summary>
    /// Listens, then accepts. <paramref name="options"/> is validated first. <see cref="SessionOptions.IdleTimeout"/>
    /// and <see cref="SessionOptions.KeepAliveInterval"/> are copied onto <paramref name="listenerOptions"/> before
    /// the socket is bound (OT-SES-021). A value outside those bounds throws here, and nothing is bound.
    /// </summary>
    /// <param name="listenerOptions">The listener options. Liveness fields are overwritten from <paramref name="options"/>.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="handler">The application handler. Omit when the caller only handshakes.</param>
    /// <param name="recordHubs">Record operations this host drives. Omit when none are registered.</param>
    /// <param name="cancellationToken">Cancels the listen.</param>
    /// <returns>The host. The caller disposes <see cref="Listener"/>.</returns>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns Listener and disposes it. The catch disposes it when Start fails."
    )]
    public static async Task<WebTransportSessionHost> ListenAsync(
        WebTransportListenerOptions listenerOptions,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(listenerOptions);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        listenerOptions.IdleTimeout = options.IdleTimeout;
        listenerOptions.KeepAliveInterval = options.KeepAliveInterval;
        var listener = await WebTransportListener
            .ListenAsync(listenerOptions, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return new WebTransportSessionHost(
                listener,
                mount,
                [.. allowedOrigins],
                options,
                validator,
                catalog,
                handler,
                recordHubs,
                scopeFactory: null,
                maxSessions,
                certificateNames: ListenerCertificateNames.Of(listenerOptions.ServerCertificate)
            );
        }
        catch
        {
            await listener.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Starts accepting. The accept loop is running before this returns.</summary>
    /// <param name="listener">The listener. The caller keeps it.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="handler">The application handler. Omit when the caller only handshakes.</param>
    /// <param name="recordHubs">Record operations this host drives. Omit when none are registered.</param>
    /// <returns>The host.</returns>
    public static WebTransportSessionHost Start(
        WebTransportListener listener,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null
    )
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        var origins = new string[allowedOrigins.Count];
        for (var i = 0; i < allowedOrigins.Count; i++)
        {
            origins[i] = allowedOrigins[i];
        }

        return new WebTransportSessionHost(
            listener,
            mount,
            origins,
            options,
            validator,
            catalog,
            handler,
            recordHubs,
            scopeFactory: null,
            maxSessions
        );
    }

    /// <summary>
    /// Listens, then accepts. One <see cref="SessionHandlerScope"/> is created per accepted session (OT-SES-600).
    /// <paramref name="options"/> is validated first. <see cref="SessionOptions.IdleTimeout"/> and
    /// <see cref="SessionOptions.KeepAliveInterval"/> are copied onto <paramref name="listenerOptions"/> before the
    /// socket is bound (OT-SES-021).
    /// </summary>
    /// <param name="listenerOptions">The listener options. Liveness fields are overwritten from <paramref name="options"/>.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs and owner of one session. Disposed when the session ends.
    /// Runs off the accept loop and may be invoked concurrently across incoming sessions (along with
    /// <see cref="SessionHandlerScope.Attach"/>), matching <c>WebSocketSessionHost</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels the listen.</param>
    /// <returns>The host. The caller disposes <see cref="Listener"/>.</returns>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns Listener and disposes it. The catch disposes it when Start fails."
    )]
    public static async Task<WebTransportSessionHost> ListenAsync(
        WebTransportListenerOptions listenerOptions,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionHandlerScope> scopeFactory,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(listenerOptions);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        listenerOptions.IdleTimeout = options.IdleTimeout;
        listenerOptions.KeepAliveInterval = options.KeepAliveInterval;
        var listener = await WebTransportListener
            .ListenAsync(listenerOptions, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return new WebTransportSessionHost(
                listener,
                mount,
                [.. allowedOrigins],
                options,
                validator,
                catalog,
                handler: null,
                recordHubs: null,
                scopeFactory: scopeFactory,
                maxSessions,
                asyncScopeFactory: null,
                certificateNames: ListenerCertificateNames.Of(listenerOptions.ServerCertificate)
            );
        }
        catch
        {
            await listener.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Starts accepting with one <see cref="SessionHandlerScope"/> per session (OT-SES-600). The accept loop is
    /// running before this returns.
    /// </summary>
    /// <param name="listener">The listener. The caller keeps it.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs and owner of one session. Disposed when the session ends.
    /// Runs off the accept loop and may be invoked concurrently across incoming sessions (along with
    /// <see cref="SessionHandlerScope.Attach"/>), matching <c>WebSocketSessionHost</c>.
    /// </param>
    /// <returns>The host.</returns>
    public static WebTransportSessionHost Start(
        WebTransportListener listener,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionHandlerScope> scopeFactory
    )
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        var origins = new string[allowedOrigins.Count];
        for (var i = 0; i < allowedOrigins.Count; i++)
        {
            origins[i] = allowedOrigins[i];
        }

        return new WebTransportSessionHost(
            listener,
            mount,
            origins,
            options,
            validator,
            catalog,
            handler: null,
            recordHubs: null,
            scopeFactory,
            maxSessions
        );
    }

    /// <summary>
    /// Listens, then accepts. One <see cref="SessionHandlerScope"/> is created per accepted session after
    /// authentication completes (OT-SES-600).
    /// </summary>
    /// <remarks>
    /// This host has no <c>ILogger</c> dependency: a failure of the scope factory, its attach, its
    /// refresh hook or a late disposal closes or ends the session and is not logged, unlike
    /// <c>WebSocketSessionHost</c>, which logs it at <c>Error</c>. A failed call scope initializer is
    /// not logged by this host either. Per-call rate-limit timeouts and exceptions (OT-SES-317) are
    /// reported through <see cref="SessionTelemetry"/> rather than <c>ILogger</c>.
    /// </remarks>
    /// <param name="listenerOptions">The listener options. Liveness fields are overwritten from <paramref name="options"/>.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs, refresh hook, and owner of one session after authentication completes.
    /// Disposed when the session ends.
    /// </param>
    /// <param name="cancellationToken">Cancels the listen.</param>
    /// <returns>The host. The caller disposes <see cref="Listener"/>.</returns>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns Listener and disposes it. The catch disposes it when Start fails."
    )]
    public static async Task<WebTransportSessionHost> ListenAsync(
        WebTransportListenerOptions listenerOptions,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(listenerOptions);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        listenerOptions.IdleTimeout = options.IdleTimeout;
        listenerOptions.KeepAliveInterval = options.KeepAliveInterval;
        var listener = await WebTransportListener
            .ListenAsync(listenerOptions, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return new WebTransportSessionHost(
                listener,
                mount,
                [.. allowedOrigins],
                options,
                validator,
                catalog,
                handler: null,
                recordHubs: null,
                scopeFactory: null,
                maxSessions,
                asyncScopeFactory: scopeFactory,
                certificateNames: ListenerCertificateNames.Of(listenerOptions.ServerCertificate)
            );
        }
        catch
        {
            await listener.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Starts accepting with one <see cref="SessionHandlerScope"/> per session created after authentication
    /// completes (OT-SES-600). The accept loop is running before this returns.
    /// </summary>
    /// <remarks>
    /// This host has no <c>ILogger</c> dependency: a failure of the scope factory, its attach, its
    /// refresh hook or a late disposal closes or ends the session and is not logged, unlike
    /// <c>WebSocketSessionHost</c>, which logs it at <c>Error</c>. A failed call scope initializer is
    /// not logged by this host either. Per-call rate-limit timeouts and exceptions (OT-SES-317) are
    /// reported through <see cref="SessionTelemetry"/> rather than <c>ILogger</c>.
    /// </remarks>
    /// <param name="listener">The listener. The caller keeps it.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. The transport clock is not this clock.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="maxSessions">
    /// The session cap: accepted sessions alive at once, until their transport closed. A CONNECT over it is refused
    /// with 503 before a session is built (OT-SES-005). At least 1.
    /// </param>
    /// <param name="scopeFactory">
    /// Creates the handler, record hubs, refresh hook, and owner of one session after authentication completes.
    /// Disposed when the session ends.
    /// </param>
    /// <returns>The host.</returns>
    public static WebTransportSessionHost Start(
        WebTransportListener listener,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        int maxSessions,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory
    )
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSessions, 1);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        var origins = new string[allowedOrigins.Count];
        for (var i = 0; i < allowedOrigins.Count; i++)
        {
            origins[i] = allowedOrigins[i];
        }

        return new WebTransportSessionHost(
            listener,
            mount,
            origins,
            options,
            validator,
            catalog,
            handler: null,
            recordHubs: null,
            scopeFactory: null,
            maxSessions,
            asyncScopeFactory: scopeFactory
        );
    }

    /// <summary>Sessions the CONNECT checks accepted. The caller disposes each one.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The sessions.</returns>
    public async IAsyncEnumerable<WebTransportServerSession> AcceptAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        while (await _accepted.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (true)
            {
                WebTransportServerSession? session;
                lock (_capacityLock)
                {
                    if (!_accepted.Reader.TryRead(out session))
                    {
                        break;
                    }

                    _queuedAccepted--;
                }

                yield return session;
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

    /// <summary>
    /// Attaches this host to <paramref name="revoker"/> when cross-server revocation is configured.
    /// Idempotent for the same revoker; refuses a second distinct revoker. The registration is disposed
    /// with the host.
    /// </summary>
    public void AttachSubjectRevoker(SubjectRevoker revoker)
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

    /// <summary>Stops accepting and disposes sessions the caller has not disposed. The listener stays open.</summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "DisposeAsync must attempt every pending CONNECT task and every tracked session even if one throws, then rethrow any failure."
    )]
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
        List<Exception>? failures = null;
        try
        {
            await _run.CancelAsync().ConfigureAwait(false);
            _accepted.Writer.TryComplete();
            foreach (var worker in _workers)
            {
                try
                {
                    await worker.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The connect workers end with dispose.
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }

            // A pending CONNECT can start another task (its accept or its refusal), so wait until none is left.
            while (true)
            {
                Task[] pending;
                lock (_pending)
                {
                    pending = [.. _pending];
                }

                if (pending.Length == 0)
                {
                    break;
                }

                try
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }

            WebTransportServerSession[] tracked;
            lock (_tracked)
            {
                tracked = [.. _tracked];
            }

            foreach (var session in tracked)
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
        finally
        {
            _run.Dispose();
        }

        if (failures is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        else if (failures is { Count: > 1 })
        {
            throw new AggregateException(failures);
        }
    }

    private async Task ServeWorkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                WebTransportSessionRequest request;
                try
                {
                    request = await _listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (WebTransportException)
                {
                    return;
                }

                DispatchConnect(request, cancellationToken);
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _runningWorkers) == 0)
            {
                _accepted.Writer.TryComplete();
            }
        }
    }

    private void DispatchConnect(
        WebTransportSessionRequest request,
        CancellationToken cancellationToken
    )
    {
        var connect = new SessionConnectRequest(
            SessionTransportKind.WebTransport,
            request.Path,
            request.Protocols,
            request.Origin,
            HasAuthorization(request.Headers),
            OwnOriginFor(request.Authority)
        );
        var judged = JudgeConnect(connect, cancellationToken);
        if (judged.IsCompletedSuccessfully)
        {
            Admit(request, judged.Result, cancellationToken);
            return;
        }

        // The origin check is waiting on a load (OT-SES-012). The worker moves on at once. The policy call holds one of
        // OriginWaitCapacity places while it runs; a CONNECT past them is refused with 503 before the policy is called.
        TrackPending(async () =>
        {
            var response = await judged.ConfigureAwait(false);
            Admit(request, response, cancellationToken);
        });
    }

    // The own origin is allowed only when the listener's certificate names the authority's host (design section 2).
    // A listener without a certificate in hand (Start with a WebTransportListener) counts no own origin.
    private string? OwnOriginFor(string authority)
    {
        if (_certificateNames is null)
        {
            return null;
        }

        if (
            !Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri)
            || !_certificateNames.Matches(uri.DnsSafeHost)
        )
        {
            return null;
        }

        return OriginText.OwnOriginOf("https", authority);
    }

    // Runs once the CONNECT checks have answered. The session slot is taken only after the origin is allowed.
    private void Admit(
        WebTransportSessionRequest request,
        SessionConnectResponse response,
        CancellationToken cancellationToken
    )
    {
        if (!response.Accepted || response.Protocol is null || response.Codec is not { } codec)
        {
            TrackPending(() => RejectRequestAsync(request, response.Status));
            return;
        }

        // If the host began stopping while the origin check ran, refuse cleanly with 503 before
        // AcceptAsync marks the request answered.
        if (cancellationToken.IsCancellationRequested)
        {
            TrackPending(() => RejectRequestAsync(request, 503));
            return;
        }

        // OT-SES-005: past the session cap, or while AcceptQueueCapacity started sessions already
        // wait in _accepted, the CONNECT is 503 and no session is built. Only the session slot is
        // reserved here; the accept-queue count increments only when a started session is enqueued.
        if (!TryReserveSlotIfQueueHasRoom())
        {
            TrackPending(() => RejectRequestAsync(request, 503));
            return;
        }

        TrackPending(() =>
            AcceptAndStartAsync(request, response.Protocol, codec, cancellationToken)
        );
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Accept-and-start tasks run off the connect workers and must observe every exception, release the reserved slot once, and report unexpected failures via SessionTelemetry."
    )]
    private async Task AcceptAndStartAsync(
        WebTransportSessionRequest request,
        string protocol,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseSlot();
            await RejectRequestAsync(request, 503).ConfigureAwait(false);
            return;
        }

        using var acceptTimeout = new CancellationTokenSource(AcceptTimeout);
        WebTransportSession session;
        try
        {
            // Once AcceptAsync starts, use its own 5 s limit (not linked to the host's stop token):
            // the QUIC layer marks the request answered before writing, so cancelling with the stop
            // token would prevent a clean 503, while an unbounded wait would let a stalling peer
            // hold a session slot and block host disposal indefinitely.
            session = await request
                .AcceptAsync(protocol, cancellationToken: acceptTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The client left while the session was accepted.
            ReleaseSlot();
            return;
        }
        catch (OperationCanceledException) when (acceptTimeout.IsCancellationRequested)
        {
            // The accept timed out waiting for the peer; do not call RejectRequestAsync because
            // the QUIC layer already marked the request answered.
            ReleaseSlot();
            return;
        }
        catch (ArgumentException)
        {
            ReleaseSlot();
            await RejectRequestAsync(request, 400).ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            ReleaseSlot();
            SessionTelemetry.RecordAcceptFault(
                SessionTransportKind.WebTransport,
                "3",
                SessionTelemetry.SessionStartFaultStage,
                exception
            );
            return;
        }

        var wrapped = await TryStartServerAsync(session, codec).ConfigureAwait(false);
        if (wrapped is null)
        {
            return;
        }

        var enqueued = false;
        if (!cancellationToken.IsCancellationRequested)
        {
            lock (_capacityLock)
            {
                if (_accepted.Writer.TryWrite(wrapped))
                {
                    _queuedAccepted++;
                    enqueued = true;
                }
            }
        }

        if (!enqueued)
        {
            try
            {
                await wrapped.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                SessionTelemetry.RecordAcceptFault(
                    SessionTransportKind.WebTransport,
                    "3",
                    SessionTelemetry.SessionStartFaultStage,
                    exception
                );
            }
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebTransportServerSession.DisposeAsync disposes the server and the duplex. A failure disposes everything it created and releases the reserved slot once."
    )]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A session that fails to start must release its resources, queue place and slot, report every fault through SessionTelemetry, and never escape."
    )]
    private async Task<WebTransportServerSession?> TryStartServerAsync(
        WebTransportSession session,
        SessionCodecKind codec
    )
    {
        WebTransportDuplex? duplex = null;
        SessionServer? server = null;
        Activity? activity = null;
        SessionHandlerScope? scope = null;
        WebTransportServerSession? wrapped = null;
        var tracked = false;
        try
        {
            duplex = WebTransportDuplex.ForServer(
                session,
                codec,
                _options.TimeProvider,
                _options.StreamResetDisposeTimeout,
                _options.SessionBufferBytes,
                payload =>
                    OperationMessageLimit.Judge(
                        codec,
                        _catalog,
                        _options.FileMessageLimitBytes,
                        payload.Span
                    )
            );
            // The activity of the session runs until its transport closes (SessionTelemetry). WebTransport runs over
            // HTTP/3.
            activity = SessionTelemetry.Establish(SessionTransportKind.WebTransport, "3");
            if (_asyncScopeFactory is not null)
            {
                server = new SessionServer(
                    duplex,
                    _options,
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
                    _options,
                    _validator,
                    _catalog,
                    scope?.Handler ?? _handler,
                    scope?.RecordHubs ?? _recordHubs
                );
            }

            server.UseSessionBuffer(duplex.Budget);
            WireRevocationRaceGuard(server);
            if (scope?.OnCredentialRefreshed is { } onCredentialRefreshed)
            {
                server.UseScopeRefresh(onCredentialRefreshed);
            }

            scope?.Attach?.Invoke(server);
            wrapped = new WebTransportServerSession(server, duplex, Forget, scope);
            server = null;
            scope = null;
            lock (_tracked)
            {
                _tracked.Add(wrapped);
                tracked = true;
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
        catch (Exception exception)
        {
            SessionTelemetry.RecordAcceptFault(
                SessionTransportKind.WebTransport,
                "3",
                SessionTelemetry.SessionStartFaultStage,
                exception
            );
            await CleanupFailedStartAsync(
                    wrapped,
                    server,
                    scope,
                    duplex,
                    session,
                    activity,
                    tracked
                )
                .ConfigureAwait(false);
            return null;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Each failed-start cleanup step is guarded independently so one failure does not skip the next or escape the teardown task; every cleanup exception is reported via SessionTelemetry."
    )]
    private async Task CleanupFailedStartAsync(
        WebTransportServerSession? wrapped,
        SessionServer? server,
        SessionHandlerScope? scope,
        WebTransportDuplex? duplex,
        WebTransportSession session,
        Activity? activity,
        bool tracked
    )
    {
        try
        {
            if (wrapped is not null)
            {
                try
                {
                    await wrapped.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    SessionTelemetry.RecordAcceptFault(
                        SessionTransportKind.WebTransport,
                        "3",
                        SessionTelemetry.SessionStartFaultStage,
                        exception
                    );
                }
            }
            else
            {
                if (server is not null)
                {
                    try
                    {
                        await server.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        SessionTelemetry.RecordAcceptFault(
                            SessionTransportKind.WebTransport,
                            "3",
                            SessionTelemetry.SessionStartFaultStage,
                            exception
                        );
                    }
                }

                if (scope is not null)
                {
                    try
                    {
                        await scope.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        SessionTelemetry.RecordAcceptFault(
                            SessionTransportKind.WebTransport,
                            "3",
                            SessionTelemetry.SessionStartFaultStage,
                            exception
                        );
                    }
                }

                if (duplex is not null)
                {
                    try
                    {
                        await duplex.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        SessionTelemetry.RecordAcceptFault(
                            SessionTransportKind.WebTransport,
                            "3",
                            SessionTelemetry.SessionStartFaultStage,
                            exception
                        );
                    }
                }
                else
                {
                    try
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        SessionTelemetry.RecordAcceptFault(
                            SessionTransportKind.WebTransport,
                            "3",
                            SessionTelemetry.SessionStartFaultStage,
                            exception
                        );
                    }
                }
            }
        }
        finally
        {
            if (!tracked)
            {
                ReleaseSlot();
            }

            SessionTelemetry.End(activity);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A background refusal teardown must observe all exceptions so none escape unobserved."
    )]
    private static async Task RejectRequestAsync(WebTransportSessionRequest request, int status)
    {
        using var timeout = new CancellationTokenSource(RefusalTimeout);
        try
        {
            await request
                .RejectAsync(status, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The client left before the refusal was written.
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // The refusal timed out waiting for the peer.
        }
        catch (Exception exception)
        {
            SessionTelemetry.RecordAcceptFault(
                SessionTransportKind.WebTransport,
                "3",
                SessionTelemetry.ConnectRefusalFaultStage,
                exception
            );
        }
    }

    /// <summary>
    /// The places this host's origin checks hold: <see cref="OriginWaitCapacity"/> at once. A check takes one when it
    /// reaches the policy, and gives it back when the policy call really ends.
    /// </summary>
    private sealed class OriginWaitPlaces
    {
        private int _taken;

        internal bool TryTake()
        {
            if (Interlocked.Increment(ref _taken) > OriginWaitCapacity)
            {
                Interlocked.Decrement(ref _taken);
                return false;
            }

            return true;
        }

        internal void Give() => Interlocked.Decrement(ref _taken);
    }

    /// <summary>
    /// Wraps the application's origin policy for one CONNECT. A policy call holds one of the host's places while it runs.
    /// A call that finds no place is refused without calling the policy, and <see cref="OverCapacity"/> says so. A call
    /// that outlasts <see cref="OriginPolicyTimeout"/> is refused (403, through the caller's fault path), and its place is
    /// given back only when the call really ends, so the number of running policy calls stays bounded.
    /// </summary>
    private sealed class OriginWaitGate(IOpenTransportOriginPolicy inner, OriginWaitPlaces places)
        : IOpenTransportOriginPolicy
    {
        // Grace above OriginListCache.LoadTimeout (5s) so a slow DB reload settles and returns the last good list
        // before the WebTransport waiter gate times out with 403.
        private static readonly TimeSpan OriginPolicyTimeout = TimeSpan.FromSeconds(6);

        /// <summary>True when this CONNECT found no place, so the policy was not called and the CONNECT is refused with 503.</summary>
        internal bool OverCapacity { get; private set; }

        public ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        )
        {
            if (!places.TryTake())
            {
                OverCapacity = true;
                return ValueTask.FromResult(false);
            }

            ValueTask<bool> call;
            try
            {
                call = inner.IsAllowedAsync(request, cancellationToken);
            }
            catch
            {
                places.Give();
                throw;
            }

            if (call.IsCompleted)
            {
                places.Give();
                return call;
            }

            var pending = call.AsTask();
            _ = pending.ContinueWith(
                static (task, state) =>
                {
                    if (task.IsFaulted)
                    {
                        _ = task.Exception;
                    }

                    ((OriginWaitPlaces)state!).Give();
                },
                places,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            return new ValueTask<bool>(pending.WaitAsync(OriginPolicyTimeout, cancellationToken));
        }
    }

    private void TrackPending(Func<Task> work)
    {
        lock (_pending)
        {
            Task task = null!;
            task = Task.Run(async () =>
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                finally
                {
                    lock (_pending)
                    {
                        _pending.Remove(task);
                    }
                }
            });
            _pending.Add(task);
        }
    }

    // Runs when the session's transport closed and when the session is disposed; the place is released once.
    private void Forget(WebTransportServerSession session)
    {
        bool removed;
        lock (_tracked)
        {
            removed = _tracked.Remove(session);
        }

        if (removed)
        {
            ReleaseSlot();
        }
    }

    /// <summary>Reserves a session slot when under the cap and fewer than <see cref="AcceptQueueCapacity"/> started sessions are queued.</summary>
    private bool TryReserveSlotIfQueueHasRoom()
    {
        lock (_capacityLock)
        {
            if (_queuedAccepted >= AcceptQueueCapacity || _sessions >= _maxSessions)
            {
                return false;
            }

            _sessions++;
            return true;
        }
    }

    private void ReleaseSlot()
    {
        lock (_capacityLock)
        {
            _sessions--;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A host origin-policy predicate that throws must fail closed with 403 (OT-SES-005), report the exception through SessionTelemetry, and keep the accept loop running."
    )]
    private async ValueTask<SessionConnectResponse> JudgeConnect(
        SessionConnectRequest connect,
        CancellationToken cancellationToken
    )
    {
        var gate = _options.OriginPolicy is { } policy
            ? new OriginWaitGate(policy, _originPlaces)
            : null;
        try
        {
            var response = await SessionConnect
                .AcceptAsync(
                    connect,
                    _mount,
                    _allowedOrigins,
                    gate,
                    TakingSessions,
                    cancellationToken
                )
                .ConfigureAwait(false);
            // OriginWaitCapacity origin checks already wait: the policy was not called, and the CONNECT is 503, not 403.
            return gate is { OverCapacity: true }
                ? new SessionConnectResponse(503, null)
                : response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping while the origin check waits: refuse with 503, as a stopping host does.
            return new SessionConnectResponse(503, null);
        }
        catch (Exception exception)
        {
            SessionTelemetry.RecordAcceptFault(
                SessionTransportKind.WebTransport,
                "3",
                SessionTelemetry.OriginPolicyFaultStage,
                exception
            );
            return new SessionConnectResponse(403, null);
        }
    }

    private static bool HasAuthorization(IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        foreach (var header in headers)
        {
            if (string.Equals(header.Key, "authorization", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>One accepted server session. Dispose closes the transport, then the <see cref="SessionServer"/>.</summary>
public sealed class WebTransportServerSession : IAsyncDisposable
{
    private readonly WebTransportDuplex _transport;
    private readonly Action<WebTransportServerSession> _forget;
    private readonly IAsyncDisposable? _scope;
    private int _disposed;

    internal WebTransportServerSession(
        SessionServer server,
        WebTransportDuplex transport,
        Action<WebTransportServerSession> forget,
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

    /// <summary>The WebTransport session.</summary>
    public WebTransportSession Session => _transport.Session;

    internal int BufferedBytes => _transport.BufferedBytes;

    /// <summary>Tests observe that a started frame armed its 30 s deadline. Production leaves it null.</summary>
    internal Action? FrameDeadlineArmed
    {
        get => _transport.FrameDeadlineArmed;
        set => _transport.FrameDeadlineArmed = value;
    }

    /// <summary>Tests hold the reset watches of later streams until this completes. Production leaves it null.</summary>
    internal Task? ResetWatchHeld
    {
        get => _transport.ResetWatchHeld;
        set => _transport.ResetWatchHeld = value;
    }

    /// <summary>Tests observe the host as this session's transport is about to be disposed. Production leaves it null.</summary>
    internal Action? BeforeTransportDispose { get; set; }

    /// <summary>Closes the WebTransport session, then disposes the <see cref="SessionServer"/>.</summary>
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
            if (_scope is not null)
            {
                await Server.DisposeAfterScopeRefreshAsync(_scope).ConfigureAwait(false);
            }
        }
    }
}
