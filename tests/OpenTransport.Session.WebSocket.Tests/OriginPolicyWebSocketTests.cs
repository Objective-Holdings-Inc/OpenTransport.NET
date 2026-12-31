// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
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
using OpenTransport.Session.AspNetCore;
using OpenTransport.Tests.Shared;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class OriginPolicyWebSocketTests
{
    [Test]
    public async Task ListedOriginIsAccepted_LookAlikesAndApexAreRefused()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        // The application's ASP.NET CORS policy is the list (design section 1); no OriginPolicy is set on the options.
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example.com"))
        );
        builder.Services.AddOpenTransportCors();
        var app = builder.Build();
        app.UseWebSockets();
        await using var host = app.MapOpenTransportWebSocket(
            "desk/.well-known/desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4
        );
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses;
            var port = new Uri(string.Join("", address)).Port;
            var path = "/desk/.well-known/desk-ws";

            var ok = await UpgradeStatusAsync(port, path, "https://app.example.com")
                .Bound()
                .ConfigureAwait(false);
            Expect.That(ok == 101, $"expected 101 for subdomain, got {ok}");

            foreach (
                var refused in new[]
                {
                    "",
                    "https://example.com",
                    "https://evil-example.com",
                    "https://app.example.com.evil.example",
                    "https://APP.example.com",
                    "http://app.example.com",
                    "null",
                }
            )
            {
                var denied = await UpgradeStatusAsync(port, path, refused)
                    .Bound()
                    .ConfigureAwait(false);
                Expect.That(denied == 403, $"expected 403 for '{refused}', got {denied}");
            }
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingPredicate_FailsOnlyThatRequestAndKeepsAccepting()
    {
        var policy = OriginPolicyFakes.Predicate(origin =>
        {
            if (origin == "https://boom.example")
            {
                throw new InvalidOperationException("origin-predicate-boom");
            }

            return origin == "https://ok.example";
        });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        await using var host = app.MapOpenTransportWebSocket(
            "desk/.well-known/desk",
            new SessionOptions { OriginPolicy = policy },
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4
        );
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses;
            var port = new Uri(string.Join("", address)).Port;
            var path = "/desk/.well-known/desk-ws";

            var boom = await UpgradeStatusAsync(port, path, "https://boom.example")
                .Bound()
                .ConfigureAwait(false);
            Expect.That(boom == 403, $"expected 403 when predicate throws, got {boom}");

            var ok = await UpgradeStatusAsync(port, path, "https://ok.example")
                .Bound()
                .ConfigureAwait(false);
            Expect.That(ok == 101, $"expected 101 for subsequent allowed origin, got {ok}");
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Ruling 1: WebSocket host bound to a named CORS policy uses only that policy.
    [Test]
    public async Task NamedCorsPolicyIsolatesWebSocketHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("ws-a", policy => policy.WithOrigins("https://a.example"));
            options.AddPolicy("ws-b", policy => policy.WithOrigins("https://b.example"));
        });
        builder.Services.AddOpenTransportCors();
        var app = builder.Build();
        app.UseWebSockets();
        await using var host = app.MapOpenTransportWebSocket(
            "desk/.well-known/desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4,
            handler: null,
            recordHubs: null,
            corsPolicyName: "ws-a"
        );
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses;
            var port = new Uri(string.Join("", address)).Port;
            var path = "/desk/.well-known/desk-ws";

            Expect.That(
                await UpgradeStatusAsync(port, path, "https://a.example").Bound() == 101,
                "ws-a allows https://a.example"
            );
            Expect.That(
                await UpgradeStatusAsync(port, path, "https://b.example").Bound() == 403,
                "ws-a refuses https://b.example"
            );
            // Own-origin over plain http for localhost is allowed without listing.
            Expect.That(
                await UpgradeStatusAsync(
                        port,
                        path,
                        $"http://localhost:{port}",
                        $"localhost:{port}"
                    )
                    .Bound() == 101,
                "plain http localhost own-origin is allowed on WebSocket"
            );
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    // S2: blank corsPolicyName is rejected on MapOpenTransportWebSocket.
    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public void MapOpenTransportWebSocketRejectsBlankCorsPolicyName(string blank)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var threw = false;
        try
        {
            _ = app.MapOpenTransportWebSocket(
                "desk/.well-known/desk",
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4,
                handler: null,
                recordHubs: null,
                corsPolicyName: blank
            );
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            $"blank WebSocket corsPolicyName '{blank}' must throw ArgumentException"
        );
    }

    private static async Task<int> UpgradeStatusAsync(
        int port,
        string path,
        string origin,
        string? hostHeader = null
    )
    {
        using var tcp = new TcpClient();
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await tcp.ConnectAsync(IPAddress.Loopback, port, bound.Token).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        var key = Convert.ToBase64String(new byte[16]);
        var request =
            $"GET {path} HTTP/1.1\r\n"
            + $"Host: {hostHeader ?? $"127.0.0.1:{port}"}\r\n"
            + "Upgrade: websocket\r\n"
            + "Connection: Upgrade\r\n"
            + $"Sec-WebSocket-Key: {key}\r\n"
            + "Sec-WebSocket-Version: 13\r\n"
            + $"Sec-WebSocket-Protocol: {ProtocolTokens.MessagePack}\r\n"
            + $"Origin: {origin}\r\n"
            + "\r\n";
        var bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes, bound.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var statusLine = await reader.ReadLineAsync(bound.Token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(statusLine))
        {
            throw new IOException("No HTTP status line received.");
        }

        var parts = statusLine.Split(' ');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var status))
        {
            throw new IOException($"Unexpected status line: {statusLine}");
        }

        return status;
    }
}
