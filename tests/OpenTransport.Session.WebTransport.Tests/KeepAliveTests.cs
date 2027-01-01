// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-021, OT-SES-242. The scenario checks are option validation: the listener and the client take the session
/// bounds, and a value outside them is refused before a socket is bound. A real idle wait then proves the QUIC
/// keep-alive. Loopback cannot drop packets without a CONNECTION_CLOSE, so a silent peer is not simulated. The
/// going-away test ends the listener, which closes the connection with no session capsule.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class KeepAliveTests
{
    /// <summary>
    /// How long a quiet session must stay open. The idle floor is 30 seconds, so this is past that floor and at most
    /// 70 seconds of real time.
    /// </summary>
    private const int KeepAlivePastIdleSeconds = 40;

    private const int SurvivalTimeoutMilliseconds = 70_000;

    [Test]
    public async Task OtSes021_ListenerAndClientTakeTheSessionBounds()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        Expect.That(
            loop.IdleTimeout == TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds),
            $"listener idle {loop.IdleTimeout}"
        );
        Expect.That(
            loop.KeepAliveInterval == TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds),
            $"listener keep-alive {loop.KeepAliveInterval}"
        );

        // These transport values are refused by the QUIC library. The connect succeeds only when the session options
        // replace them before the connection opens.
        await using var connected = await loop.OpenAsync(transport =>
            {
                transport.IdleTimeout = TimeSpan.FromTicks(-2);
                transport.KeepAliveInterval = TimeSpan.FromTicks(-2);
            })
            .ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        Expect.That(connected.Server.Server.IsReady, "server is not ready");
    }

    [Test]
    public async Task OtSes021_IdleBelowTheFloorIsRefusedBeforeBind()
    {
        var listenerOptions = LibraryDefaults();
        await RefuseListenAsync(
                listenerOptions,
                new SessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(29_999) }
            )
            .ConfigureAwait(false);
        Expect.That(
            listenerOptions.IdleTimeout == TimeSpan.Zero,
            "a refused idle timeout was copied"
        );
        Expect.That(
            listenerOptions.KeepAliveInterval == Timeout.InfiniteTimeSpan,
            "a refused idle timeout changed the keep-alive"
        );
        await RefuseClientAsync(
                new SessionClientOptions
                {
                    CatalogVersion = "2.1",
                    EnableAutoRefresh = false,
                    IdleTimeout = TimeSpan.FromMilliseconds(29_999),
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes021_KeepAliveAboveTheMaximumIsRefusedBeforeBind()
    {
        var listenerOptions = LibraryDefaults();
        await RefuseListenAsync(
                listenerOptions,
                new SessionOptions { KeepAliveInterval = TimeSpan.FromMilliseconds(10_001) }
            )
            .ConfigureAwait(false);
        Expect.That(
            listenerOptions.KeepAliveInterval == Timeout.InfiniteTimeSpan,
            "a refused keep-alive was copied"
        );
        Expect.That(
            listenerOptions.IdleTimeout == TimeSpan.Zero,
            "a refused keep-alive changed the idle timeout"
        );
        await RefuseClientAsync(
                new SessionClientOptions
                {
                    CatalogVersion = "2.1",
                    EnableAutoRefresh = false,
                    KeepAliveInterval = TimeSpan.FromMilliseconds(10_001),
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    [Timeout(SurvivalTimeoutMilliseconds)]
    public async Task OtSes021_IdleSessionSurvivesPastTheQuicIdleTimeout(
        CancellationToken cancellationToken
    )
    {
        var idle = TimeSpan.FromSeconds(SessionLimits.IdleTimeoutFloorSeconds);
        var keepAlive = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMinimumSeconds);
        await using var loop = await Loopback
            .StartAsync(idleTimeout: idle, keepAliveInterval: keepAlive)
            .ConfigureAwait(false);
        Expect.That(loop.IdleTimeout == idle, $"listener idle {loop.IdleTimeout}");
        Expect.That(
            loop.KeepAliveInterval == keepAlive,
            $"listener keep-alive {loop.KeepAliveInterval}"
        );
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var started = TimeProvider.System.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(KeepAlivePastIdleSeconds), cancellationToken)
            .ConfigureAwait(false);
        var elapsed = TimeProvider.System.GetElapsedTime(started);
        Console.WriteLine(
            $"OT-SES-021 idle survival waited {elapsed.TotalSeconds:0.000} s "
                + $"(keep-alive {keepAlive}, idle {idle})."
        );

        Expect.That(
            connected.Client.Client.CloseCode is null,
            "client closed during the idle wait"
        );
        Expect.That(
            connected.Server.Server.CloseCode is null,
            "server closed during the idle wait"
        );
        Expect.That(connected.Server.Server.IsReady, "server left ready during the idle wait");

        // The keep-alive is QUIC traffic. It must not fill the REFRESH window, so one refresh still succeeds.
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(cancellationToken)
            .Within("refresh while keep-alive is active")
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        Expect.That(connected.Client.Client.CloseCode is null, "the refresh closed the client");
        Expect.That(connected.Server.Server.CloseCode is null, "the refresh closed the server");
    }

    [Test]
    public async Task OtSes242_TransportEndWithNoSessionCodeIsGoingAway()
    {
        // A loopback peer cannot be made silent: dropping its packets still ends in CONNECTION_CLOSE. This disposes
        // the listener, which closes the connection with H3_NO_ERROR and no session capsule (OT-SES-242).
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            await loop.Listener.DisposeAsync().Within("listener end").ConfigureAwait(false);
            await WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
                .ConfigureAwait(false);
            await WaitForClose(connected.Client.Transport, SessionCloseCode.GoingAway, "client")
                .ConfigureAwait(false);
        }
        finally
        {
            await connected.DisposeAsync().Within("connected dispose").ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes021_DisposeStopsWhileKeepAliveIsActive()
    {
        await using var loop = await Loopback
            .StartAsync(
                keepAliveInterval: TimeSpan.FromSeconds(
                    SessionLimits.KeepAliveIntervalMinimumSeconds
                )
            )
            .ConfigureAwait(false);
        var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            Expect.That(loop.TrackedSessions == 1, $"tracked {loop.TrackedSessions}");
        }
        finally
        {
            await connected.DisposeAsync().Within("session dispose").ConfigureAwait(false);
        }

        Expect.That(loop.TrackedSessions == 0, $"tracked after dispose {loop.TrackedSessions}");
    }

    private static WebTransportListenerOptions LibraryDefaults() =>
        new()
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            IdleTimeout = TimeSpan.Zero,
            KeepAliveInterval = Timeout.InfiniteTimeSpan,
        };

    private static async Task RefuseListenAsync(
        WebTransportListenerOptions listenerOptions,
        SessionOptions options
    )
    {
        WebTransportSessionHost? host = null;
        try
        {
            host = await WebTransportSessionHost
                .ListenAsync(
                    listenerOptions,
                    "desk",
                    ["https://app.example"],
                    options,
                    new FixtureValidator(),
                    new DeskCatalog(),
                    maxSessions: 64
                )
                .Within("refused listen")
                .ConfigureAwait(false);
            Expect.That(false, "the host listened");
        }
        catch (ArgumentOutOfRangeException)
        {
            // Option validation, before the socket is bound.
        }
        finally
        {
            if (host is not null)
            {
                await host.Listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
                await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            }
        }
    }

    private static async Task RefuseClientAsync(SessionClientOptions options)
    {
        WebTransportClientSession? client = null;
        try
        {
            client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri("https://127.0.0.1/desk"),
                    new WebTransportClientOptions(),
                    options,
                    static (_, _) => new ValueTask<string?>("member"),
                    [ProtocolTokens.MessagePack]
                )
                .Within("refused connect")
                .ConfigureAwait(false);
            Expect.That(false, "the client connected");
        }
        catch (ArgumentOutOfRangeException)
        {
            // Option validation, before the connection opens.
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            }
        }
    }

    private static async Task WaitForClose(
        IDuplexSession transport,
        SessionCloseCode code,
        string who
    )
    {
        await transport.WhenClosed.Within($"{who} close").ConfigureAwait(false);
        Expect.That(
            transport.CloseCode == code,
            $"{who} close {transport.CloseCode?.ToReason() ?? "null"}"
        );
    }
}
