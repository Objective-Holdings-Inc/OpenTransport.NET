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

    [Test]
    public async Task SyncScopeFactory_RunsItsRefreshHook()
    {
        var refreshed = new TaskCompletionSource<SessionScopeContext>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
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
                () =>
                    new SessionHandlerScope(new ItemHandler())
                    {
                        OnCredentialRefreshed = (context, _) =>
                        {
                            refreshed.TrySetResult(context);
                            return ValueTask.CompletedTask;
                        },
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
            var tokens = new NamedTokens("member");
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
                    tokens.Provide,
                    [ProtocolTokens.MessagePack]
                )
                .Bound()
                .ConfigureAwait(false);
            await using (client)
            await using (var server = await accept.Bound().ConfigureAwait(false))
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);
                time.Advance(TimeSpan.FromSeconds(10));
                tokens.Next = "member-renewed";
                _ = await client
                    .Client.RefreshAuthenticationAsync(cts.Token)
                    .AsTask()
                    .Bound()
                    .ConfigureAwait(false);
                var context = await refreshed.Task.Bound().ConfigureAwait(false);
                Expect.That(context.Principal?.Subject == "s1", "refresh context principal");
            }
        }
        finally
        {
            await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingTransportDispose_StillDisposesThePostAuthScope()
    {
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
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                        )
                    ),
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

                // The disposal closes the transport, so a closed callback that throws fails it.
                ((WebTransportDuplex)server.Transport).AttachClosed(static () =>
                    throw new InvalidOperationException("closed-boom")
                );

                var surfaced = false;
                try
                {
                    await server.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (ex.Message == "closed-boom")
                {
                    surfaced = true;
                }

                Expect.That(surfaced, "the transport's disposal failure must surface");
                Expect.That(Volatile.Read(ref disposed) == 1, $"scope disposals {disposed}");

                // The failed disposal of the transport left the WebTransport session open.
                await server.Session.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
            }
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
