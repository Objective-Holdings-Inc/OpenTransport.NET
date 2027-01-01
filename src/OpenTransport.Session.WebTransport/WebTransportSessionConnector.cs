// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;

namespace OpenTransport.Session.WebTransport;

/// <summary>Connects a <see cref="SessionClient"/> over <see cref="WebTransportSession.ConnectAsync"/>.</summary>
public static class WebTransportSessionConnector
{
    /// <summary>HTTP/3 <c>H3_SETTINGS_ERROR</c> (RFC 9114 §8.1).</summary>
    internal const long Http3SettingsErrorCode = 0x109;

    /// <summary>Maximum total pre-session connect attempts when the peer aborts with <see cref="Http3SettingsErrorCode"/>.</summary>
    internal const int MaxSettingsErrorConnectAttempts = 3;

    internal static readonly TimeSpan FirstSettingsErrorRetryDelay = TimeSpan.FromMilliseconds(25);
    internal static readonly TimeSpan SecondSettingsErrorRetryDelay = TimeSpan.FromMilliseconds(75);

    /// <summary>
    /// Connects. The credential is not put on the URL or in a header; <paramref name="tokens"/> supplies it to
    /// <see cref="SessionClient"/> for the <c>AUTHENTICATE</c> frame. The transport clock is the clock on
    /// <paramref name="transportOptions"/>, not <see cref="SessionClientOptions.TimeProvider"/>.
    /// </summary>
    /// <remarks>
    /// If the peer aborts the initial HTTP/3 <c>CONNECT</c> stream with <c>H3_SETTINGS_ERROR</c> (<c>0x109</c>)
    /// before the WebTransport session is established, <c>ConnectAsync</c> closes the failed connection and retries
    /// up to 2 times (at most 3 connections total, with 25 ms and 75 ms backoff on
    /// <see cref="WebTransportClientOptions.TimeProvider"/>). Each attempt opens a new QUIC connection, may invoke
    /// <see cref="WebTransportClientOptions.RemoteCertificateValidationCallback"/> (up to 3 times total), and
    /// resends the <c>CONNECT</c> request with the caller's custom headers. Non-<c>H3_SETTINGS_ERROR</c> failures,
    /// cancellations, and failures after session establishment are never retried.
    /// </remarks>
    /// <param name="uri">The absolute https URL of the mount. No query, fragment, or user info.</param>
    /// <param name="transportOptions">
    /// The WebTransport options. The certificate-hash, client-certificate, and header collections are copied without
    /// cloning certificate instances or hash arrays; callers must keep client certificates undisposed and hash array
    /// contents unchanged until <c>ConnectAsync</c> completes.
    /// </param>
    /// <param name="sessionOptions">
    /// The session client options. <see cref="SessionClientOptions.IdleTimeout"/> and
    /// <see cref="SessionClientOptions.KeepAliveInterval"/> replace the transport values before the connection opens
    /// (OT-SES-021). A value outside those bounds throws here.
    /// </param>
    /// <param name="tokens">
    /// The access-token provider, or <see langword="null"/> for an anonymous session (OT-SES-226). A provider that
    /// returns <see langword="null"/> for <c>AUTHENTICATE</c> asks for an anonymous session too; an empty string fails
    /// the handshake (OT-SES-228).
    /// </param>
    /// <param name="offeredProtocols">The protocol tokens, in preference order.</param>
    /// <param name="cancellationToken">Cancels the connect.</param>
    /// <returns>The client session. The caller disposes it.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The handshake timeout, idle timeout or keep-alive interval is outside its specification bounds (OT-SES-228, OT-SES-021).</exception>
    /// <exception cref="HandshakeFailedException">The handshake budget expired while opening the control stream (OT-SES-228).</exception>
    /// <exception cref="InvalidOperationException">The URL, an authorization header, or the answered protocol is refused.</exception>
    public static async ValueTask<WebTransportClientSession> ConnectAsync(
        Uri uri,
        WebTransportClientOptions transportOptions,
        SessionClientOptions sessionOptions,
        AccessTokenProvider? tokens,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(transportOptions);
        ArgumentNullException.ThrowIfNull(sessionOptions);
        ArgumentNullException.ThrowIfNull(offeredProtocols);
        sessionOptions.Validate();
        RefuseTarget(uri, transportOptions);
        var options = CopyOptions(transportOptions, offeredProtocols, sessionOptions);
        var session = await ConnectSessionAsync(
                ct => WebTransportSession.ConnectAsync(uri, options, ct),
                options.TimeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);
        var establishedAt = sessionOptions.TimeProvider.GetTimestamp();
        return await OpenClientAfterConnectAsync(
                session,
                establishedAt,
                sessionOptions,
                tokens,
                offeredProtocols,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // After the WebTransport session is up: accept the protocol, open the control stream under the handshake budget,
    // and build the client. On handshake-timeout the close is already started; dispose is observed in the background
    // so the caller is not held past the budget waiting for QUIC shutdown (OT-SES-228).
    internal static async ValueTask<WebTransportClientSession> OpenClientAfterConnectAsync(
        WebTransportSession session,
        long establishedAt,
        SessionClientOptions sessionOptions,
        AccessTokenProvider? tokens,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken
    ) =>
        await OpenClientAfterConnectAsync(
                session,
                ct => session.OpenBidirectionalStreamAsync(ct),
                (code, ct) => session.CloseAsync((uint)code, code.ToReason(), ct),
                (connected, codec, control) =>
                    CreateClient(connected, codec, control, sessionOptions, tokens, establishedAt),
                static s => s.DisposeAsync(),
                session.Protocol,
                sessionOptions.TimeProvider,
                sessionOptions.HandshakeTimeout,
                establishedAt,
                offeredProtocols,
                cancellationToken
            )
            .ConfigureAwait(false);

    // Testable core of OpenClientAfterConnectAsync: same release rules with injectable open/close/dispose.
    internal static async ValueTask<TClient> OpenClientAfterConnectAsync<
        TSession,
        TStream,
        TClient
    >(
        TSession session,
        Func<CancellationToken, ValueTask<TStream>> openStream,
        Func<SessionCloseCode, CancellationToken, ValueTask> closeSession,
        Func<TSession, SessionCodecKind, TStream, TClient> createClient,
        Func<TSession, ValueTask> disposeSession,
        string? answeredProtocol,
        TimeProvider timeProvider,
        TimeSpan handshakeTimeout,
        long establishedAt,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken
    )
        where TStream : IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(openStream);
        ArgumentNullException.ThrowIfNull(closeSession);
        ArgumentNullException.ThrowIfNull(createClient);
        ArgumentNullException.ThrowIfNull(disposeSession);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(offeredProtocols);

        var releaseSession = true;
        Task? handshakeTimeoutClose = null;
        try
        {
            if (!SessionConnect.TryAcceptAnswer(offeredProtocols, answeredProtocol, out var codec))
            {
                await closeSession(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    "The server's protocol is not one the client offered (OT-SES-010)."
                );
            }

            try
            {
                var control = await OpenControlStreamAsync(
                        openStream,
                        (code, ct) =>
                        {
                            var closing = closeSession(code, ct).AsTask();
                            handshakeTimeoutClose = closing;
                            return new ValueTask(closing);
                        },
                        timeProvider,
                        handshakeTimeout,
                        establishedAt,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                releaseSession = false;
                return createClient(session, codec, control);
            }
            catch (HandshakeFailedException)
            {
                // OpenControlStreamAsync already started the close. Await that close then dispose in the background so
                // the caller is not held past the budget waiting for QUIC shutdown (OT-SES-228).
                releaseSession = false;
                Observe(
                    DisposeSessionAfterHandshakeTimeoutAsync(
                        handshakeTimeoutClose,
                        disposeSession,
                        session
                    )
                );
                throw;
            }
        }
        finally
        {
            if (releaseSession)
            {
                releaseSession = false;
                await disposeSession(session).ConfigureAwait(false);
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The handshake already failed handshake-timeout: a close or dispose fault must not replace it, and this task is only observed."
    )]
    private static async Task DisposeSessionAfterHandshakeTimeoutAsync<TSession>(
        Task? closing,
        Func<TSession, ValueTask> disposeSession,
        TSession session
    )
    {
        if (closing is not null)
        {
            try
            {
                await closing.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed with the close; dispose still releases native handles.
            }
        }

        try
        {
            await disposeSession(session).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Observed; the caller already has HandshakeFailedException(handshake-timeout).
        }
    }

    internal static async ValueTask<TStream> OpenControlStreamAsync<TStream>(
        Func<CancellationToken, ValueTask<TStream>> openStream,
        Func<SessionCloseCode, CancellationToken, ValueTask> closeSession,
        TimeProvider timeProvider,
        TimeSpan handshakeTimeout,
        long establishedAt,
        CancellationToken cancellationToken
    )
        where TStream : IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(openStream);
        ArgumentNullException.ThrowIfNull(closeSession);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var remaining = handshakeTimeout - timeProvider.GetElapsedTime(establishedAt);
        if (remaining <= TimeSpan.Zero)
        {
            // No SessionClient exists yet and OT-SES-228 forbids waiting for the close to be taken.
            Observe(
                closeSession(SessionCloseCode.HandshakeTimeout, CancellationToken.None).AsTask()
            );
            throw new HandshakeFailedException(SessionCloseCode.HandshakeTimeout);
        }

        CancellationTokenSource? budgetCts = null;
        CancellationTokenSource? linked = null;
        try
        {
            budgetCts = new CancellationTokenSource(remaining, timeProvider);
            linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                budgetCts.Token
            );
            var opening = openStream(linked.Token).AsTask();
            var expired = Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            var winner = await Task.WhenAny(opening, expired).ConfigureAwait(false);
            if (ReferenceEquals(winner, opening))
            {
                try
                {
                    return await opening.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (budgetCts.IsCancellationRequested
                        && !cancellationToken.IsCancellationRequested
                    )
                {
                    Observe(
                        closeSession(SessionCloseCode.HandshakeTimeout, CancellationToken.None)
                            .AsTask()
                    );
                    throw new HandshakeFailedException(SessionCloseCode.HandshakeTimeout);
                }
            }

            var pendingLinked = linked!;
            var pendingBudget = budgetCts!;
            linked = null;
            budgetCts = null;
            ObserveLateStream(opening, pendingLinked, pendingBudget);
        }
        finally
        {
            linked?.Dispose();
            budgetCts?.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();

        // OT-SES-228: the budget expired while waiting for stream credit; close handshake-timeout
        // and fail immediately without waiting for the peer or the close to be taken.
        Observe(closeSession(SessionCloseCode.HandshakeTimeout, CancellationToken.None).AsTask());
        throw new HandshakeFailedException(SessionCloseCode.HandshakeTimeout);
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    private static void ObserveLateStream<TStream>(
        Task<TStream> opening,
        CancellationTokenSource linked,
        CancellationTokenSource budgetCts
    )
        where TStream : IAsyncDisposable =>
        _ = opening.ContinueWith(
            static (completed, state) =>
            {
                var (linkedCts, timerCts) = ((CancellationTokenSource, CancellationTokenSource))
                    state!;
                linkedCts.Dispose();
                timerCts.Dispose();
                if (completed.IsCompletedSuccessfully)
                {
                    Observe(completed.Result.DisposeAsync().AsTask());
                    return;
                }

                _ = completed.Exception;
            },
            (linked, budgetCts),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    internal static async ValueTask<TSession> ConnectSessionAsync<TSession>(
        Func<CancellationToken, ValueTask<TSession>> connectAttempt,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
        where TSession : IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(connectAttempt);
        ArgumentNullException.ThrowIfNull(timeProvider);

        for (var attempt = 1; ; attempt++)
        {
            TSession session;
            try
            {
                session = await connectAttempt(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
                when (attempt < MaxSettingsErrorConnectAttempts
                    && !cancellationToken.IsCancellationRequested
                    && IsHttp3SettingsError(ex)
                )
            {
                var delay =
                    attempt == 1 ? FirstSettingsErrorRetryDelay : SecondSettingsErrorRetryDelay;
                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return session;
        }
    }

    internal static bool IsHttp3SettingsError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (
                current is QuicException
                {
                    QuicError: QuicError.StreamAborted,
                    ApplicationErrorCode: Http3SettingsErrorCode,
                }
            )
            {
                return true;
            }
        }

        return false;
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebTransportClientSession.DisposeAsync disposes the duplex and the session client."
    )]
    private static WebTransportClientSession CreateClient(
        WebTransportSession session,
        SessionCodecKind codec,
        WebTransportStream control,
        SessionClientOptions sessionOptions,
        AccessTokenProvider? tokens,
        long establishedAt
    )
    {
        var duplex = WebTransportDuplex.ForClient(
            session,
            codec,
            control,
            sessionOptions.TimeProvider
        );
        var client = new SessionClient(duplex, sessionOptions, tokens, establishedAt);
        return new WebTransportClientSession(client, duplex);
    }

    private static void RefuseTarget(Uri uri, WebTransportClientOptions transportOptions)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException("The session URL must be an absolute https URL.");
        }

        SessionBaseAddress.RefuseIPv6ZoneIdentifier(uri, "The session URL");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The session URL must be an absolute https URL.");
        }

        SessionBaseAddress.RefuseUnconnectableHost(uri, "The session URL");

        if (uri.Query.Length > 0)
        {
            throw new InvalidOperationException(
                "The session URL must not have a query (OT-SES-005)."
            );
        }

        if (uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException(
                "The session URL must not have a fragment (OT-SES-005)."
            );
        }

        if (uri.UserInfo.Length > 0)
        {
            throw new InvalidOperationException("The session URL must not carry user info.");
        }

        foreach (var header in transportOptions.Headers)
        {
            if (string.Equals(header.Key, "authorization", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The credential is not an Authorization header (OT-SES-013)."
                );
            }
        }
    }

    internal static WebTransportClientOptions CopyOptions(
        WebTransportClientOptions source,
        IReadOnlyList<string> offered,
        SessionClientOptions sessionOptions
    )
    {
        if (source.Protocols.Count > 0 && !SameSequence(source.Protocols, offered))
        {
            throw new InvalidOperationException(
                "Protocols on the transport options must equal the offered list."
            );
        }

        var copy = new WebTransportClientOptions
        {
            RemoteCertificateValidationCallback = source.RemoteCertificateValidationCallback,
            IdleTimeout = sessionOptions.IdleTimeout,
            KeepAliveInterval = sessionOptions.KeepAliveInterval,
            ReceivedDatagramQueueCapacity = source.ReceivedDatagramQueueCapacity,
            ReceivedDatagramQueueMaxBytes = source.ReceivedDatagramQueueMaxBytes,
            MaxIncomingStreams = source.MaxIncomingStreams,
            MaxPendingIncomingStreams = source.MaxPendingIncomingStreams,
            MaxStreamsPerSession = source.MaxStreamsPerSession,
            MaxConnectionMemory = source.MaxConnectionMemory,
            SettingsTimeout = source.SettingsTimeout,
            StreamPrefaceTimeout = source.StreamPrefaceTimeout,
            BufferedStreamTimeout = source.BufferedStreamTimeout,
            CapsuleReadTimeout = source.CapsuleReadTimeout,
            Drafts = source.Drafts,
            ConnectionReceiveWindow = source.ConnectionReceiveWindow,
            StreamReceiveWindow = source.StreamReceiveWindow,
            TimeProvider = source.TimeProvider,
        };
        foreach (var hash in source.ServerCertificateHashes)
        {
            copy.ServerCertificateHashes.Add(hash);
        }

        copy.ClientCertificates.AddRange(source.ClientCertificates);

        foreach (var header in source.Headers)
        {
            copy.Headers.Add(header);
        }

        if (source.Protocols.Count == 0)
        {
            foreach (var protocol in offered)
            {
                copy.Protocols.Add(protocol);
            }
        }
        else
        {
            foreach (var protocol in source.Protocols)
            {
                copy.Protocols.Add(protocol);
            }
        }

        return copy;
    }

    private static bool SameSequence(IList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>One connected client session. Dispose closes the transport, then the <see cref="SessionClient"/>.</summary>
public sealed class WebTransportClientSession : IAsyncDisposable
{
    private readonly WebTransportDuplex _transport;
    private int _disposed;

    internal WebTransportClientSession(SessionClient client, WebTransportDuplex transport)
    {
        Client = client;
        _transport = transport;
    }

    /// <summary>The session protocol.</summary>
    public SessionClient Client { get; }

    /// <summary>The abstract duplex session.</summary>
    public IDuplexSession Transport => _transport;

    /// <summary>The WebTransport session.</summary>
    public WebTransportSession Session => _transport.Session;

    /// <summary>Closes the WebTransport session, then disposes the <see cref="SessionClient"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Client.HandshakeCloseEnded.ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        await Client.DisposeAsync().ConfigureAwait(false);
    }
}
