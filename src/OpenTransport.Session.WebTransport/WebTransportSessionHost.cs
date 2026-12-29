// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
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
public sealed class WebTransportSessionHost : IAsyncDisposable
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
    private readonly CancellationTokenSource _run = new();
    private readonly Channel<WebTransportServerSession> _accepted;
    private readonly List<WebTransportServerSession> _tracked = [];
    private readonly HeldSessions _held = new();
    private readonly Task _loop;
    private readonly int _maxSessions;
    private volatile bool _takingSessions = true;
    private int _sessions;
    private int _disposed;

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
        >? asyncScopeFactory = null
    )
    {
        _listener = listener;
        _maxSessions = maxSessions;
        _mount = mount;
        _allowedOrigins = allowedOrigins;
        _options = options;
        _validator = validator;
        _catalog = catalog;
        _handler = handler;
        _recordHubs = recordHubs;
        _scopeFactory = scopeFactory;
        _asyncScopeFactory = asyncScopeFactory;
        _accepted = Channel.CreateBounded<WebTransportServerSession>(
            new BoundedChannelOptions(AcceptQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        _loop = Task.Run(() => ServeAsync(_run.Token));
    }

    /// <summary>
    /// Accepted sessions waiting for the caller. A further CONNECT is refused with 503 (OT-SES-005)
    /// instead of waiting on this queue.
    /// </summary>
    internal const int AcceptQueueCapacity = 16;

    /// <summary>The listener this host accepts from. Disposing the host does not dispose it.</summary>
    public WebTransportListener Listener => _listener;

    /// <summary>Whether another session is accepted. False answers 503 (OT-SES-005).</summary>
    public bool TakingSessions
    {
        get => _takingSessions;
        set => _takingSessions = value;
    }

    /// <summary>Places taken under the session cap: sessions accepted and not yet closed.</summary>
    internal int ActiveSessions => Volatile.Read(ref _sessions);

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
            return Start(
                listener,
                mount,
                allowedOrigins,
                options,
                validator,
                catalog,
                maxSessions,
                handler,
                recordHubs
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
    /// <param name="scopeFactory">Creates the handler, record hubs and owner of one session. Disposed when the session ends.</param>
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
            return Start(
                listener,
                mount,
                allowedOrigins,
                options,
                validator,
                catalog,
                maxSessions,
                scopeFactory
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
    /// <param name="scopeFactory">Creates the handler, record hubs and owner of one session. Disposed when the session ends.</param>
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
    /// not logged by this host either.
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
            return Start(
                listener,
                mount,
                allowedOrigins,
                options,
                validator,
                catalog,
                maxSessions,
                scopeFactory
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
    /// not logged by this host either.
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
            while (_accepted.Reader.TryRead(out var session))
            {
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

    /// <summary>Stops accepting and disposes sessions the caller has not disposed. The listener stays open.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _run.CancelAsync().ConfigureAwait(false);
        _accepted.Writer.TryComplete();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The accept loop ends with dispose.
        }

        WebTransportServerSession[] tracked;
        lock (_tracked)
        {
            tracked = [.. _tracked];
        }

        foreach (var session in tracked)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _run.Dispose();
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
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

                await AnswerAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _accepted.Writer.TryComplete();
        }
    }

    private async Task AnswerAsync(
        WebTransportSessionRequest request,
        CancellationToken cancellationToken
    )
    {
        var connect = new SessionConnectRequest(
            SessionTransportKind.WebTransport,
            request.Path,
            request.Protocols,
            request.Origin,
            HasAuthorization(request.Headers)
        );
        var response = SessionConnect.Accept(connect, _mount, _allowedOrigins, TakingSessions);
        if (!response.Accepted || response.Protocol is null || response.Codec is not { } codec)
        {
            try
            {
                await request
                    .RejectAsync(response.Status, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebTransportException)
            {
                // The client left before the refusal was written.
            }

            return;
        }

        // OT-SES-005: past the cap, or with the accept queue full, the CONNECT is 503 and no session is built.
        // The place is taken with a compare-and-swap before the accept, and released once, when the session's
        // transport closed or when it never started.
        if (_accepted.Reader.Count >= AcceptQueueCapacity || !TryReserveSlot())
        {
            try
            {
                await request
                    .RejectAsync(503, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebTransportException)
            {
                // The client left before the refusal was written.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The host is stopping.
            }

            return;
        }

        WebTransportSession session;
        try
        {
            session = await request
                .AcceptAsync(response.Protocol, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The client left while the session was accepted.
            ReleaseSlot();
            return;
        }
        catch (OperationCanceledException)
        {
            ReleaseSlot();
            throw;
        }
        catch (ArgumentException)
        {
            ReleaseSlot();
            try
            {
                await request
                    .RejectAsync(400, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebTransportException)
            {
                // The client left before the refusal was written.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The host is stopping.
            }

            return;
        }

        WebTransportServerSession wrapped;
        try
        {
            wrapped = StartServer(session, codec);
        }
        catch (ArgumentException)
        {
            // StartServer disposed the duplex, which disposed this session. The listener keeps reading.
            ReleaseSlot();
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await wrapped.DisposeAsync().ConfigureAwait(false);
            return;
        }

        if (!_accepted.Writer.TryWrite(wrapped))
        {
            await wrapped.DisposeAsync().ConfigureAwait(false);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebTransportServerSession.DisposeAsync disposes the server and the duplex. A constructor failure disposes both before the exception leaves."
    )]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A session that fails to start must release the duplex it already started. The exception still leaves this method."
    )]
    private WebTransportServerSession StartServer(
        WebTransportSession session,
        SessionCodecKind codec
    )
    {
        var duplex = WebTransportDuplex.ForServer(
            session,
            codec,
            _options.TimeProvider,
            _options.StreamResetDisposeTimeout,
            _options.SessionBufferBytes
        );
        SessionServer? server = null;
        Activity? activity = null;
        SessionHandlerScope? scope = null;
        WebTransportServerSession? wrapped = null;
        try
        {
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

    private void ReleaseSlot() => Interlocked.Decrement(ref _sessions);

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
