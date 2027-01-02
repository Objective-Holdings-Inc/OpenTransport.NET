// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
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
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>One Kestrel host and the session WebSocket endpoint on it.</summary>
internal sealed class Loopback : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly WebSocketSessionHost _host;
    private readonly TimeSpan _pingInterval;
    private Task<WebSocketServerSession>? _pending;
    private int _disposed;

    private Loopback(
        WebApplication app,
        WebSocketSessionHost host,
        int port,
        ManualTimeProvider time,
        ManualTimeProvider silence,
        NamedTokens tokens,
        TimeSpan pingInterval
    )
    {
        _app = app;
        _host = host;
        Port = port;
        Time = time;
        Silence = silence;
        Tokens = tokens;
        _pingInterval = pingInterval;
    }

    internal int Port { get; }

    internal WebSocketSessionHost Host => _host;

    internal ManualTimeProvider Time { get; }

    internal ManualTimeProvider Silence { get; }

    internal NamedTokens Tokens { get; }

    internal TimeSpan PingInterval => _pingInterval;

    internal int TrackedSessions => _host.TrackedSessions;

    internal int ActiveSessions => _host.ActiveSessions;

    internal int LiveSessions => _host.LiveSessions;

    internal int CountBySubject(string subject, string issuer) =>
        _host.CountBySubject(subject, issuer);

    internal ValueTask DisposeHostAsync() => _host.DisposeAsync();

    internal ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    ) => _host.RevokeBySubjectAsync(subject, issuer, cancellationToken);

    /// <summary>Completes when the next request that held a place under the cap ends. Call it before the cause.</summary>
    internal Task NextRequestEnd()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.AfterRequestEnded = () =>
        {
            _host.AfterRequestEnded = null;
            ended.TrySetResult();
        };
        return ended.Task;
    }

    internal IAsyncEnumerable<WebSocketServerSession> AcceptAll() => _host.AcceptAsync();

    internal static async Task<Loopback> StartAsync(
        IOperationHandler? handler = null,
        bool takingSessions = true,
        TimeSpan? pingInterval = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        TransportGate? gate = null,
        Action<SessionPrincipal>? onCredentialRefreshed = null,
        Action<WebApplicationBuilder>? configure = null,
        Func<WebApplication, IEndpointRouteBuilder>? routeOn = null,
        int maxSessions = 64,
        bool allowAnonymous = false,
        int sessionBufferBytes = SessionLimits.SessionBufferedBytes,
        TimeSpan? rejudgeDeadline = null,
        Func<SessionHandlerScope>? scopeFactory = null,
        ICredentialValidator? validator = null,
        Task? holdAuthentication = null,
        IOpenTransportAuthorizer? authorizer = null,
        IOpenTransportRateLimiter? rateLimiter = null,
        TimeSpan? rateLimitTimeout = null,
        bool failureModeDeny = false,
        int fileMessageLimitBytes = SessionLimits.FileMessageLimitBytes
    )
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var silence = new ManualTimeProvider(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var ping = pingInterval ?? TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalSeconds);
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                EnvironmentName = "Development",
                ContentRootPath = AppContext.BaseDirectory,
            }
        );
        builder.Logging.ClearProviders();
        // One allowed-origin list for the harness: the clients send https://app.example (OT-SES-012).
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportCors();
        builder.WebHost.UseKestrel(kestrel =>
            kestrel.Listen(
                IPAddress.Loopback,
                0,
                listen =>
                {
                    if (gate is not null)
                    {
                        listen.Use(next =>
                            context =>
                            {
                                context.Transport = gate.Wrap(context.Transport);
                                return next(context);
                            }
                        );
                    }
                }
            )
        );
        configure?.Invoke(builder);
        var app = builder.Build();
        app.UseWebSockets();
        var options = new SessionOptions
        {
            TimeProvider = time,
            WebSocketPingInterval = ping,
            OnCredentialRefreshed = onCredentialRefreshed,
            AllowAnonymous = allowAnonymous,
            SessionBufferBytes = sessionBufferBytes,
            RejudgeDeadline =
                rejudgeDeadline ?? TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds),
            HoldAuthentication = holdAuthentication,
            Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance,
            RateLimiter = rateLimiter,
            RateLimitTimeout =
                rateLimitTimeout
                ?? TimeSpan.FromMilliseconds(SessionLimits.RateLimitTimeoutMilliseconds),
            FailureModeDeny = failureModeDeny,
            FileMessageLimitBytes = fileMessageLimitBytes,
        };
        var endpoints = routeOn?.Invoke(app) ?? app;
        var host = scopeFactory is null
            ? endpoints.MapOpenTransportWebSocket(
                "desk",
                options,
                validator ?? new FixtureValidator(),
                new DeskCatalog(),
                maxSessions,
                handler ?? new ItemHandler(),
                recordHubs
            )
            : endpoints.MapOpenTransportWebSocket(
                "desk",
                options,
                validator ?? new FixtureValidator(),
                new DeskCatalog(),
                maxSessions,
                scopeFactory
            );
        host.TakingSessions = takingSessions;
        host.SilenceClock = silence;
        WebSocketSessionConnector.SilenceClock = silence;
        try
        {
            await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var addresses = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>();
        if (addresses is null || addresses.Addresses.Count == 0)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Kestrel bound no address.");
        }

        var port = new Uri(addresses.Addresses.First()).Port;
        return new Loopback(app, host, port, time, silence, new NamedTokens("member"), ping);
    }

    internal async Task<Connected> OpenAsync()
    {
        var pending = AcceptServerAsync();
        var client = await ConnectClientAsync().Bound().ConfigureAwait(false);
        WebSocketServerSession server;
        try
        {
            server = await pending.Bound().ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
            throw;
        }

        try
        {
            using var handshake = new CancellationTokenSource(TestBounds.Limit);
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
            await server.DisposeAsync().Bound().ConfigureAwait(false);
            throw;
        }

        return new Connected(client, server);
    }

    internal Task<WebSocketServerSession> AcceptServerAsync()
    {
        _pending = AcceptCoreAsync();
        return _pending;
    }

    internal Task<WebSocketClientSession> ConnectClientAsync() =>
        WebSocketSessionConnector
            .ConnectAsync(
                Target("/desk-ws"),
                ClientOptions(),
                Tokens.Provide,
                [ProtocolTokens.MessagePack]
            )
            .Bound();

    internal async Task<int> StatusOfAsync(
        string pathAndQuery,
        bool offerProtocol = true,
        params KeyValuePair<string, string>[] headers
    )
    {
        using var tcp = new TcpClient();
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await tcp.ConnectAsync(IPAddress.Loopback, Port, bound.Token)
            .AsTask()
            .Within("upgrade connect")
            .ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var text = new StringBuilder();
        text.Append("GET ").Append(pathAndQuery).Append(" HTTP/1.1\r\n");
        text.Append("Host: 127.0.0.1:").Append(Port).Append("\r\n");
        text.Append("Upgrade: websocket\r\n");
        text.Append("Connection: Upgrade\r\n");
        text.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
        text.Append("Sec-WebSocket-Version: 13\r\n");
        if (offerProtocol)
        {
            text.Append("Sec-WebSocket-Protocol: ")
                .Append(ProtocolTokens.MessagePack)
                .Append("\r\n");
        }

        foreach (var header in headers)
        {
            text.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        text.Append("\r\n");
        var request = Encoding.ASCII.GetBytes(text.ToString());
        await stream.WriteAsync(request, bound.Token).Within("upgrade write").ConfigureAwait(false);
        var buffer = new byte[1024];
        var read = await stream
            .ReadAsync(buffer, bound.Token)
            .AsTask()
            .Within("upgrade status")
            .ConfigureAwait(false);
        if (read == 0)
        {
            throw new InvalidOperationException("The upgrade produced no status.");
        }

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

    internal SessionClientOptions ClientOptions() =>
        new()
        {
            TimeProvider = Time,
            CatalogVersion = "2.1",
            EnableAutoRefresh = false,
        };

    internal Uri Target(string pathAndQuery) => new($"ws://127.0.0.1:{Port}{pathAndQuery}");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        WebSocketSessionConnector.SilenceClock = TimeProvider.System;
        await _host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
        if (_pending is not null)
        {
            try
            {
                var session = await _pending.Within("accepted session").ConfigureAwait(false);
                await session
                    .DisposeAsync()
                    .Within("accepted session dispose")
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The accept ended because the host stopped.
            }
            catch (InvalidOperationException)
            {
                // The host stopped before a session was accepted.
            }
            catch (IOException)
            {
                // The connection ended while dispose joined the accept.
            }
            catch (TimeoutException)
            {
                // A timed-out accept is joined here so dispose does not leave the task.
            }
        }

        await _app.StopAsync().Within("kestrel stop").ConfigureAwait(false);
        await _app.DisposeAsync().Within("kestrel dispose").ConfigureAwait(false);
    }

    private async Task<WebSocketServerSession> AcceptCoreAsync()
    {
        await foreach (var session in _host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }
}

internal sealed class NamedTokens
{
    internal NamedTokens(string next) => Next = next;

    internal string Next { get; set; }

    internal ValueTask<string?> Provide(bool forceRefresh, CancellationToken cancellationToken)
    {
        _ = forceRefresh;
        _ = cancellationToken;
        return new ValueTask<string?>(Next);
    }
}

internal sealed class Connected : IAsyncDisposable
{
    private int _disposed;

    internal Connected(WebSocketClientSession client, WebSocketServerSession server)
    {
        Client = client;
        Server = server;
    }

    internal WebSocketClientSession Client { get; }

    internal WebSocketServerSession Server { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
        await Server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
    }
}
