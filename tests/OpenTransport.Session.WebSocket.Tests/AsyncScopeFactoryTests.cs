using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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

    [Test]
    public async Task SyncScopeFactory_RunsItsRefreshHook()
    {
        var refreshed = new TaskCompletionSource<SessionScopeContext>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var host = app.MapOpenTransportWebSocket(
            "desk",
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
                }
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var accept = AcceptOneAsync(host);
            var tokens = new NamedTokens("member");
            var client = await ConnectAsync(app, time, tokens).ConfigureAwait(false);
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
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task HungScopeFactory_DoesNotHoldUpSessionOrHostDisposal()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<SessionHandlerScope>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var host = app.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            8,
            (_, _) =>
            {
                entered.TrySetResult();
                return new ValueTask<SessionHandlerScope>(never.Task);
            }
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var accept = AcceptOneAsync(host);
            var client = await ConnectAsync(app, time, new NamedTokens("member"))
                .ConfigureAwait(false);
            await using (client)
            {
                var server = await accept.Bound().ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                var handshake = client.Client.HandshakeAsync(cts.Token).AsTask();
                await entered.Task.Bound().ConfigureAwait(false);
                await server.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
                // The handshake fails; which failure depends on how far the teardown got.
                _ = await Task.WhenAny(handshake).Bound().ConfigureAwait(false);
                _ = handshake.Exception;
                Expect.That(
                    !handshake.IsCompletedSuccessfully || client.Client.CloseCode is not null,
                    "the handshake succeeded"
                );
            }
        }
        finally
        {
            await host.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
            await app.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments("throws", 7)]
    [Arguments("null", 9)]
    [Arguments("attach", 10)]
    [Arguments("hubs", 14)]
    [Arguments("throwing-key", 14)]
    public async Task ScopeFault_AtTheHandshake_IsLogged_AndItsTextStaysOffTheWire(
        string fault,
        int eventId
    )
    {
        var thrown = new InvalidOperationException("secret-scope-detail");
        using var logs = new ScopeLogs();
        await WithLoggedHostAsync(
                logs,
                new SessionOptions { TimeProvider = NewTime() },
                (_, _) =>
                    fault switch
                    {
                        "throws" => ValueTask.FromException<SessionHandlerScope>(thrown),
                        "null" => new ValueTask<SessionHandlerScope>((SessionHandlerScope)null!),
                        "hubs" => new ValueTask<SessionHandlerScope>(
                            new SessionHandlerScope(recordHubs: [null!])
                        ),
                        "throwing-key" => new ValueTask<SessionHandlerScope>(
                            new SessionHandlerScope(recordHubs: [new ThrowingKeyRecordHub(thrown)])
                        ),
                        _ => new ValueTask<SessionHandlerScope>(
                            new SessionHandlerScope(attach: _ => throw thrown)
                        ),
                    },
                async (host, client, tokens, cancellationToken) =>
                {
                    _ = host;
                    _ = tokens;
                    await ExpectRefusedAsync(client, cancellationToken).ConfigureAwait(false);
                    var logged = await logs.WhenLogged(eventId).Bound().ConfigureAwait(false);
                    Expect.That(
                        ReferenceEquals(logged, fault is "null" or "hubs" ? null : thrown),
                        $"logged exception: {logged}"
                    );
                }
            )
            .ConfigureAwait(false);
        logs.ExpectErrors(eventId);
    }

    [Test]
    public async Task ScopeFactoryTimeout_AndItsFailedLateDisposal_AreLogged()
    {
        var time = NewTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new ScopeLogs();
        await WithLoggedHostAsync(
                logs,
                new SessionOptions
                {
                    TimeProvider = time,
                    HandshakeTimeout = TimeSpan.FromSeconds(1),
                },
                async (_, _) =>
                {
                    entered.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                    return new SessionHandlerScope(owner: new ThrowingOwner());
                },
                async (host, client, tokens, cancellationToken) =>
                {
                    _ = host;
                    _ = tokens;
                    var refused = ExpectRefusedAsync(client, cancellationToken);
                    await entered.Task.Bound().ConfigureAwait(false);
                    time.Advance(TimeSpan.FromSeconds(2));
                    await refused.Bound().ConfigureAwait(false);
                    _ = await logs.WhenLogged(8).Bound().ConfigureAwait(false);
                    release.SetResult();
                    var late = await logs.WhenLogged(13).Bound().ConfigureAwait(false);
                    Expect.That(late?.Message == "dispose-boom", $"late disposal: {late}");
                }
            )
            .ConfigureAwait(false);
        logs.ExpectErrors(8, 13);
    }

    [Test]
    public async Task ThrowingRefreshHook_IsLogged()
    {
        var time = NewTime();
        var thrown = new InvalidOperationException("secret-scope-detail");
        using var logs = new ScopeLogs();
        await WithLoggedHostAsync(
                logs,
                new SessionOptions { TimeProvider = time },
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope
                        {
                            OnCredentialRefreshed = (_, _) => ValueTask.FromException(thrown),
                        }
                    ),
                async (host, client, tokens, cancellationToken) =>
                {
                    _ = host;
                    await RefreshAsync(client, time, tokens, cancellationToken)
                        .ConfigureAwait(false);
                    var logged = await logs.WhenLogged(11).Bound().ConfigureAwait(false);
                    Expect.That(ReferenceEquals(logged, thrown), $"logged exception: {logged}");
                    await ExpectInternalErrorAsync(client).ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
        logs.ExpectErrors(11);
    }

    [Test]
    public async Task RefreshHookTimeout_AndItsFailedLateDisposal_AreLogged()
    {
        var time = NewTime();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new ScopeLogs();
        await WithLoggedHostAsync(
                logs,
                new SessionOptions { TimeProvider = time },
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(owner: new ThrowingOwner())
                        {
                            OnCredentialRefreshed = async (_, _) =>
                            {
                                entered.TrySetResult();
                                await release.Task.ConfigureAwait(false);
                            },
                        }
                    ),
                async (host, client, tokens, cancellationToken) =>
                {
                    var accept = AcceptOneAsync(host);
                    await RefreshAsync(client, time, tokens, cancellationToken)
                        .ConfigureAwait(false);
                    var server = await accept.Bound().ConfigureAwait(false);
                    await entered.Task.Bound().ConfigureAwait(false);
                    time.Advance(TimeSpan.FromSeconds(11));
                    _ = await logs.WhenLogged(12).Bound().ConfigureAwait(false);
                    await ExpectInternalErrorAsync(client).ConfigureAwait(false);
                    // Disposed while the hook still runs, so the scope is disposed after it.
                    await server.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
                    release.SetResult();
                    var late = await logs.WhenLogged(13).Bound().ConfigureAwait(false);
                    Expect.That(late?.Message == "dispose-boom", $"late disposal: {late}");
                }
            )
            .ConfigureAwait(false);
        logs.ExpectErrors(12, 13);
    }

    [Test]
    public async Task ThrowingTransportDispose_StillDisposesThePostAuthScope()
    {
        var disposed = 0;
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebSocket,
            SessionCodecKind.MessagePack
        );
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            (_, _) =>
                new ValueTask<SessionHandlerScope>(
                    new SessionHandlerScope(
                        owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                    )
                )
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        await client.HandshakeAsync(CancellationToken.None).AsTask().Bound().ConfigureAwait(false);

        // The silence clock's timer makes the disposal of this transport throw.
        using var raw = new MemoryStream();
        await using var wire = WebSocketWire.Create(
            raw,
            isServer: true,
            ProtocolTokens.MessagePack,
            owner: null
        );
        var duplex = WebSocketDuplex.ForServer(
            wire,
            SessionCodecKind.MessagePack,
            TimeProvider.System,
            TimeSpan.FromSeconds(1),
            new ThrowingDisposeClock(),
            pingInterval: null,
            SessionLimits.SessionBufferedBytes
        );
        await using var session = new WebSocketServerSession(server, duplex, static _ => { });

        var surfaced = false;
        try
        {
            await session.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == "timer-dispose-boom")
        {
            surfaced = true;
        }

        Expect.That(surfaced, "the transport's disposal failure must surface");
        Expect.That(Volatile.Read(ref disposed) == 1, $"scope disposals {disposed}");
    }

    private static ManualTimeProvider NewTime() =>
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    // One Kestrel host with the log capture, and one connected client that has not said HELLO yet.
    private static async Task WithLoggedHostAsync(
        ScopeLogs logs,
        SessionOptions options,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
        Func<
            WebSocketSessionHost,
            WebSocketClientSession,
            NamedTokens,
            CancellationToken,
            Task
        > drive
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebSockets();
        var host = app.MapOpenTransportWebSocket(
            "desk",
            options,
            new FixtureValidator(),
            new DeskCatalog(),
            8,
            scopeFactory
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var tokens = new NamedTokens("member");
            var client = await ConnectAsync(app, (ManualTimeProvider)options.TimeProvider, tokens)
                .ConfigureAwait(false);
            await using (client)
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await drive(host, client, tokens, cts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            await host.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
            await app.DisposeAsync().AsTask().Bound().ConfigureAwait(false);
        }
    }

    private static async Task ExpectRefusedAsync(
        WebSocketClientSession client,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await client.Client.HandshakeAsync(cancellationToken).Bound().ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            Expect.That(
                !ex.ToString().Contains("secret-scope-detail", StringComparison.Ordinal),
                "the exception text reached the peer"
            );
            Expect.That(
                ex.Problem is null && ex.CloseCode == SessionCloseCode.InternalError,
                $"handshake threw {ex}"
            );
        }

        await ExpectInternalErrorAsync(client).ConfigureAwait(false);
    }

    private static async Task ExpectInternalErrorAsync(WebSocketClientSession client)
    {
        await client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.InternalError,
            $"close code {client.Client.CloseCode}"
        );
    }

    private static async Task RefreshAsync(
        WebSocketClientSession client,
        ManualTimeProvider time,
        NamedTokens tokens,
        CancellationToken cancellationToken
    )
    {
        await client.Client.HandshakeAsync(cancellationToken).Bound().ConfigureAwait(false);
        // The renewed credential must expire later than the current one (OT-SES-252) and carry a
        // new token (OT-SES-258).
        time.Advance(TimeSpan.FromSeconds(10));
        tokens.Next = "member-renewed";
        _ = await client
            .Client.RefreshAuthenticationAsync(cancellationToken)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
    }

    private static Task<WebSocketClientSession> ConnectAsync(
        WebApplication app,
        ManualTimeProvider time,
        NamedTokens tokens
    )
    {
        var addresses = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!;
        var port = new Uri(addresses.Addresses.First()).Port;
        return WebSocketSessionConnector
            .ConnectAsync(
                new Uri($"ws://127.0.0.1:{port}/desk-ws"),
                new SessionClientOptions
                {
                    TimeProvider = time,
                    CatalogVersion = new DeskCatalog().Version,
                    EnableAutoRefresh = false,
                },
                tokens.Provide,
                [ProtocolTokens.MessagePack]
            )
            .Bound();
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(WebSocketSessionHost host)
    {
        await foreach (var session in host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("No session accepted.");
    }

    private sealed class ThrowingDisposeClock : TimeProvider
    {
        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => new ThrowingDisposeTimer();

        private sealed class ThrowingDisposeTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() =>
                ValueTask.FromException(new InvalidOperationException("timer-dispose-boom"));
        }
    }

    // Never opened: the server refuses the list it is part of.
    private sealed class ThrowingKeyRecordHub(InvalidOperationException fault) : IRecordHub
    {
        public string OperationKey => throw fault;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public bool MayRead(Guid id, SessionPrincipal principal) => false;
    }

    private sealed class ThrowingOwner : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new InvalidOperationException("dispose-boom"));
    }

    // The session scope events (EventIds 7 to 14) of the WebSocket host.
    private sealed class ScopeLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, int EventId)> _events = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<Exception?>> _waits = new();

        public ILogger CreateLogger(string categoryName) =>
            new Logger(
                this,
                string.Equals(
                    categoryName,
                    "OpenTransport.Session.WebSocket",
                    StringComparison.Ordinal
                )
            );

        public void Dispose() { }

        internal Task<Exception?> WhenLogged(int eventId) => Wait(eventId).Task;

        internal void ExpectErrors(params int[] eventIds)
        {
            List<(LogLevel Level, int EventId)> events = [.. _events];
            Expect.That(
                events.SequenceEqual(eventIds.Select(id => (LogLevel.Error, id))),
                "scope events: " + string.Join(",", events)
            );
        }

        private TaskCompletionSource<Exception?> Wait(int eventId) =>
            _waits.GetOrAdd(
                eventId,
                static _ => new TaskCompletionSource<Exception?>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )
            );

        private sealed class Logger(ScopeLogs owner, bool watched) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (watched && eventId.Id is >= 7 and <= 14)
                {
                    owner._events.Enqueue((logLevel, eventId.Id));
                    owner.Wait(eventId.Id).TrySetResult(exception);
                }
            }
        }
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
