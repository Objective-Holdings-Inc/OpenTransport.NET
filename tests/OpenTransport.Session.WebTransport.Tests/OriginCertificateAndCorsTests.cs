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
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The own origin of a WebTransport CONNECT is counted only when the certificate names the host the browser used
/// (the browser skips the name check when it pins a certificate hash), and a policy that never answers is refused
/// with 403 instead of holding its CONNECT (design sections 2 and 4).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class OriginCertificateAndCorsTests
{
    [Test]
    public async Task AnOwnOriginTheCertificateDoesNotNameIsRefused()
    {
        // The certificate names example.test only: a page rebound to 127.0.0.1 sends a matching :authority and Origin.
        using var certificate = LoopbackCertificate.Create(["example.test"], []);
        var hash = SHA256.HashData(certificate.RawData);
        var host = await ListenAsync(certificate, new SessionOptions()).ConfigureAwait(false);
        try
        {
            var port = host.Listener.LocalEndPoint.Port;
            var status = await StatusAsync(port, hash, $"https://127.0.0.1:{port}")
                .ConfigureAwait(false);

            Expect.That(
                status == 403,
                $"an own origin whose host the certificate does not name must be refused, got {status}"
            );
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task AnOwnOriginTheCertificateNamesIsAllowed()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var host = await ListenAsync(certificate, new SessionOptions()).ConfigureAwait(false);
        try
        {
            var port = host.Listener.LocalEndPoint.Port;
            var status = await StatusAsync(port, hash, $"https://127.0.0.1:{port}")
                .ConfigureAwait(false);

            Expect.That(status == 200, $"the server's own origin must be allowed, got {status}");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task AHangingOriginPolicyRefusesItsConnectWith403AfterFiveSeconds()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await ListenAsync(
                certificate,
                new SessionOptions { OriginPolicy = new HangingPolicy(release.Task) }
            )
            .ConfigureAwait(false);
        try
        {
            var status = StatusAsync(host.Listener.LocalEndPoint.Port, hash, "https://app.example");
            var answered = await CompletesWithin(status, TimeSpan.FromSeconds(20))
                .ConfigureAwait(false);

            Expect.That(
                answered,
                "a policy that never answers must refuse its CONNECT, not hold it"
            );
            Expect.That(
                await status.ConfigureAwait(false) == 403,
                "the CONNECT of a policy that never answers is refused with 403"
            );
        }
        finally
        {
            release.TrySetResult();
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The one list through the real registration: the same answers REST and WebSocket give for the same origins.
    [Test]
    public async Task TheRealRegistrationAnswersEachWebTransportOrigin()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var services = new ServiceCollection();
        services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();
        var policy = root.GetRequiredService<IOpenTransportOriginPolicy>();
        var host = await ListenAsync(certificate, new SessionOptions { OriginPolicy = policy })
            .ConfigureAwait(false);
        try
        {
            var port = host.Listener.LocalEndPoint.Port;
            var answers = new Dictionary<string, int>
            {
                ["https://app.example"] = 200,
                ["https://app.example.evil"] = 403,
                ["https://APP.example"] = 403,
                ["http://app.example"] = 403,
                ["https://evil.example"] = 403,
                [$"https://127.0.0.1:{port}"] = 200,
            };
            foreach (var (origin, expected) in answers)
            {
                var status = await StatusAsync(port, hash, origin).ConfigureAwait(false);
                Expect.That(
                    status == expected,
                    $"origin '{origin}': expected {expected}, got {status}"
                );
            }
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WebTransportSessionHost> ListenAsync(
        X509Certificate2 certificate,
        SessionOptions options
    ) =>
        await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                [],
                options,
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .ConfigureAwait(false);

    private static async Task<int> StatusAsync(int port, byte[] hash, string origin)
    {
        var options = new WebTransportClientOptions();
        options.ServerCertificateHashes.Add(hash);
        options.Protocols.Add(ProtocolTokens.MessagePack);
        options.Headers.Add(new KeyValuePair<string, string>("origin", origin));

        var target = new Uri($"https://127.0.0.1:{port}/desk/.well-known/desk");
        try
        {
            var session = await WebTransportSession
                .ConnectAsync(target, options)
                .ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            return 200;
        }
        catch (WebTransportException ex)
        {
            return ex.StatusCode
                ?? throw new InvalidOperationException(
                    $"CONNECT with Origin '{origin}' failed without a status: {ex.Message}",
                    ex
                );
        }
    }

    private static async Task<bool> CompletesWithin(Task task, TimeSpan window)
    {
        var delay = Task.Delay(window);
        if (ReferenceEquals(await Task.WhenAny(task, delay).ConfigureAwait(false), delay))
        {
            return false;
        }

        await task.ConfigureAwait(false);
        return true;
    }

    // S5: RFC 6125 single-label left-most wildcard SAN matches a single subdomain label,
    // and refuses apex, multi-label subdomains, and IP literals.
    [Test]
    [Arguments("app.example.test", true)]
    [Arguments("APP.EXAMPLE.TEST", true)]
    [Arguments("example.test", false)]
    [Arguments("a.b.example.test", false)]
    [Arguments("127.0.0.1", false)]
    [Arguments("other.test", false)]
    public void WildcardSanMatchesOnlySingleLabelSubdomain(string authorityHost, bool expected)
    {
        using var certificate = LoopbackCertificate.Create(["*.example.test"], []);
        var names = ListenerCertificateNames.Of(certificate)!;
        Expect.That(
            names.Matches(authorityHost) == expected,
            $"wildcard SAN '*.example.test' with host '{authorityHost}': expected {expected}"
        );
    }

    // S5: invalid wildcard SAN patterns (*, *.test, *.*.example.test) are ignored and match nothing.
    [Test]
    [Arguments("*.test", "app.test")]
    [Arguments("*.*.example.test", "a.b.example.test")]
    public void InvalidWildcardSanPatternsMatchNothing(string san, string host)
    {
        using var certificate = LoopbackCertificate.Create([san], []);
        var names = ListenerCertificateNames.Of(certificate)!;
        Expect.That(!names.Matches(host), $"invalid SAN '{san}' must not match '{host}'");
    }

    // B1: WebTransport + AddOpenTransportCors() + hanging custom scoped ICorsPolicyProvider keeps all 128 waiter places
    // and their DI scopes alive until the hung calls actually complete, refusing CONNECT 129 with 503 even after the
    // 6-second gate timeout.
    [Test]
    public async Task WebTransportWithHangingCustomScopedProviderHoldsPlacesAndScopesUntilCallsEnd()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var disposed = 0;
        var allEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var services = new ServiceCollection();
        services.AddScoped<TrackingAsyncDisposable>(_ => new TrackingAsyncDisposable(() =>
            Interlocked.Increment(ref disposed)
        ));
        services.AddScoped<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider>(
            sp => new HangingScopedProvider(
                sp.GetRequiredService<TrackingAsyncDisposable>(),
                release.Task,
                () =>
                {
                    if (
                        Interlocked.Increment(ref entered)
                        == WebTransportSessionHost.OriginWaitCapacity
                    )
                    {
                        allEntered.TrySetResult();
                    }
                }
            )
        );
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();
        var originPolicy = root.GetRequiredService<IOpenTransportOriginPolicy>();

        var host = await ListenAsync(
                certificate,
                new SessionOptions { OriginPolicy = originPolicy }
            )
            .ConfigureAwait(false);
        try
        {
            var port = host.Listener.LocalEndPoint.Port;
            var waits = new Task<int>[WebTransportSessionHost.OriginWaitCapacity];
            for (var i = 0; i < waits.Length; i++)
            {
                waits[i] = StatusAsync(port, hash, "https://app.example");
            }

            Expect.That(
                await CompletesWithin(allEntered.Task, TimeSpan.FromSeconds(20))
                    .ConfigureAwait(false),
                $"expected {WebTransportSessionHost.OriginWaitCapacity} provider calls to start"
            );

            // Wait until the 128 timed-out CONNECTs return 403.
            var results = await Task.WhenAll(waits).ConfigureAwait(false);
            foreach (var status in results)
            {
                Expect.That(status == 403, $"expected 403 on timed-out CONNECT, got {status}");
            }

            // While the 128 calls are still hung, scopes must NOT be disposed and place 129 must still be 503.
            Expect.That(
                Volatile.Read(ref disposed) == 0,
                $"no scope may be disposed while hung calls run, got {Volatile.Read(ref disposed)}"
            );
            var overflow = await StatusAsync(port, hash, "https://app.example")
                .ConfigureAwait(false);
            Expect.That(
                overflow == 503,
                $"CONNECT 129 must still get 503 while 128 calls remain hung, got {overflow}"
            );

            release.TrySetResult();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (
                Volatile.Read(ref disposed) < WebTransportSessionHost.OriginWaitCapacity
                && DateTime.UtcNow < deadline
            )
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Expect.That(
                Volatile.Read(ref disposed) == WebTransportSessionHost.OriginWaitCapacity,
                $"all {WebTransportSessionHost.OriginWaitCapacity} scopes must dispose once released, got {Volatile.Read(ref disposed)}"
            );
        }
        finally
        {
            release.TrySetResult();
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    // S5 (B1 gate residual): when all 128 places are held, no-Origin, own-origin, and explicit allowedOrigins
    // bypass OriginWaitGate and still succeed with 200.
    [Test]
    public async Task FullOriginWaitGateStillAdmitsNoOriginOwnOriginAndExplicitlyAllowedOrigins()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var allEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var listener = await WebTransportListener
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                }
            )
            .ConfigureAwait(false);
        var port = listener.LocalEndPoint.Port;
        await listener.DisposeAsync().ConfigureAwait(false);

        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                ["https://static.example"],
                new SessionOptions
                {
                    OriginPolicy = new CountingHangingPolicy(
                        release.Task,
                        () =>
                        {
                            if (
                                Interlocked.Increment(ref entered)
                                == WebTransportSessionHost.OriginWaitCapacity
                            )
                            {
                                allEntered.TrySetResult();
                            }
                        }
                    ),
                },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 160
            )
            .ConfigureAwait(false);
        try
        {
            var actualPort = host.Listener.LocalEndPoint.Port;
            var waits = new Task<int>[WebTransportSessionHost.OriginWaitCapacity];
            for (var i = 0; i < waits.Length; i++)
            {
                waits[i] = StatusAsync(actualPort, hash, "https://slow.example");
            }

            Expect.That(
                await CompletesWithin(allEntered.Task, TimeSpan.FromSeconds(20))
                    .ConfigureAwait(false),
                "all 128 gate places must be held"
            );

            // No Origin
            var noOriginOpts = new WebTransportClientOptions();
            noOriginOpts.ServerCertificateHashes.Add(hash);
            noOriginOpts.Protocols.Add(ProtocolTokens.MessagePack);
            await using (
                var session = await WebTransportSession
                    .ConnectAsync(
                        new Uri($"https://127.0.0.1:{actualPort}/desk/.well-known/desk"),
                        noOriginOpts
                    )
                    .ConfigureAwait(false)
            ) { }

            // Own origin
            var ownStatus = await StatusAsync(actualPort, hash, $"https://127.0.0.1:{actualPort}")
                .ConfigureAwait(false);
            Expect.That(
                ownStatus == 200,
                $"own-origin must bypass full gate and get 200, got {ownStatus}"
            );

            // Explicit allowedOrigins
            var staticStatus = await StatusAsync(actualPort, hash, "https://static.example")
                .ConfigureAwait(false);
            Expect.That(
                staticStatus == 200,
                $"explicit allowedOrigins must bypass full gate and get 200, got {staticStatus}"
            );
        }
        finally
        {
            release.TrySetResult();
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    // S5 (prior S1): when OriginListCache has a slow reload (> 5s), OriginWaitGate's 6s grace lets
    // OriginListCache settle at 5s and serve the last good list with 200 rather than racing to 403.
    [Test]
    public async Task WebTransportWithSlowReloadCacheServesLastGoodListWith200()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var loads = 0;
        var releaseSlowReload = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var services = new ServiceCollection();
        services.AddOpenTransportCors(
            async (_, policy, _) =>
            {
                if (Interlocked.Increment(ref loads) == 1)
                {
                    policy.WithOrigins("https://app.example");
                    return;
                }

                // Ignore cancellation so the cache's 5s LoadTimeout fires and falls back to _good.
                await releaseSlowReload.Task.ConfigureAwait(false);
                policy.WithOrigins("https://app.example");
            },
            TimeSpan.FromMilliseconds(50)
        );
        await using var root = services.BuildServiceProvider();
        var originPolicy = root.GetRequiredService<IOpenTransportOriginPolicy>();

        var host = await ListenAsync(
                certificate,
                new SessionOptions { OriginPolicy = originPolicy }
            )
            .ConfigureAwait(false);
        try
        {
            var port = host.Listener.LocalEndPoint.Port;
            var first = await StatusAsync(port, hash, "https://app.example").ConfigureAwait(false);
            Expect.That(first == 200, $"initial load must allow https://app.example, got {first}");

            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            var duringSlowReload = await StatusAsync(port, hash, "https://app.example")
                .ConfigureAwait(false);
            Expect.That(
                duringSlowReload == 200,
                $"slow reload must serve last good list with 200 within 6s gate grace, got {duringSlowReload}"
            );
        }
        finally
        {
            releaseSlowReload.TrySetResult();
            await host.DisposeAsync().ConfigureAwait(false);
            await host.Listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class TrackingAsyncDisposable(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HangingScopedProvider(
        TrackingAsyncDisposable scoped,
        Task release,
        Action onEntered
    ) : Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider
    {
        public async Task<Microsoft.AspNetCore.Cors.Infrastructure.CorsPolicy?> GetPolicyAsync(
            Microsoft.AspNetCore.Http.HttpContext context,
            string? policyName
        )
        {
            _ = scoped;
            onEntered();
            await release.ConfigureAwait(false);
            return new Microsoft.AspNetCore.Cors.Infrastructure.CorsPolicyBuilder()
                .WithOrigins("https://app.example")
                .Build();
        }
    }

    private sealed class CountingHangingPolicy(Task release, Action onEntered)
        : IOpenTransportOriginPolicy
    {
        public async ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        )
        {
            onEntered();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class HangingPolicy(Task release) : IOpenTransportOriginPolicy
    {
        public async ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        )
        {
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }
}
