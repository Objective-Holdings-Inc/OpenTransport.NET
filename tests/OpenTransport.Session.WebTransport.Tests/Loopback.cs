// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>One loopback listener and the session host on it. The transport clock stays <see cref="TimeProvider.System"/>.</summary>
internal sealed class Loopback : IAsyncDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly WebTransportListenerOptions _listenerOptions;
    private readonly WebTransportListener _listener;
    private readonly WebTransportSessionHost _host;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _keepAliveInterval;
    private readonly string _catalogVersion;
    private readonly byte[] _hash;
    private Task<WebTransportServerSession>? _pending;
    private int _disposed;

    private Loopback(
        X509Certificate2 certificate,
        WebTransportListenerOptions listenerOptions,
        WebTransportListener listener,
        WebTransportSessionHost host,
        ManualTimeProvider time,
        NamedTokens tokens,
        TimeSpan idleTimeout,
        TimeSpan keepAliveInterval,
        string catalogVersion
    )
    {
        _certificate = certificate;
        _listenerOptions = listenerOptions;
        _listener = listener;
        _host = host;
        Time = time;
        Tokens = tokens;
        _idleTimeout = idleTimeout;
        _keepAliveInterval = keepAliveInterval;
        _catalogVersion = catalogVersion;
        _hash = SHA256.HashData(certificate.RawData);
    }

    internal ManualTimeProvider Time { get; }

    internal NamedTokens Tokens { get; }

    internal WebTransportSessionHost Host => _host;

    /// <summary>The listener. Disposing it ends connections with no session close code.</summary>
    internal WebTransportListener Listener => _listener;

    /// <summary>The idle timeout copied onto the listener (OT-SES-021).</summary>
    internal TimeSpan IdleTimeout => _listenerOptions.IdleTimeout;

    /// <summary>The keep-alive interval copied onto the listener (OT-SES-021).</summary>
    internal TimeSpan KeepAliveInterval => _listenerOptions.KeepAliveInterval;

    /// <summary>Sessions the host still references.</summary>
    internal int TrackedSessions => _host.TrackedSessions;

    internal int ActiveSessions => _host.ActiveSessions;

    internal int QueuedSessions => _host.QueuedSessions;

    internal int CountBySubject(string subject, string issuer) =>
        _host.CountBySubject(subject, issuer);

    internal ValueTask DisposeHostAsync() => _host.DisposeAsync();

    internal ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    ) => _host.RevokeBySubjectAsync(subject, issuer, cancellationToken);

    /// <summary>Every session the host accepts. This is the host's one reader.</summary>
    internal IAsyncEnumerable<WebTransportServerSession> AcceptAll() => _host.AcceptAsync();

    internal static async Task<Loopback> StartAsync(
        IOperationHandler? handler = null,
        bool takingSessions = true,
        TimeSpan? idleTimeout = null,
        TimeSpan? keepAliveInterval = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        bool allowAnonymous = false,
        int maxSessions = 64,
        int sessionBufferBytes = SessionLimits.SessionBufferedBytes,
        Action<WebTransportListenerOptions>? tuneListener = null,
        Func<SessionHandlerScope>? scopeFactory = null,
        ICredentialValidator? validator = null,
        Task? holdAuthentication = null,
        IOpenTransportAuthorizer? authorizer = null,
        IOpenTransportRateLimiter? rateLimiter = null,
        TimeProvider? serverTimeProvider = null,
        IOperationCatalog? catalog = null,
        int fileMessageLimitBytes = SessionLimits.FileMessageLimitBytes,
        Action<CallContext, Exception, ExceptionMappingOutcome>? onExceptionMapped = null,
        Action<SessionPrincipal>? onCredentialRefreshed = null
    )
    {
        var certificate = LoopbackCertificate.Create();
        try
        {
            var effectiveCatalog = catalog ?? new DeskCatalog();
            var time = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var idle = idleTimeout ?? TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds);
            var keepAlive =
                keepAliveInterval ?? TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds);
            var listenerOptions = new WebTransportListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ServerCertificate = certificate,
            };
            tuneListener?.Invoke(listenerOptions);
            var sessionOptions = new SessionOptions
            {
                TimeProvider = serverTimeProvider ?? time,
                IdleTimeout = idle,
                KeepAliveInterval = keepAlive,
                AllowAnonymous = allowAnonymous,
                SessionBufferBytes = sessionBufferBytes,
                HoldAuthentication = holdAuthentication,
                Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance,
                RateLimiter = rateLimiter,
                FileMessageLimitBytes = fileMessageLimitBytes,
                OnExceptionMapped = onExceptionMapped,
                OnCredentialRefreshed = onCredentialRefreshed,
            };
            var host = await (
                scopeFactory is null
                    ? WebTransportSessionHost.ListenAsync(
                        listenerOptions,
                        "desk",
                        ["https://app.example"],
                        sessionOptions,
                        validator ?? new FixtureValidator(),
                        effectiveCatalog,
                        maxSessions,
                        handler ?? new ItemHandler(),
                        recordHubs
                    )
                    : WebTransportSessionHost.ListenAsync(
                        listenerOptions,
                        "desk",
                        ["https://app.example"],
                        sessionOptions,
                        validator ?? new FixtureValidator(),
                        effectiveCatalog,
                        maxSessions,
                        scopeFactory,
                        CancellationToken.None
                    )
            )
                .Bound()
                .ConfigureAwait(false);
            host.TakingSessions = takingSessions;
            return new Loopback(
                certificate,
                listenerOptions,
                host.Listener,
                host,
                time,
                new NamedTokens("member"),
                idle,
                keepAlive,
                effectiveCatalog.Version
            );
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    internal async Task<Connected> OpenAsync(Action<WebTransportClientOptions>? tune = null)
    {
        var pending = AcceptServerAsync();
        var client = await ConnectClientAsync(tune).Bound().ConfigureAwait(false);
        WebTransportServerSession server;
        try
        {
            server = await pending.Bound().ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
            throw;
        }

        try
        {
            using var handshake = new CancellationTokenSource(TestBounds.Limit);
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
            await server.DisposeAsync().Bound().ConfigureAwait(false);
            throw;
        }

        return new Connected(client, server);
    }

    internal Task<WebTransportServerSession> AcceptServerAsync()
    {
        _pending = AcceptCoreAsync();
        return _pending;
    }

    internal async Task<WebTransportClientSession> ConnectClientAsync(
        Action<WebTransportClientOptions>? tune = null,
        bool anonymous = false,
        AccessTokenProvider? tokens = null
    )
    {
        var transport = TransportOptions();
        tune?.Invoke(transport);
        transport.Headers.Add(new KeyValuePair<string, string>("origin", "https://app.example"));
        return await WebTransportSessionConnector
            .ConnectAsync(
                Target("/desk"),
                transport,
                ClientOptions(),
                anonymous ? null : tokens ?? Tokens.Provide,
                [ProtocolTokens.MessagePack]
            )
            .Bound()
            .ConfigureAwait(false);
    }

    internal async Task<int> StatusOfAsync(
        string pathAndQuery,
        bool offerProtocol = true,
        params KeyValuePair<string, string>[] headers
    )
    {
        var transport = TransportOptions();
        foreach (var header in headers)
        {
            transport.Headers.Add(header);
        }

        if (offerProtocol)
        {
            transport.Protocols.Add(ProtocolTokens.MessagePack);
        }

        try
        {
            var session = await WebTransportSession
                .ConnectAsync(Target(pathAndQuery), transport)
                .Bound()
                .ConfigureAwait(false);
            await session.DisposeAsync().Bound().ConfigureAwait(false);
            throw new InvalidOperationException($"CONNECT {pathAndQuery} was accepted.");
        }
        catch (WebTransportException ex)
        {
            return ex.StatusCode
                ?? throw new InvalidOperationException(
                    $"CONNECT {pathAndQuery} failed without a status: {ex.Message}",
                    ex
                );
        }
    }

    internal WebTransportClientOptions TransportOptions()
    {
        var transport = new WebTransportClientOptions();
        transport.ServerCertificateHashes.Add(_hash);
        return transport;
    }

    internal SessionClientOptions ClientOptions() =>
        new()
        {
            TimeProvider = Time,
            CatalogVersion = _catalogVersion,
            EnableAutoRefresh = false,
            IdleTimeout = _idleTimeout,
            KeepAliveInterval = _keepAliveInterval,
        };

    internal Uri Target(string pathAndQuery) =>
        new($"https://127.0.0.1:{_listener.LocalEndPoint.Port}{pathAndQuery}");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
        if (_pending is not null)
        {
            try
            {
                var session = await _pending.Within("accepted session").ConfigureAwait(false);
                await session
                    .DisposeAsync()
                    .Within("accepted session dispose")
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The accept ended because the host stopped.
            }
            catch (InvalidOperationException)
            {
                // The host stopped before a session was accepted.
            }
            catch (WebTransportException)
            {
                // The listener closed while a connect was in flight.
            }
            catch (TimeoutException)
            {
                // A timed-out accept is joined here so dispose does not leave the task.
            }
            catch (System.IO.IOException)
            {
                // The connection ended while dispose joined the accept.
            }
        }

        await _listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        _certificate.Dispose();
    }

    private async Task<WebTransportServerSession> AcceptCoreAsync()
    {
        await foreach (var session in _host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }
}

internal sealed class NamedTokens
{
    internal NamedTokens(string next) => Next = next;

    internal string Next { get; set; }

    internal ValueTask<string?> Provide(bool forceRefresh, CancellationToken cancellationToken)
    {
        _ = forceRefresh;
        _ = cancellationToken;
        return new ValueTask<string?>(Next);
    }
}

internal sealed class Connected : IAsyncDisposable
{
    private int _disposed;

    internal Connected(WebTransportClientSession client, WebTransportServerSession server)
    {
        Client = client;
        Server = server;
    }

    internal WebTransportClientSession Client { get; }

    internal WebTransportServerSession Server { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
        await Server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
    }
}
