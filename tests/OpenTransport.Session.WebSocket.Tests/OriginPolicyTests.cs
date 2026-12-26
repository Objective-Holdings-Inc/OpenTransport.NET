using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
internal sealed class OriginPolicyTests
{
    [Test]
    public async Task MapOpenTransportWebSocket_RefusesBothAllowedOriginsAndOriginPolicy()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.UseWebSockets();
        var options = new SessionOptions
        {
            OriginPolicy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]),
        };
        var threw = false;
        try
        {
            _ = app.MapOpenTransportWebSocket(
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
            threw = true;
        }

        Expect.That(threw, "expected ArgumentException when both origin settings are supplied");
    }

    [Test]
    public async Task WildcardOriginPolicy_AcceptsSubdomainsAndRefusesLookAlikesNullAndEmpty()
    {
        var policy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]);
        await using var fixture = await StartAsync(policy).ConfigureAwait(false);

        Expect.That(
            await UpgradeStatusAsync(fixture.Port, "https://app.example.com").ConfigureAwait(false)
                == 101,
            "wildcard subdomain allowed"
        );

        string[] refused =
        [
            "https://example.com",
            "https://evil-example.com",
            "http://app.example.com",
            "null",
            "",
        ];
        foreach (var badOrigin in refused)
        {
            var status = await UpgradeStatusAsync(fixture.Port, badOrigin).ConfigureAwait(false);
            Expect.That(status == 403, $"origin '{badOrigin}' returned {status}");
        }
    }

    [Test]
    public async Task DevelopmentOriginPolicy_AllowsLocalhostPortAndRefusesNull()
    {
        var policy = AllowedOriginPolicy.AllowAnyHttpOriginForDevelopment();
        await using var fixture = await StartAsync(policy).ConfigureAwait(false);

        Expect.That(
            await UpgradeStatusAsync(fixture.Port, "http://localhost:51423").ConfigureAwait(false)
                == 101,
            "dev localhost port allowed"
        );
        Expect.That(
            await UpgradeStatusAsync(fixture.Port, "null").ConfigureAwait(false) == 403,
            "null refused in dev mode"
        );
    }

    [Test]
    public async Task ThrowingPredicate_FailsClosedWith403()
    {
        var policy = AllowedOriginPolicy.FromPredicate(_ =>
            throw new InvalidOperationException("predicate-boom")
        );
        await using var fixture = await StartAsync(policy).ConfigureAwait(false);

        var status = await UpgradeStatusAsync(fixture.Port, "https://app.example.com")
            .ConfigureAwait(false);
        Expect.That(status == 403, $"throwing predicate returned {status}");
    }

    [Test]
    public async Task AllowedOrigins_RefusesEmptyOriginHeader()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var host = app.MapOpenTransportWebSocket(
            "desk",
            ["https://app.example"],
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            16,
            new ItemHandler()
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            var port = new Uri(addresses.Addresses.First()).Port;
            var status = await UpgradeStatusAsync(port, "").ConfigureAwait(false);
            Expect.That(status == 403, $"empty Origin on allowedOrigins returned {status}");
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<HostFixture> StartAsync(AllowedOriginPolicy policy)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var options = new SessionOptions { OriginPolicy = policy };
        var host = app.MapOpenTransportWebSocket(
            "desk",
            [],
            options,
            new FixtureValidator(),
            new DeskCatalog(),
            16,
            new ItemHandler()
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        var addresses = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!;
        var port = new Uri(addresses.Addresses.First()).Port;
        return new HostFixture(app, host, port);
    }

    private static async Task<int> UpgradeStatusAsync(int port, string origin)
    {
        using var tcp = new TcpClient();
        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token)
            .AsTask()
            .Within("upgrade connect")
            .ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var text = new StringBuilder();
        text.Append("GET /desk-ws HTTP/1.1\r\n");
        text.Append("Host: 127.0.0.1:").Append(port).Append("\r\n");
        text.Append("Upgrade: websocket\r\n");
        text.Append("Connection: Upgrade\r\n");
        text.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
        text.Append("Sec-WebSocket-Version: 13\r\n");
        text.Append("Sec-WebSocket-Protocol: ")
            .Append(ProtocolTokens.MessagePack)
            .Append("\r\n");
        text.Append("Origin: ").Append(origin).Append("\r\n");
        text.Append("\r\n");
        var bytes = Encoding.ASCII.GetBytes(text.ToString());
        await stream.WriteAsync(bytes, cts.Token).Within("upgrade write").ConfigureAwait(false);
        var buffer = new byte[1024];
        var read = await stream
            .ReadAsync(buffer, cts.Token)
            .AsTask()
            .Within("upgrade status")
            .ConfigureAwait(false);
        var line = Encoding.ASCII.GetString(buffer, 0, read);
        var end = line.IndexOf("\r\n", StringComparison.Ordinal);
        var statusLine = end < 0 ? line : line[..end];
        var parts = statusLine.Split(' ');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var status))
        {
            throw new InvalidOperationException($"The upgrade status was not HTTP: {statusLine}");
        }

        return status;
    }

    private sealed class HostFixture(WebApplication app, WebSocketSessionHost host, int port)
        : IAsyncDisposable
    {
        internal int Port { get; } = port;

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
