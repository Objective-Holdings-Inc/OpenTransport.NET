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
internal sealed class AsyncScopeFactoryTests
{
    [Test]
    public async Task PostAuthScopeFactory_ReceivesAuthenticatedPrincipalAndDisposesOnClose()
    {
        SessionScopeContext? observed = null;
        var disposed = 0;
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var certificate = LoopbackCertificate.Create();
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var host = await WebTransportSessionHost
            .ListenAsync(
                listenerOptions,
                "desk",
                ["https://app.example"],
                new SessionOptions { TimeProvider = time },
                new FixtureValidator(),
                new DeskCatalog(),
                8,
                (context, _) =>
                {
                    observed = context;
                    return new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            new ItemHandler(),
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                        )
                    );
                },
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var hash = SHA256.HashData(certificate.RawData);
        try
        {
            var accept = AcceptOneAsync(host);
            var transport = new WebTransportClientOptions();
            transport.ServerCertificateHashes.Add(hash);
            transport.Headers.Add(
                new KeyValuePair<string, string>("origin", "https://app.example")
            );
            var client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri($"https://127.0.0.1:{listener.LocalEndPoint.Port}/desk"),
                    transport,
                    new SessionClientOptions
                    {
                        TimeProvider = time,
                        CatalogVersion = new DeskCatalog().Version,
                        EnableAutoRefresh = false,
                    },
                    new NamedTokens("member").Provide,
                    [ProtocolTokens.MessagePack]
                )
                .Bound()
                .ConfigureAwait(false);
            await using (client)
            await using (var server = await accept.Bound().ConfigureAwait(false))
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);
                Expect.That(
                    observed is not null
                        && observed.Principal?.Subject == "s1"
                        && observed.Transport == SessionTransportKind.WebTransport
                        && observed.Codec == SessionCodecKind.MessagePack,
                    "scope context populated post-auth"
                );
                Expect.That(Volatile.Read(ref disposed) == 0, "scope alive during session");
            }

            Expect.That(Volatile.Read(ref disposed) == 1, $"scope disposed once ({disposed})");
        }
        finally
        {
            await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        }
    }

    private static async Task<WebTransportServerSession> AcceptOneAsync(
        WebTransportSessionHost host
    )
    {
        await foreach (var session in host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("No session accepted.");
    }

    private sealed class TrackingOwner(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }
}
