using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class SessionScopeFactoryTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task ScopeFactory_RunsPostAuth_SkipsBadToken_HandlesAnonymous_AndDisposes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();

        // 1. Bad token never invokes scopeFactory.
        var badCalls = 0;
        var badPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.Json
        );
        await using (
            var badServer = new SessionServer(
                badPair.Server,
                new SessionOptions { TimeProvider = time },
                new FixtureValidator(),
                catalog,
                (_, _) =>
                {
                    Interlocked.Increment(ref badCalls);
                    return new ValueTask<SessionHandlerScope>(new SessionHandlerScope());
                }
            )
        )
        await using (
            var badClient = new SessionClient(
                badPair.Client,
                new SessionClientOptions
                {
                    TimeProvider = time,
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string>("refused")
            )
        )
        {
            badServer.Start();
            var refused = false;
            try
            {
                await badClient
                    .HandshakeAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(Wait)
                    .ConfigureAwait(false);
            }
            catch (SessionClosedException)
            {
                refused = true;
            }

            Expect.That(refused, "bad token handshake refused");
            Expect.That(Volatile.Read(ref badCalls) == 0, "scopeFactory must not run on bad token");
        }

        // 2. Valid token invokes scopeFactory with principal, transport, codec, and disposes on server dispose.
        SessionScopeContext? observed = null;
        var disposed = 0;
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            (ctx, _) =>
            {
                observed = ctx;
                return new ValueTask<SessionHandlerScope>(
                    new SessionHandlerScope(
                        owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                    )
                );
            }
        );
        await using (
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    TimeProvider = time,
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string>("member")
            )
        )
        {
            server.Start();
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                observed is not null
                    && observed.Principal?.Subject == "s1"
                    && observed.Transport == SessionTransportKind.WebSocket
                    && observed.Codec == SessionCodecKind.Json,
                "valid token scope context"
            );
            Expect.That(Volatile.Read(ref disposed) == 0, "scope alive before dispose");
        }

        await server.DisposeAsync().ConfigureAwait(false);
        Expect.That(Volatile.Read(ref disposed) == 1, $"scope disposed once ({disposed})");

        // 3. Anonymous session invokes scopeFactory with Principal == null.
        SessionScopeContext? anonObserved = null;
        var anonPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.Json
        );
        await using (
            var anonServer = new SessionServer(
                anonPair.Server,
                new SessionOptions { TimeProvider = time, AllowAnonymous = true },
                new FixtureValidator(),
                catalog,
                (ctx, _) =>
                {
                    anonObserved = ctx;
                    return new ValueTask<SessionHandlerScope>(new SessionHandlerScope());
                }
            )
        )
        await using (
            var anonClient = new SessionClient(
                anonPair.Client,
                new SessionClientOptions
                {
                    TimeProvider = time,
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                tokens: null
            )
        )
        {
            anonServer.Start();
            await anonClient
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                anonObserved is not null && anonObserved.Principal is null,
                "anonymous scope context has null principal"
            );
        }
    }

    [Test]
    public async Task ScopeFactory_NullThrowAndTimeout_FailClosedAndDisposeLateScope()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();

        // Null scope
        await AssertHandshakeFailsClosedAsync(
                time,
                catalog,
                static (_, _) => new ValueTask<SessionHandlerScope>((SessionHandlerScope)null!)
            )
            .ConfigureAwait(false);

        // Throwing scope
        await AssertHandshakeFailsClosedAsync(
                time,
                catalog,
                static (_, _) =>
                    ValueTask.FromException<SessionHandlerScope>(
                        new InvalidOperationException("boom")
                    )
            )
            .ConfigureAwait(false);

        // Timeout with late completion disposes the late scope.
        var lateEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var lateRelease = new TaskCompletionSource<SessionHandlerScope>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var lateDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var timeoutPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.Json
        );
        await using var timeoutServer = new SessionServer(
            timeoutPair.Server,
            new SessionOptions
            {
                TimeProvider = time,
                HandshakeTimeout = TimeSpan.FromSeconds(1),
            },
            new FixtureValidator(),
            catalog,
            (_, _) =>
            {
                lateEntered.TrySetResult();
                return new ValueTask<SessionHandlerScope>(lateRelease.Task);
            }
        );
        await using var timeoutClient = new SessionClient(
            timeoutPair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        timeoutServer.Start();
        var handshakeTask = timeoutClient.HandshakeAsync(CancellationToken.None).AsTask();
        await lateEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(2));
        await timeoutPair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            timeoutServer.CloseCode == SessionCloseCode.InternalError,
            $"timeout close code {timeoutServer.CloseCode}"
        );
        try
        {
            await handshakeTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Expected.
        }

        lateRelease.TrySetResult(
            new SessionHandlerScope(owner: new TrackingOwner(() => lateDisposed.TrySetResult()))
        );
        await lateDisposed.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task OnCredentialRefreshed_RunsOnRefresh_AndFailureClosesInternalErrorAfterRejudge()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();
        var events = new List<string>();
        var tokenIndex = 0;
        var shouldThrow = false;
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            (_, _) =>
                new ValueTask<SessionHandlerScope>(
                    new SessionHandlerScope
                    {
                        OnCredentialRefreshed = (ctx, _) =>
                        {
                            events.Add("refresh:" + string.Join(",", ctx.Principal?.Roles ?? []));
                            if (shouldThrow)
                            {
                                return ValueTask.FromException(
                                    new InvalidOperationException("refresh-boom")
                                );
                            }

                            return ValueTask.CompletedTask;
                        },
                    }
                )
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                var current = Interlocked.Increment(ref tokenIndex);
                return new ValueTask<string>(
                    current == 1 ? "member"
                    : current == 2 ? "member-promoted"
                    : "member-demoted"
                );
            }
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(10));
        _ = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            events.Count == 1 && events[0] == "refresh:member,admin",
            "refresh hook events: " + string.Join(";", events)
        );

        shouldThrow = true;
        time.Advance(TimeSpan.FromSeconds(10));
        _ = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            server.CloseCode == SessionCloseCode.InternalError,
            $"throwing refresh hook close code {server.CloseCode}"
        );
    }

    [Test]
    public async Task OnCredentialRefreshed_HungHookTimesOutAndStillClosesInternalError()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();
        var hookEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var neverEnds = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var tokenIndex = 0;
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                TimeProvider = time,
                RefreshValidationDeadline = TimeSpan.FromSeconds(2),
            },
            new FixtureValidator(),
            catalog,
            (_, _) =>
                new ValueTask<SessionHandlerScope>(
                    new SessionHandlerScope
                    {
                        OnCredentialRefreshed = async (_, _) =>
                        {
                            hookEntered.TrySetResult();
                            await neverEnds.Task.ConfigureAwait(false);
                        },
                    }
                )
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            (_, _) =>
                new ValueTask<string>(
                    Interlocked.Increment(ref tokenIndex) == 1 ? "member" : "member-demoted"
                )
        );
        server.Start();
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(10));
        _ = await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await hookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(3));
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            server.CloseCode == SessionCloseCode.InternalError,
            $"hung refresh hook close code {server.CloseCode}"
        );
    }

    [Test]
    public async Task RevokedDuringHandshake_StillClosesAuthExpiredWhenOwnerDisposeThrows()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();
        var scopeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var scopeRelease = new TaskCompletionSource<SessionHandlerScope>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            (_, _) =>
            {
                scopeEntered.TrySetResult();
                return new ValueTask<SessionHandlerScope>(scopeRelease.Task);
            }
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        server.Start();
        var handshakeTask = client.HandshakeAsync(CancellationToken.None).AsTask();
        await scopeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(server.TryMarkRevokedOrPending("s1", FixtureValidator.Issuer) == false, "pending");
        scopeRelease.TrySetResult(
            new SessionHandlerScope(owner: new ThrowingOwner())
        );
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            server.CloseCode == SessionCloseCode.AuthExpired,
            $"expected AuthExpired even when owner dispose throws, got {server.CloseCode}"
        );
        try
        {
            await handshakeTask.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Expected.
        }
    }

    private sealed class ThrowingOwner : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new InvalidOperationException("dispose-boom"));
    }

    private static async Task AssertHandshakeFailsClosedAsync(
        ManualTimeProvider time,
        IOperationCatalog catalog,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory
    )
    {
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            scopeFactory
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("member")
        );
        server.Start();
        var failed = false;
        try
        {
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            failed = true;
        }

        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(failed, "handshake must fail");
        Expect.That(
            server.CloseCode == SessionCloseCode.InternalError,
            $"expected InternalError, got {server.CloseCode}"
        );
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
