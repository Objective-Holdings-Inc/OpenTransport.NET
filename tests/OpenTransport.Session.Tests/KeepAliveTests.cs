// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-021. Liveness is the QUIC layer's. These tests are the option check: the defaults, the floor and the
/// ceiling, and that a quiet interval is not a session frame and not a <c>REFRESH</c>.
/// </summary>
internal sealed class KeepAliveTests
{
    [Test]
    public void OtSes021_DefaultsAreThirtySecondsIdleAndTenSecondsKeepAlive()
    {
        var server = new SessionOptions();
        server.Validate();
        Expect.That(
            server.IdleTimeout == TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds),
            $"{server.IdleTimeout}"
        );
        Expect.That(
            server.KeepAliveInterval
                == TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds),
            $"{server.KeepAliveInterval}"
        );
        var client = new SessionClientOptions { CatalogVersion = "2.1" };
        client.Validate();
        Expect.That(client.IdleTimeout == server.IdleTimeout, $"{client.IdleTimeout}");
        Expect.That(
            client.KeepAliveInterval == server.KeepAliveInterval,
            $"{client.KeepAliveInterval}"
        );
    }

    [Test]
    public void OtSes021_IdleTimeoutBelowFloorIsRefusedBeforeServe()
    {
        Refuse(new SessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(29_999) });
        Refuse(new SessionOptions { IdleTimeout = TimeSpan.Zero });
        Refuse(new SessionOptions { IdleTimeout = TimeSpan.FromSeconds(-1) });
        Refuse(
            new SessionOptions
            {
                IdleTimeout =
                    TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours)
                    + TimeSpan.FromTicks(1),
            }
        );
        RefuseClient(TimeSpan.FromMilliseconds(29_999), TimeSpan.FromSeconds(10));
        var pair = new MemoryDuplexPair();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new SessionServer(
                pair.Server,
                new SessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(29_999) },
                new FixtureValidator(),
                new DeskCatalog()
            )
        );
    }

    [Test]
    public void OtSes021_KeepAliveIntervalAboveMaximumIsRefusedBeforeServe()
    {
        Refuse(new SessionOptions { KeepAliveInterval = TimeSpan.FromMilliseconds(10_001) });
        Refuse(new SessionOptions { KeepAliveInterval = TimeSpan.Zero });
        Refuse(new SessionOptions { KeepAliveInterval = TimeSpan.FromMilliseconds(999) });
        Refuse(new SessionOptions { KeepAliveInterval = TimeSpan.FromSeconds(-1) });
        RefuseClient(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(10_001));
        var pair = new MemoryDuplexPair();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new SessionServer(
                pair.Server,
                new SessionOptions { KeepAliveInterval = TimeSpan.FromMilliseconds(10_001) },
                new FixtureValidator(),
                new DeskCatalog()
            )
        );
    }

    [Test]
    public void OtSes021_FloorCeilingAndEndsOfTheKeepAliveRangeAreAccepted()
    {
        new SessionOptions
        {
            IdleTimeout = TimeSpan.FromSeconds(SessionLimits.IdleTimeoutFloorSeconds),
        }.Validate();
        new SessionOptions
        {
            IdleTimeout = TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours),
        }.Validate();
        new SessionOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMinimumSeconds),
        }.Validate();
        new SessionOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMaximumSeconds),
        }.Validate();
        new SessionClientOptions
        {
            CatalogVersion = "2.1",
            IdleTimeout = TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours),
            KeepAliveInterval = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalMinimumSeconds),
        }.Validate();
    }

    [Test]
    public void OtSes940_DefaultWebSocketPingIntervalIsFifteenSeconds()
    {
        var server = new SessionOptions();
        server.Validate();
        Expect.That(
            server.WebSocketPingInterval
                == TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalSeconds),
            $"{server.WebSocketPingInterval}"
        );
    }

    [Test]
    public void OtSes940_WebSocketPingIntervalOutsideRangeIsRefusedBeforeServe()
    {
        Refuse(new SessionOptions { WebSocketPingInterval = TimeSpan.FromMilliseconds(15_001) });
        Refuse(new SessionOptions { WebSocketPingInterval = TimeSpan.Zero });
        Refuse(new SessionOptions { WebSocketPingInterval = TimeSpan.FromMilliseconds(999) });
        Refuse(new SessionOptions { WebSocketPingInterval = TimeSpan.FromSeconds(-1) });
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new SessionServer(
                pair.Server,
                new SessionOptions { WebSocketPingInterval = TimeSpan.FromMilliseconds(15_001) },
                new FixtureValidator(),
                new DeskCatalog()
            )
        );
    }

    [Test]
    public void OtSes940_EndsOfTheWebSocketPingIntervalRangeAreAccepted()
    {
        new SessionOptions
        {
            WebSocketPingInterval = TimeSpan.FromSeconds(
                SessionLimits.WebSocketPingIntervalMinimumSeconds
            ),
        }.Validate();
        new SessionOptions
        {
            WebSocketPingInterval = TimeSpan.FromSeconds(
                SessionLimits.WebSocketPingIntervalMaximumSeconds
            ),
        }.Validate();
    }

    [Test]
    public async Task OtSes021_QuietIntervalIsNotASessionFrameOrARefresh()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds));
        Expect.That(harness.Server.CloseCode is null, "a quiet interval closed the session");
        Expect.That(harness.Server.IsReady, "the session is no longer ready");
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        Expect.That(harness.Server.CloseCode is null, "the refresh was counted as a flood");
    }

    private static void Refuse(SessionOptions options) =>
        Expect.Throws<ArgumentOutOfRangeException>(options.Validate);

    private static void RefuseClient(TimeSpan idleTimeout, TimeSpan keepAliveInterval) =>
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                IdleTimeout = idleTimeout,
                KeepAliveInterval = keepAliveInterval,
            }.Validate()
        );
}
