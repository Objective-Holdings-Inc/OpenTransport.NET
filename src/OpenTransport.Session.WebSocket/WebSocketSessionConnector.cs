// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket;

/// <summary>Connects a <see cref="SessionClient"/> over a WebSocket.</summary>
public static class WebSocketSessionConnector
{
    private static TimeProvider _silenceClock = TimeProvider.System;

    /// <summary>Clock for the 30 s silence close and the keep-alive ping (OT-SES-940). Tests replace it; production uses the system clock.</summary>
    internal static TimeProvider SilenceClock
    {
        get => _silenceClock;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _silenceClock = value;
        }
    }

    /// <summary>
    /// Connects. The credential is not put on the URL or in a header; <paramref name="tokens"/> supplies it to
    /// <see cref="SessionClient"/> for the <c>AUTHENTICATE</c> frame. The offered tokens go in
    /// <c>Sec-WebSocket-Protocol</c> (OT-SES-010).
    /// </summary>
    /// <param name="uri">The absolute <c>ws</c> or <c>wss</c> URL of <c>/{mount}-ws</c>. <c>ws</c> only for a loopback host; a remote host needs <c>wss</c>. No query, fragment, or user info.</param>
    /// <param name="sessionOptions">The session client options.</param>
    /// <param name="tokens">
    /// The access-token provider, or <see langword="null"/> for an anonymous session (OT-SES-226). A provider that
    /// returns <see langword="null"/> for <c>AUTHENTICATE</c> asks for an anonymous session too; an empty string fails
    /// the handshake (OT-SES-228).
    /// </param>
    /// <param name="offeredProtocols">The protocol tokens, in preference order.</param>
    /// <param name="cancellationToken">Cancels the connect.</param>
    /// <returns>The client session. The caller disposes it.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A session option is outside its specification range.</exception>
    /// <exception cref="InvalidOperationException">The URL or the answered protocol is refused.</exception>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "CreateClient transfers the wire to WebSocketClientSession."
    )]
    public static async ValueTask<WebSocketClientSession> ConnectAsync(
        Uri uri,
        SessionClientOptions sessionOptions,
        AccessTokenProvider? tokens,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(sessionOptions);
        ArgumentNullException.ThrowIfNull(offeredProtocols);
        sessionOptions.Validate();
        RefuseTarget(uri);
        if (offeredProtocols.Count == 0)
        {
            throw new InvalidOperationException(
                "The client must offer a protocol token (OT-SES-010)."
            );
        }

        WebSocketWire? wire = null;
        try
        {
            wire = await WebSocketWire
                .ConnectAsync(uri, offeredProtocols, cancellationToken)
                .ConfigureAwait(false);
            if (!SessionConnect.TryAcceptAnswer(offeredProtocols, wire.SubProtocol, out var codec))
            {
                await wire
                    .Socket.CloseAsync(
                        WebSocketCloseCodes.ToSocket(SessionCloseCode.ProtocolViolation),
                        SessionCloseCode.ProtocolViolation.ToReason(),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    "The server's protocol is not one the client offered (OT-SES-010)."
                );
            }

            var created = CreateClient(wire, codec, sessionOptions, tokens);
            wire = null;
            return created;
        }
        finally
        {
            if (wire is not null)
            {
                await wire.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebSocketClientSession.DisposeAsync disposes the duplex and the session client."
    )]
    private static WebSocketClientSession CreateClient(
        WebSocketWire wire,
        SessionCodecKind codec,
        SessionClientOptions sessionOptions,
        AccessTokenProvider? tokens
    )
    {
        var duplex = WebSocketDuplex.ForClient(
            wire,
            codec,
            sessionOptions.TimeProvider,
            SilenceClock
        );
        var client = new SessionClient(duplex, sessionOptions, tokens);
        return new WebSocketClientSession(client, duplex);
    }

    private static void RefuseTarget(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException(
                "The session URL must be an absolute ws or wss URL."
            );
        }

        SessionBaseAddress.RefuseIPv6ZoneIdentifier(uri, "The session URL");

        var ws = string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase);
        var wss = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
        if (!ws && !wss)
        {
            throw new InvalidOperationException(
                "The session URL must be an absolute ws or wss URL."
            );
        }

        SessionBaseAddress.RefusePlainWsOffLoopback(uri, "The session URL");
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
    }
}

/// <summary>One connected client session. Dispose closes the transport, then the <see cref="SessionClient"/>.</summary>
public sealed class WebSocketClientSession : IAsyncDisposable
{
    private readonly WebSocketDuplex _transport;
    private int _disposed;

    internal WebSocketClientSession(SessionClient client, WebSocketDuplex transport)
    {
        Client = client;
        _transport = transport;
    }

    /// <summary>The session protocol.</summary>
    public SessionClient Client { get; }

    /// <summary>The abstract duplex session.</summary>
    public IDuplexSession Transport => _transport;

    /// <summary>
    /// The WebSocket. Not public (OpenTransport.NET-archive#90): it takes one send at a time, and the session mux guards that with its
    /// write lock and charges each send to the session budget, so any send beside the mux breaks both. Tests
    /// that play a hostile peer send on it while the mux is idle.
    /// </summary>
    internal System.Net.WebSockets.WebSocket Socket => _transport.Socket;

    /// <summary>Closes the WebSocket, then disposes the <see cref="SessionClient"/>.</summary>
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
