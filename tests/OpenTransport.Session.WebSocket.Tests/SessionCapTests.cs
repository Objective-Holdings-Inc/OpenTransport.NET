// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-005. The host caps the upgraded sessions alive at once: an upgrade over the cap is answered 503
/// before a session is built, and a session frees its place exactly once when it ends.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class SessionCapTests
{
    [Test]
    public async Task OtSes005_UpgradesOverTheCapAre503AndBuildNoSession()
    {
        const int cap = 3;
        const int attempts = 12;
        await using var loop = await Loopback.StartAsync(maxSessions: cap).ConfigureAwait(false);
        var results = await Task.WhenAll(
                Enumerable
                    .Range(0, attempts)
                    .Select(_ => Rfc6455Client.TryConnectUpgradedAsync(loop.Port, "/desk-ws"))
            )
            .Bound()
            .ConfigureAwait(false);
        var built = new List<WebSocketServerSession>();
        try
        {
            var upgraded = results.Count(r => r.Status == 101);
            var refused = results.Count(r => r.Status == 503);
            Expect.That(upgraded == cap, $"{upgraded} upgrades answered 101, cap {cap}");
            Expect.That(refused == attempts - cap, $"{refused} upgrades answered 503");

            // A 101 is written before its session is built; take the built ones off the accept loop.
            for (var i = 0; i < cap; i++)
            {
                built.Add(await AcceptOneAsync(loop).ConfigureAwait(false));
            }

            Expect.That(
                loop.TrackedSessions == cap,
                $"{loop.TrackedSessions} sessions built, cap {cap}"
            );
            Expect.That(loop.ActiveSessions == cap, $"{loop.ActiveSessions} slots held");
        }
        finally
        {
            // The caller disposes every accepted session; a closed one is no longer the host's.
            foreach (var session in built)
            {
                await session.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await DisposeAllAsync(results.Select(r => r.Client)).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes005_ClosedSessionsNobodyAcceptedNeverOutnumberTheCap()
    {
        const int cap = 1;
        const int rounds = 5;
        await using var loop = await Loopback.StartAsync(maxSessions: cap).ConfigureAwait(false);
        var silent = new List<Rfc6455Client?>();
        try
        {
            for (var round = 1; round <= rounds; round++)
            {
                var armed = loop.Time.WhenTimerArmed(
                    TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                );
                var ended = loop.NextRequestEnd();
                var (client, status) = await Rfc6455Client
                    .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
                    .ConfigureAwait(false);
                silent.Add(client);
                Expect.That(status == 101, $"round {round}: the upgrade answered {status}");
                Expect.That(
                    loop.LiveSessions <= cap,
                    $"round {round}: {loop.LiveSessions} live sessions, cap {cap}"
                );
                Expect.That(
                    await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false) == 503,
                    $"round {round}: an upgrade over the cap was not refused 503"
                );

                // The client never sends HELLO, never answers the close and keeps its TCP open.
                await armed.Within("handshake deadline armed").ConfigureAwait(false);
                loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));
                var close = await client!
                    .ReceiveCloseAsync(CancellationToken.None)
                    .Within("handshake-timeout close frame")
                    .ConfigureAwait(false);
                Expect.That(
                    close.Code
                        == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.HandshakeTimeout),
                    $"round {round}: close code {close.Code}"
                );

                // Nobody drains the accept channel: the host disposes the closed session itself.
                await ended
                    .Within($"round {round}: the request of the closed session ended")
                    .ConfigureAwait(false);
                Expect.That(
                    loop.LiveSessions == 0,
                    $"round {round}: {loop.LiveSessions} live sessions"
                );
                Expect.That(
                    loop.ActiveSessions == 0,
                    $"round {round}: {loop.ActiveSessions} places held"
                );
            }
        }
        finally
        {
            await DisposeAllAsync(silent).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes005_AnAcceptedSessionHoldsItsPlaceUntilItIsDisposedEvenAfterItClosed()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var armed = loop.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
        );
        var accepted = loop.AcceptServerAsync();
        await using var silent = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        var server = await accepted.Bound().ConfigureAwait(false);
        await armed.Within("handshake deadline armed").ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.HandshakeTimeout, "server")
            .ConfigureAwait(false);

        // The application took the session, so it is the application's to dispose; until then it
        // is alive and holds its place.
        Expect.That(loop.ActiveSessions == 1, $"{loop.ActiveSessions} places held after close");
        Expect.That(
            await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false) == 503,
            "an upgrade over the cap was not refused 503 while the closed session was alive"
        );

        var ended = loop.NextRequestEnd();
        await server.DisposeAsync().Bound().ConfigureAwait(false);
        await ended.Within("the request of the disposed session ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} places held after dispose");
        await ExpectExactlyOneFreeSlotAsync(loop).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_AnAbortedConnectionNobodyAcceptedFreesItsPlace()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var ended = loop.NextRequestEnd();
        var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await raw.DisposeAsync().ConfigureAwait(false);
        await ended.Within("the request of the aborted session ended").ConfigureAwait(false);
        Expect.That(loop.LiveSessions == 0, $"{loop.LiveSessions} live sessions after abort");
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} places held after abort");
        await ExpectExactlyOneFreeSlotAsync(loop).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_ADisposedSessionFreesItsSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var first = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 1, $"{loop.ActiveSessions} slots held");
        var ended = loop.NextRequestEnd();
        await first.DisposeAsync().ConfigureAwait(false);
        await ended.Within("the request of the disposed session ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} slots held after dispose");
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(second.Server.Server.CloseCode is null, "the second session closed");
    }

    [Test]
    public async Task OtSes005_AKestrelUpgradeLimitBelowTheCapFailsTheUpgradeAndFreesThePlace()
    {
        await using var loop = await Loopback
            .StartAsync(
                maxSessions: 2,
                configure: builder =>
                    builder.WebHost.ConfigureKestrel(kestrel =>
                        kestrel.Limits.MaxConcurrentUpgradedConnections = 1
                    )
            )
            .ConfigureAwait(false);
        var accepted = loop.AcceptServerAsync();
        await using var first = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        _ = await accepted.Bound().ConfigureAwait(false);

        // The host has a place for it, Kestrel does not: the upgrade throws after the place was taken.
        var ended = loop.NextRequestEnd();
        var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
        Expect.That(status == 500, $"an upgrade over Kestrel's limit answered {status}");
        await ended.Within("the failed upgrade's request ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 1, $"{loop.ActiveSessions} places held");
        Expect.That(loop.LiveSessions == 1, $"{loop.LiveSessions} live sessions");
    }

    /// <summary>
    /// OpenTransport.NET-archive#165: with a cap above the 16 places of the accept channel and nobody accepting, the 17th session blocks
    /// writing into the full channel. When every session closes (none sends HELLO), the blocked one stops waiting
    /// and every session, queued or blocked, is disposed by the host and frees its place.
    /// </summary>
    [Test]
    public async Task OtSes005_ASessionThatClosesWhileBlockedOnAFullAcceptChannelFreesItsPlace()
    {
        const int Clients = 17;
        await using var loop = await Loopback.StartAsync(maxSessions: 32).ConfigureAwait(false);
        var silent = new List<Rfc6455Client>();
        try
        {
            var armed = loop.Time.WhenTimerArmed(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
            );
            for (var i = 0; i < Clients; i++)
            {
                var (client, status) = await Rfc6455Client
                    .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
                    .ConfigureAwait(false);
                Expect.That(status == 101 && client is not null, $"client {i}: {status}");
                silent.Add(client!);
            }

            await BudgetTests
                .WaitUntil(() => loop.LiveSessions == Clients, "every session started")
                .ConfigureAwait(false);
            Expect.That(loop.ActiveSessions == Clients, $"{loop.ActiveSessions} places held");
            await armed.Within("handshake deadline armed").ConfigureAwait(false);
            loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));

            await BudgetTests
                .WaitUntil(
                    () => loop.ActiveSessions == 0 && loop.LiveSessions == 0,
                    "every closed session disposed and its place freed"
                )
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var client in silent)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task OtSes005_ACapBelowOneIsRefusedWhenTheRouteIsMapped()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        ArgumentOutOfRangeException? refused = null;
        try
        {
            _ = app.MapOpenTransportWebSocket(
                "desk",
                [],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 0
            );
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a cap of 0 was accepted");
        Expect.That(refused!.ParamName == "maxSessions", $"param {refused.ParamName}");
        Expect.That(
            app.Services.GetRequiredService<EndpointDataSource>().Endpoints.Count == 0,
            "the route was mapped"
        );
    }

    /// <summary>With a cap of 1 and no session alive, one upgrade is taken and the next is refused.</summary>
    private static async Task ExpectExactlyOneFreeSlotAsync(Loopback loop)
    {
        var (held, status) = await Rfc6455Client
            .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var _ = held;
        Expect.That(status == 101, $"the freed slot answered {status}");
        await using var session = await AcceptOneAsync(loop).ConfigureAwait(false);
        Expect.That(
            await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false) == 503,
            "a second slot was free: the first was freed twice"
        );
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(Loopback loop)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await foreach (
            var session in loop.AcceptAll().WithCancellation(bound.Token).ConfigureAwait(false)
        )
        {
            return session;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }

    private static async Task DisposeAllAsync(IEnumerable<Rfc6455Client?> clients)
    {
        foreach (var client in clients)
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
