using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class AsyncScopeFactoryTests
{
    [Test]
    public async Task PostAuthScopeFactory_ReceivesAuthenticatedPrincipalAndDisposesOnClose()
    {
        SessionScopeContext? observed = null;
        var disposed = 0;
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var options = new SessionOptions { TimeProvider = time };
        var host = app.MapOpenTransportWebSocket(
            "desk",
            ["https://app.example"],
            options,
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
            }
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            var port = new Uri(addresses.Addresses.First()).Port;
            var accept = AcceptOneAsync(host);
            var client = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri($"ws://127.0.0.1:{port}/desk-ws"),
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
                        && observed.Transport == SessionTransportKind.WebSocket
                        && observed.Codec == SessionCodecKind.MessagePack
                        && observed.RemoteAddress is not null,
                    "scope context populated post-auth"
                );
                Expect.That(Volatile.Read(ref disposed) == 0, "scope alive during session");
            }

            Expect.That(Volatile.Read(ref disposed) == 1, $"scope disposed once ({disposed})");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(WebSocketSessionHost host)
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
