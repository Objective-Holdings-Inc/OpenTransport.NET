// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class SignalRParityTests
{
    [Test]
    public void AppendixA_ClientDefaultsMatchSignalRParity()
    {
        var options = new SessionClientOptions { CatalogVersion = "2.1" };
        Expect.That(options.EnableAutoRefresh, "enableAutoRefresh");
        Expect.That(
            options.RefreshBeforeExpiration
                == TimeSpan.FromMinutes(SessionLimits.RefreshBeforeExpirationMinutes),
            $"{options.RefreshBeforeExpiration}"
        );
        var server = new SessionOptions();
        Expect.That(
            server.MaximumCredentialLifetime
                == TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours),
            $"{server.MaximumCredentialLifetime}"
        );
        Expect.That(
            server.ExpiryGrace == TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds),
            $"{server.ExpiryGrace}"
        );
        Expect.That(ReferenceEquals(server.RefreshPolicy, DefaultRefreshPolicy.Instance), "policy");
    }

    [Test]
    public async Task AppendixA_RefreshAuthenticationAsyncAndEvents()
    {
        await using var harness = SessionHarness.StartReady();
        var calls = new List<bool>();
        var tokens = new Queue<string>(["member", "member-renewed"]);
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (forceRefresh, _) =>
            {
                calls.Add(forceRefresh);
                return new ValueTask<string?>(tokens.Dequeue());
            }
        );
        var refreshedLifetime = new Box<TimeSpan?>();
        var failed = new Box<Problem?>();
        client.AuthenticationRefreshed += lifetime => refreshedLifetime.Value = lifetime;
        client.AuthenticationRefreshFailed += problem => failed.Value = problem;
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(client.Lifetime == TimeSpan.FromSeconds(300), $"{client.Lifetime}");
        Expect.That(calls.Count == 1 && !calls[0], "handshake provider");
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        var lifetime = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        Expect.That(refreshedLifetime.Value == lifetime, "event");
        Expect.That(failed.Value is null, failed.Value?.Title ?? "failed");
        Expect.That(calls.Count == 2 && !calls[1], $"refresh provider {calls.Count}");
    }

    [Test]
    public async Task AppendixA_AccessTokenProviderNeverSendsTheSameTokenTwice()
    {
        await using var harness = SessionHarness.StartReady();
        var calls = 0;
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (forceRefresh, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    return new ValueTask<string?>("member");
                }

                return new ValueTask<string?>(forceRefresh ? "member-renewed" : "member");
            }
        );
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        var lifetime = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        Expect.That(calls == 3, $"{calls}");
    }

    /// <summary>
    /// A source that returns the token it returned before, even when the client forces a new one, cannot be sent:
    /// the refresh fails with no <c>REFRESH</c> written, and the session goes on (OT-SES-258).
    /// </summary>
    [Test]
    public async Task OtSes258_AForcedTokenThatIsTheSameAsBeforeSendsNoRefresh()
    {
        await using var harness = SessionHarness.StartReady();
        var forces = new List<bool>();
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (forceRefresh, _) =>
            {
                forces.Add(forceRefresh);
                return new ValueTask<string?>("member");
            }
        );
        var failed = new Box<Problem?>();
        client.AuthenticationRefreshFailed += problem => failed.Value = problem;
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));

        // The client fails the call itself; with a frame written the server would answer 409 and the call would end
        // as a refused refresh.
        InvalidOperationException? thrown = null;
        try
        {
            await client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null && thrown.Message.Contains("OT-SES-258", StringComparison.Ordinal),
            thrown?.Message ?? "the refresh did not fail"
        );
        Expect.That(forces is [false, false, true], string.Join(",", forces));
        Expect.That(failed.Value is null, $"the server answered a REFRESH: {failed.Value?.Title}");
        Expect.That(client.CloseCode is null && harness.Server.CloseCode is null, "closed");
    }

    [Test]
    public async Task AppendixA_AuthenticationRefreshFailedKeepsTheSession()
    {
        await using var harness = SessionHarness.StartReady();
        var tokens = new Queue<string>(["member", "refused"]);
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>(tokens.Dequeue())
        );
        var failed = new Box<Problem?>();
        client.AuthenticationRefreshFailed += problem => failed.Value = problem;
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await client.RefreshAuthenticationAsync(CancellationToken.None).ConfigureAwait(false);
            Expect.That(false, "refresh should refuse");
        }
        catch (InvalidOperationException)
        {
            // The refuse is reported on AuthenticationRefreshFailed.
        }

        Expect.That(
            failed.Value is { Title: "unauthenticated", Status: 401 },
            failed.Value?.Title ?? "null"
        );
        Expect.That(client.CloseCode is null, "session closed");
        Expect.That(harness.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task AppendixA_AutoRefreshSchedulesAtHalfOfThreeHundredSeconds()
    {
        await using var harness = SessionHarness.StartReady();
        var tokens = new Queue<string>(["member", "member-renewed"]);
        var refreshed = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = true,
            },
            (_, _) => new ValueTask<string?>(tokens.Dequeue())
        );
        client.AuthenticationRefreshed += lifetime => refreshed.TrySetResult(lifetime);
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        var lifetime = await refreshed
            .Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
    }

    [Test]
    public async Task AppendixA_OnCredentialRefreshedRunsAfterAccept()
    {
        var seen = new TaskCompletionSource<SessionPrincipal>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: principal =>
            seen.TrySetResult(principal)
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var principal = await seen.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(principal.Subject == "s1", principal.Subject);
    }

    [Test]
    public async Task AppendixA_StaleRefreshAsksForceRefreshOnTheProvider()
    {
        await using var harness = SessionHarness.StartReady();
        var forces = new List<bool>();
        var step = 0;
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (forceRefresh, _) =>
            {
                forces.Add(forceRefresh);
                step++;
                return step switch
                {
                    1 => new ValueTask<string?>("member"),
                    2 => new ValueTask<string?>("member-stale"),
                    _ => new ValueTask<string?>("member-renewed"),
                };
            }
        );
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        try
        {
            await client.RefreshAuthenticationAsync(CancellationToken.None).ConfigureAwait(false);
            Expect.That(false, "stale should refuse");
        }
        catch (InvalidOperationException)
        {
            // 409 stale-credential.
        }

        Expect.That(forces is [false, false], string.Join(",", forces));
        var lifetime = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        Expect.That(forces is [false, false, true], string.Join(",", forces));
    }
}
