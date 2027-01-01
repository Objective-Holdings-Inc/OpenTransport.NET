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
    /// <exception cref="ArgumentOutOfRangeException">The idle timeout or keep-alive interval is outside OT-SES-021.</exception>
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
        var releaseSession = true;
        try
        {
            return await OpenClientAsync(
                    session,
                    sessionOptions,
                    tokens,
                    offeredProtocols,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            if (releaseSession)
            {
                releaseSession = false;
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        async ValueTask<WebTransportClientSession> OpenClientAsync(
            WebTransportSession connected,
            SessionClientOptions clientOptions,
            AccessTokenProvider? tokenProvider,
            IReadOnlyList<string> offered,
            CancellationToken cancel
        )
        {
            if (!SessionConnect.TryAcceptAnswer(offered, connected.Protocol, out var codec))
            {
                await connected
                    .CloseAsync(
                        (uint)SessionCloseCode.ProtocolViolation,
                        SessionCloseCode.ProtocolViolation.ToReason(),
                        cancel
                    )
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    "The server's protocol is not one the client offered (OT-SES-010)."
                );
            }

            var control = await connected
                .OpenBidirectionalStreamAsync(cancel)
                .ConfigureAwait(false);
            releaseSession = false;
            return CreateClient(connected, codec, control, clientOptions, tokenProvider);
        }
    }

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
        AccessTokenProvider? tokens
    )
    {
        var duplex = WebTransportDuplex.ForClient(
            session,
            codec,
            control,
            sessionOptions.TimeProvider
        );
        var client = new SessionClient(duplex, sessionOptions, tokens);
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
