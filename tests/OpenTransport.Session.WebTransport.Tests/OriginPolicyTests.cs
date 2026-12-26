using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class OriginPolicyTests
{
    [Test]
    public async Task ListenAsync_RefusesBothAllowedOriginsAndOriginPolicyBeforeBinding()
    {
        using var certificate = LoopbackCertificate.Create();
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var options = new SessionOptions
        {
            OriginPolicy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]),
        };

        var threw = false;
        try
        {
            _ = await WebTransportSessionHost
                .ListenAsync(
                    listenerOptions,
                    "desk",
                    ["https://app.example"],
                    options,
                    new FixtureValidator(),
                    new DeskCatalog(),
                    4,
                    new ItemHandler(),
                    cancellationToken: CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            "ListenAsync must throw ArgumentException on conflicting origin settings"
        );

        await using var listener = await WebTransportListener
            .ListenAsync(listenerOptions, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var startThrew = false;
        try
        {
            _ = WebTransportSessionHost.Start(
                listener,
                "desk",
                ["https://app.example"],
                options,
                new FixtureValidator(),
                new DeskCatalog(),
                4,
                new ItemHandler()
            );
        }
        catch (ArgumentException)
        {
            startThrew = true;
        }

        Expect.That(
            startThrew,
            "Start must throw ArgumentException on conflicting origin settings"
        );
    }

    [Test]
    public async Task WildcardOriginPolicy_AcceptsSubdomainsAndRefusesLookAlikesAndNull()
    {
        var policy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]);
        using var certificate = LoopbackCertificate.Create();
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var options = new SessionOptions { OriginPolicy = policy };
        var host = await WebTransportSessionHost
            .ListenAsync(
                listenerOptions,
                "desk",
                [],
                options,
                new FixtureValidator(),
                new DeskCatalog(),
                8,
                new ItemHandler(),
                cancellationToken: CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var hash = SHA256.HashData(certificate.RawData);
        try
        {
            Expect.That(
                await StatusAsync(listener.LocalEndPoint.Port, hash, "https://app.example.com")
                    .ConfigureAwait(false) == 200,
                "single-label subdomain allowed"
            );
            Expect.That(
                await StatusAsync(listener.LocalEndPoint.Port, hash, "https://a.b.example.com")
                    .ConfigureAwait(false) == 200,
                "multi-label subdomain allowed"
            );

            string[] refused =
            [
                "https://example.com",
                "https://evil-example.com",
                "http://app.example.com",
                "null",
            ];
            foreach (var badOrigin in refused)
            {
                var status = await StatusAsync(listener.LocalEndPoint.Port, hash, badOrigin)
                    .ConfigureAwait(false);
                Expect.That(status == 403, $"origin '{badOrigin}' returned {status}");
            }
        }
        finally
        {
            await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingPredicate_FailsClosedAndAcceptLoopContinues()
    {
        var policy = AllowedOriginPolicy.FromPredicate(origin =>
        {
            if (origin == "https://throw.example.com")
            {
                throw new InvalidOperationException("predicate-boom");
            }

            return origin == "https://ok.example.com";
        });
        using var certificate = LoopbackCertificate.Create();
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var options = new SessionOptions { OriginPolicy = policy };
        var host = await WebTransportSessionHost
            .ListenAsync(
                listenerOptions,
                "desk",
                [],
                options,
                new FixtureValidator(),
                new DeskCatalog(),
                8,
                new ItemHandler(),
                cancellationToken: CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var hash = SHA256.HashData(certificate.RawData);
        try
        {
            var denied = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://throw.example.com"
                )
                .ConfigureAwait(false);
            Expect.That(denied == 403, $"throwing predicate returned {denied}");
            var accepted = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example.com"
                )
                .ConfigureAwait(false);
            Expect.That(accepted == 200, $"next valid session returned {accepted}");
        }
        finally
        {
            await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        }
    }

    private static async Task<int> StatusAsync(int port, byte[] hash, string origin)
    {
        var options = new WebTransportClientOptions();
        options.ServerCertificateHashes.Add(hash);
        options.Protocols.Add(ProtocolTokens.MessagePack);
        options.Headers.Add(new KeyValuePair<string, string>("origin", origin));
        var target = new Uri($"https://127.0.0.1:{port}/desk");
        try
        {
            var session = await WebTransportSession
                .ConnectAsync(target, options)
                .Bound()
                .ConfigureAwait(false);
            await session.DisposeAsync().Bound().ConfigureAwait(false);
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
}
