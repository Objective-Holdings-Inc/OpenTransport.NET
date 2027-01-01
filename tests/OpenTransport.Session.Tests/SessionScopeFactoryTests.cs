using System;
using System.Collections;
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
                static (_, _) => new ValueTask<string?>("refused")
            )
        )
        {
            badServer.Start();
            var threwClosed = false;
            try
            {
                await badClient
                    .HandshakeAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(Wait)
                    .ConfigureAwait(false);
            }
            catch (HandshakeFailedException ex)
            {
                threwClosed = true;
                Expect.That(
                    ex.Problem is { Status: 401, Detail: null }
                        && string.Equals(
                            ex.Problem.Type,
                            ProblemCodes.TypePrefix + "unauthenticated",
                            StringComparison.Ordinal
                        ),
                    $"bad token handshake threw {ex}"
                );
            }

            await badPair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                badServer.CloseCode == SessionCloseCode.Unauthenticated,
                $"bad token server close code {badServer.CloseCode}"
            );
            Expect.That(threwClosed, "bad token handshake refused");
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
                static (_, _) => new ValueTask<string?>("member")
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
        var lateRelease = new TaskCompletionSource(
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
            new SessionOptions { TimeProvider = time, HandshakeTimeout = TimeSpan.FromSeconds(1) },
            new FixtureValidator(),
            catalog,
            async (_, _) =>
            {
                lateEntered.TrySetResult();
                await lateRelease.Task.ConfigureAwait(false);
                return new SessionHandlerScope(
                    owner: new TrackingOwner(() => lateDisposed.TrySetResult())
                );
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
            static (_, _) => new ValueTask<string?>("member")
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
            Expect.That(false, "timeout handshake should have failed");
        }
        catch (HandshakeFailedException ex)
        {
            Expect.That(
                ex.Problem is null && ex.CloseCode == SessionCloseCode.InternalError,
                $"timeout handshake threw {ex}"
            );
        }

        lateRelease.TrySetResult();
        await lateDisposed.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task OnCredentialRefreshed_RunsOnRefresh_AndFailureClosesInternalErrorAfterRejudge()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var catalog = new DeskCatalog();
        var events = new List<string>();
        var hookRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                            hookRan.TrySetResult();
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
                return new ValueTask<string?>(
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
        await hookRan.Task.WaitAsync(Wait).ConfigureAwait(false);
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
                new ValueTask<string?>(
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
        var scopeRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var disposeThrew = false;
        var disposingServer = false;
        try
        {
            await using var server = new SessionServer(
                pair.Server,
                new SessionOptions { TimeProvider = time },
                new FixtureValidator(),
                catalog,
                async (_, _) =>
                {
                    scopeEntered.TrySetResult();
                    await scopeRelease.Task.ConfigureAwait(false);
                    return new SessionHandlerScope(owner: new ThrowingOwner());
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
                    static (_, _) => new ValueTask<string?>("member")
                )
            )
            {
                server.Start();
                var handshakeTask = client.HandshakeAsync(CancellationToken.None).AsTask();
                await scopeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
                Expect.That(
                    server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER) == false,
                    "pending"
                );
                scopeRelease.TrySetResult();
                await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
                Expect.That(
                    server.CloseCode == SessionCloseCode.AuthExpired,
                    $"expected AuthExpired even when owner dispose throws, got {server.CloseCode}"
                );
                var threwClosed = false;
                try
                {
                    await handshakeTask.WaitAsync(Wait).ConfigureAwait(false);
                }
                catch (HandshakeFailedException ex)
                {
                    threwClosed = true;
                    Expect.That(
                        ex.Problem is null && ex.CloseCode == SessionCloseCode.AuthExpired,
                        $"revoked handshake threw {ex}"
                    );
                }

                Expect.That(threwClosed, "client handshake must end closed");
            }

            disposingServer = true;
        }
        catch (InvalidOperationException ex) when (disposingServer && ex.Message == "dispose-boom")
        {
            disposeThrew = true;
        }

        Expect.That(disposeThrew, "owner dispose exception must surface rather than be swallowed");
    }

    [Test]
    public async Task DisposeAsync_ReturnsWhileTheScopeFactoryNeverCompletes()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<SessionHandlerScope>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            (_, _) =>
            {
                entered.TrySetResult();
                return new ValueTask<SessionHandlerScope>(never.Task);
            }
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(false, "disposed handshake should have failed");
        }
        catch (HandshakeFailedException)
        {
            // Expected: server closed while scope factory was pending.
        }
    }

    [Test]
    public async Task SlowRefreshHook_DoesNotDelayTheRejudgeOfADemotedPrincipal()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-demoted")
            .ConfigureAwait(false);
        var ready = session
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var channel = await session.OpenAsync("v1/items/client").ConfigureAwait(false);
        await channel
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel is not ready");

        await session.RefreshAsync().ConfigureAwait(false);

        // The hook is still held: the stream is cut without it.
        var cut = await channel
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            cut.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        release.TrySetResult();
    }

    [Test]
    public async Task NewCall_WaitsForTheRefreshHook()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-renewed")
            .ConfigureAwait(false);
        await session.RefreshAsync().ConfigureAwait(false);
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var joining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Server.BeforeLiveJoin = () => joining.TrySetResult();
        _ = await session.OpenAsync("v1/echo").ConfigureAwait(false);
        await joining.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectPendingAsync(
                session.Handler.Entered.Task,
                "the call ran during the refresh hook"
            )
            .ConfigureAwait(false);

        release.TrySetResult();
        await session.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task TimedOutRefreshHook_KeepsTheScopeUntilTheHookFinishes()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-renewed")
            .ConfigureAwait(false);
        await session.RefreshAsync().ConfigureAwait(false);
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        session.Time.Advance(TimeSpan.FromSeconds(11));
        await session.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);

        await session.Server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!session.ScopeDisposed.Task.IsCompleted, "scope disposed under a running hook");

        release.TrySetResult();
        await session.ScopeDisposed.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task FailedRefreshedWrite_ClosesBeforeHeldCallsAndPatchesAreReleased()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 1);
        await using var harness = SessionHarness.Create(recordHubs: [hub]);
        harness.Server.UseScopeRefresh((_, _) => ValueTask.CompletedTask);
        harness.Server.Start();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var record = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        var opened = await harness.ReadStreamAsync(record).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(opened is { Type: FrameType.Message }, $"got {opened?.Type}");

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var joining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () => joining.TrySetResult();
        hub.ApplyEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.OpenGetAsync().ConfigureAwait(false);
        await joining.Task.WaitAsync(Wait).ConfigureAwait(false);
        await LongLivedTests
            .WriteMessageAsync(record, LongLivedTests.Patch(null, 2))
            .ConfigureAwait(false);
        await ExpectPendingAsync(hub.ApplyEntered.Task, "the patch ran during the refresh")
            .ConfigureAwait(false);

        // Read where the held work is released, so the order does not depend on the thread pool.
        var codeAtRelease = new TaskCompletionSource<SessionCloseCode?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeReleaseScopeRefreshHold = () =>
            codeAtRelease.TrySetResult(harness.Server.CloseCode);

        // The REFRESHED write fails with a cancellation that is not the session's own.
        write.SetException(new OperationCanceledException("refreshed-write-failed"));
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
        await harness.Server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        var releasedWith = await codeAtRelease.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            releasedWith == SessionCloseCode.ProtocolViolation,
            $"close code when the held work was released: {releasedWith}"
        );
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "the held call ran");
        Expect.That(hub.Applied == 0 && !hub.ApplyEntered.Task.IsCompleted, "the patch ran");
    }

    [Test]
    public async Task CancelledRunDuringAHeldRefresh_ClosesDoneAndRunsNothingHeld()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 1);
        await using var harness = SessionHarness.Create(recordHubs: [hub]);
        harness.Server.UseScopeRefresh(
            async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        );
        using var runCts = new CancellationTokenSource();
        var run = harness.Server.RunAsync(runCts.Token);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var record = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        var opened = await harness.ReadStreamAsync(record).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(opened is { Type: FrameType.Message }, $"got {opened?.Type}");

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var joining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () => joining.TrySetResult();
        hub.ApplyEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.OpenGetAsync().ConfigureAwait(false);
        await joining.Task.WaitAsync(Wait).ConfigureAwait(false);
        await LongLivedTests
            .WriteMessageAsync(record, LongLivedTests.Patch(null, 2))
            .ConfigureAwait(false);
        await ExpectPendingAsync(hub.ApplyEntered.Task, "the patch ran during the refresh")
            .ConfigureAwait(false);

        await runCts.CancelAsync().ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.Done).ConfigureAwait(false);
        await run.WaitAsync(Wait).ConfigureAwait(false);
        release.SetResult();
        await harness.Server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "the held call ran");
        Expect.That(hub.Applied == 0 && !hub.ApplyEntered.Task.IsCompleted, "the patch ran");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordPatch_WaitsForTheRefreshHook(bool hookFails)
    {
        var state = "initial";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var board = new BoardHub(SessionCodecKind.MessagePack);
        board.Seed(BoardHub.PlanId, "Plan", 1);
        var hub = new ObservingRecordHub(board, () => Volatile.Read(ref state));
        await using var harness = SessionHarness.Create(recordHubs: [hub]);
        harness.Server.UseScopeRefresh(
            async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                Volatile.Write(ref state, "refreshed");
            }
        );
        harness.Server.Start();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var record = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        var opened = await harness.ReadStreamAsync(record).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(opened is { Type: FrameType.Message }, $"got {opened?.Type}");

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await LongLivedTests
            .WriteMessageAsync(record, LongLivedTests.Patch(null, 2))
            .ConfigureAwait(false);
        await ExpectPendingAsync(hub.Applying.Task, "the patch ran during the refresh hook")
            .ConfigureAwait(false);

        if (hookFails)
        {
            release.SetException(new InvalidOperationException("hook-boom"));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            await harness.Server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(!hub.Applying.Task.IsCompleted, "the patch ran after a failed hook");
        }
        else
        {
            release.SetResult();
            var seen = await hub.Applying.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(seen == "refreshed", $"the patch saw {seen} state");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientChannelOpen_WaitsForTheRefreshHook(bool hookFails)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.Create();
        harness.Server.UseScopeRefresh(
            async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        );
        harness.Server.Start();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        await ExpectPendingAsync(ready, "the channel opened during the refresh hook")
            .ConfigureAwait(false);

        if (hookFails)
        {
            release.SetException(new InvalidOperationException("hook-boom"));
        }
        else
        {
            release.SetResult();
        }

        var isReady = await ready.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(isReady != hookFails, $"channel ready {isReady}, hook failed {hookFails}");
    }

    [Test]
    public async Task ThrowingAttach_ClosesInternalErrorAndDisposesOnce()
    {
        var disposed = 0;
        var reports = new FaultReports();
        var fault = new InvalidOperationException("attach-boom");
        var code = await RefusedHandshakeAsync(
                new SessionOptions { OnSessionScopeFault = reports.Add },
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed)),
                            attach: _ => throw fault
                        )
                    )
            )
            .ConfigureAwait(false);
        Expect.That(code == SessionCloseCode.InternalError, $"close code {code}");
        Expect.That(Volatile.Read(ref disposed) == 1, $"disposals {disposed}");
        reports.ExpectOne(SessionScopeFaultKind.AttachFailed, fault);
    }

    [Test]
    [Arguments("null-item")]
    [Arguments("empty-key")]
    [Arguments("duplicate-key")]
    [Arguments("throwing-key")]
    [Arguments("throwing-enumeration")]
    public async Task InvalidRecordHubs_CloseInternalErrorAndDisposeOnce(string shape)
    {
        var disposed = 0;
        var reports = new FaultReports();
        var fault = new InvalidOperationException("hubs-boom");
        var hubs = InvalidHubs(shape, fault);
        var code = await RefusedHandshakeAsync(
                new SessionOptions { OnSessionScopeFault = reports.Add },
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            recordHubs: hubs,
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                        )
                    )
            )
            .ConfigureAwait(false);
        Expect.That(code == SessionCloseCode.InternalError, $"close code {code}");
        Expect.That(Volatile.Read(ref disposed) == 1, $"disposals {disposed}");
        reports.ExpectOne(
            SessionScopeFaultKind.InvalidRecordHubs,
            shape.StartsWith("throwing-", StringComparison.Ordinal) ? fault : null
        );
    }

    [Test]
    [Arguments("factory")]
    [Arguments("null")]
    [Arguments("attach")]
    [Arguments("null-item")]
    public async Task ThrowingFaultReport_AtTheHandshake_StillClosesInternalErrorAndDisposes(
        string fault
    )
    {
        var disposed = 0;
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { OnSessionScopeFault = ThrowingReport },
            new FixtureValidator(),
            new DeskCatalog(),
            (_, _) =>
                fault switch
                {
                    "factory" => ValueTask.FromException<SessionHandlerScope>(
                        new InvalidOperationException("factory-boom")
                    ),
                    "null" => new ValueTask<SessionHandlerScope>((SessionHandlerScope)null!),
                    "attach" => new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed)),
                            attach: _ => throw new InvalidOperationException("attach-boom")
                        )
                    ),
                    _ => new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            recordHubs: InvalidHubs(fault),
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                        )
                    ),
                }
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        try
        {
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(false, "scope fault handshake should have failed");
        }
        catch (HandshakeFailedException ex)
        {
            Expect.That(
                ex.Problem is null && ex.CloseCode == SessionCloseCode.InternalError,
                $"scope fault handshake threw {ex}"
            );
        }

        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await ExpectReportFailureAsync(server.DisposeAsync().AsTask()).ConfigureAwait(false);
        Expect.That(
            server.CloseCode == SessionCloseCode.InternalError,
            $"close code {server.CloseCode}"
        );
        var expected = fault is "factory" or "null" ? 0 : 1;
        Expect.That(Volatile.Read(ref disposed) == expected, $"disposals {disposed}");
    }

    [Test]
    public async Task ThrowingFaultReport_OnARefreshHookFault_StillClosesInternalError()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-renewed", ThrowingReport)
            .ConfigureAwait(false);
        await session.RefreshAsync().ConfigureAwait(false);
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        release.SetException(new InvalidOperationException("hook-boom"));
        await session.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectReportFailureAsync(session.Server.DisposeAsync().AsTask())
            .ConfigureAwait(false);
        Expect.That(
            session.Server.CloseCode == SessionCloseCode.InternalError,
            $"close code {session.Server.CloseCode}"
        );
        Expect.That(session.ScopeDisposed.Task.IsCompleted, "the scope is not disposed");
    }

    [Test]
    public async Task ThrowingFaultReport_OnALateDisposal_StillDisposesTheTokenSource()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                TimeProvider = time,
                HandshakeTimeout = TimeSpan.FromSeconds(1),
                OnSessionScopeFault = ThrowingReport,
            },
            new FixtureValidator(),
            new DeskCatalog(),
            async (_, token) =>
            {
                entered.TrySetResult(token);
                await release.Task.ConfigureAwait(false);
                return new SessionHandlerScope(owner: new ThrowingOwner());
            }
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        var factoryToken = await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(2));
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await ExpectReportFailureAsync(server.DisposeAsync().AsTask()).ConfigureAwait(false);
        Expect.That(
            server.CloseCode == SessionCloseCode.InternalError,
            $"close code {server.CloseCode}"
        );

        release.SetResult();
        await ExpectReportFailureAsync(server.LateScopeDisposal!).ConfigureAwait(false);
        var sourceDisposed = false;
        try
        {
            _ = factoryToken.WaitHandle;
        }
        catch (ObjectDisposedException)
        {
            sourceDisposed = true;
        }

        Expect.That(sourceDisposed, "the factory's token source is not disposed");
        _ = await Task.WhenAny(handshake).WaitAsync(Wait).ConfigureAwait(false);
        _ = handshake.Exception;
    }

    [Test]
    public async Task CredentialExpiringDuringTheScopeFactory_IsRefusedAndDisposesOnce()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var disposed = 0;
        var code = await RefusedHandshakeAsync(
                // The handshake budget outlasts the 300 s credential of "member".
                new SessionOptions
                {
                    TimeProvider = time,
                    HandshakeTimeout = TimeSpan.FromHours(1),
                },
                (_, _) =>
                {
                    time.Advance(TimeSpan.FromSeconds(301));
                    return new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            owner: new TrackingOwner(() => Interlocked.Increment(ref disposed))
                        )
                    );
                }
            )
            .ConfigureAwait(false);
        Expect.That(code == SessionCloseCode.Unauthenticated, $"close code {code}");
        Expect.That(Volatile.Read(ref disposed) == 1, $"disposals {disposed}");
    }

    [Test]
    public async Task RevokedBeforeTheScopeFactory_ClosesAuthExpiredWithoutCallingIt()
    {
        var calls = 0;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var code = await RefusedHandshakeAsync(
                new SessionOptions { HoldAuthentication = hold.Task },
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return new ValueTask<SessionHandlerScope>(new SessionHandlerScope());
                },
                server =>
                {
                    Expect.That(
                        !server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER),
                        "the revocation is pending"
                    );
                    hold.SetResult();
                }
            )
            .ConfigureAwait(false);
        Expect.That(code == SessionCloseCode.AuthExpired, $"close code {code}");
        Expect.That(Volatile.Read(ref calls) == 0, $"scope factory calls {calls}");
    }

    [Test]
    public async Task OnSessionScopeFault_ReportsAThrowingAndAnEmptyFactory()
    {
        var thrown = new FaultReports();
        var fault = new InvalidOperationException("factory-boom");
        _ = await RefusedHandshakeAsync(
                new SessionOptions { OnSessionScopeFault = thrown.Add },
                (_, _) => ValueTask.FromException<SessionHandlerScope>(fault)
            )
            .ConfigureAwait(false);
        thrown.ExpectOne(SessionScopeFaultKind.FactoryFailed, fault);

        var empty = new FaultReports();
        _ = await RefusedHandshakeAsync(
                new SessionOptions { OnSessionScopeFault = empty.Add },
                static (_, _) => new ValueTask<SessionHandlerScope>((SessionHandlerScope)null!)
            )
            .ConfigureAwait(false);
        empty.ExpectOne(SessionScopeFaultKind.FactoryReturnedNull, null);
    }

    [Test]
    public async Task OnSessionScopeFault_ReportsAFactoryTimeoutAndItsFailedLateDisposal()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var reports = new FaultReports();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                TimeProvider = time,
                HandshakeTimeout = TimeSpan.FromSeconds(1),
                OnSessionScopeFault = reports.Add,
            },
            new FixtureValidator(),
            new DeskCatalog(),
            async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return new SessionHandlerScope(owner: new ThrowingOwner());
            }
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(2));
        _ = await reports
            .WhenReported(SessionScopeFaultKind.FactoryTimedOut)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        reports.ExpectOne(SessionScopeFaultKind.FactoryTimedOut, null);

        release.SetResult();
        var late = await reports
            .WhenReported(SessionScopeFaultKind.LateDisposalFailed)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(late?.Message == "dispose-boom", $"late disposal: {late?.Message}");
        _ = await Task.WhenAny(handshake).WaitAsync(Wait).ConfigureAwait(false);
        _ = handshake.Exception;
    }

    [Test]
    public async Task OnSessionScopeFault_ReportsAThrowingRefreshHook()
    {
        var reports = new FaultReports();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fault = new InvalidOperationException("hook-boom");
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-renewed", reports.Add)
            .ConfigureAwait(false);
        await session.RefreshAsync().ConfigureAwait(false);
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        release.SetException(fault);
        _ = await reports
            .WhenReported(SessionScopeFaultKind.RefreshHookFailed)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        reports.ExpectOne(SessionScopeFaultKind.RefreshHookFailed, fault);
    }

    [Test]
    public async Task OnSessionScopeFault_ReportsARefreshHookTimeoutAndItsFailedLateDisposal()
    {
        var reports = new FaultReports();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await HookedSession
            .StartAsync(release.Task, "member", "member-renewed", reports.Add, throwOnDispose: true)
            .ConfigureAwait(false);
        await session.RefreshAsync().ConfigureAwait(false);
        await session.HookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        session.Time.Advance(TimeSpan.FromSeconds(11));
        _ = await reports
            .WhenReported(SessionScopeFaultKind.RefreshHookTimedOut)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        reports.ExpectOne(SessionScopeFaultKind.RefreshHookTimedOut, null);

        await session.Server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        release.SetResult();
        var late = await reports
            .WhenReported(SessionScopeFaultKind.LateDisposalFailed)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(late?.Message == "dispose-boom", $"late disposal: {late?.Message}");
    }

    [Test]
    public async Task TimedOutFactory_WithAFailingTransportClose_StillDisposesTheLateScope()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var transport = new ThrowingCloseSession(pair.Server);
        await using var server = new SessionServer(
            transport,
            new SessionOptions { TimeProvider = time, HandshakeTimeout = TimeSpan.FromSeconds(1) },
            new FixtureValidator(),
            new DeskCatalog(),
            async (context, token) =>
            {
                _ = context;
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                // Throws ObjectDisposedException when the token's source was disposed under us.
                _ = token.WaitHandle;
                return new SessionHandlerScope(
                    owner: new TrackingOwner(() => disposed.TrySetResult())
                );
            }
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        using var handshakeCts = new CancellationTokenSource();
        var handshake = client.HandshakeAsync(handshakeCts.Token).AsTask();
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(2));
        await transport.CloseAttempted.WaitAsync(Wait).ConfigureAwait(false);

        var closeFailed = false;
        try
        {
            await server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == "close-boom")
        {
            closeFailed = true;
        }

        Expect.That(closeFailed, "the failed close must surface");
        release.SetResult();
        await disposed.Task.WaitAsync(Wait).ConfigureAwait(false);
        await handshakeCts.CancelAsync().ConfigureAwait(false);
        await client.DisposeAsync().ConfigureAwait(false);
        _ = await Task.WhenAny(handshake).WaitAsync(Wait).ConfigureAwait(false);
        _ = handshake.Exception;
    }

    private static async Task ExpectPendingAsync(Task task, string failure)
    {
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try
        {
            await task.WaitAsync(quiet.Token).ConfigureAwait(false);
            throw new InvalidOperationException(failure);
        }
        catch (OperationCanceledException) when (quiet.IsCancellationRequested)
        {
            // Expected: still waiting.
        }
    }

    private static void ThrowingReport(SessionScopeFaultKind kind, Exception? exception) =>
        throw new InvalidOperationException("report-boom");

    // A report that throws is not swallowed: it ends the task that made the report.
    private static async Task ExpectReportFailureAsync(Task task)
    {
        var surfaced = false;
        try
        {
            await task.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == "report-boom")
        {
            surfaced = true;
        }

        Expect.That(surfaced, "the report's failure did not surface");
    }

    private static IReadOnlyList<IRecordHub> InvalidHubs(
        string shape,
        InvalidOperationException? fault = null
    ) =>
        shape switch
        {
            "null-item" => [null!],
            "empty-key" => [new KeyedRecordHub(string.Empty)],
            "throwing-key" => [new KeyedRecordHub(BoardHub.Key, fault)],
            "throwing-enumeration" => new ThrowingHubList(fault!),
            _ => [new KeyedRecordHub(BoardHub.Key), new KeyedRecordHub(BoardHub.Key)],
        };

    // Runs a handshake the server refuses and returns its close code once its run has ended.
    private static async Task<SessionCloseCode?> RefusedHandshakeAsync(
        SessionOptions options,
        Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>> scopeFactory,
        Action<SessionServer>? started = null
    )
    {
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        await using var server = new SessionServer(
            pair.Server,
            options,
            new FixtureValidator(),
            new DeskCatalog(),
            scopeFactory
        );
        await using var client = NewClient(pair, "member");
        server.Start();
        started?.Invoke(server);
        try
        {
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(false, "refused handshake should have failed");
        }
        catch (HandshakeFailedException)
        {
            // Expected.
        }

        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        return server.CloseCode;
    }

    private static SessionClient NewClient(MemoryDuplexPair pair, string token) =>
        new(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>(token)
        );

    /// <summary>A session whose scope has a refresh hook that stays until the test releases
    /// it.</summary>
    private sealed class HookedSession : IAsyncDisposable
    {
        private readonly SessionClient _client;
        private readonly MemoryDuplexPair _pair;

        private HookedSession(
            Task release,
            string first,
            string next,
            Action<SessionScopeFaultKind, Exception?>? onFault,
            bool throwOnDispose
        )
        {
            var tokens = 0;
            var catalog = new DeskCatalog();
            _pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
            Server = new SessionServer(
                _pair.Server,
                new SessionOptions { TimeProvider = Time, OnSessionScopeFault = onFault },
                new FixtureValidator(),
                catalog,
                (_, _) =>
                    new ValueTask<SessionHandlerScope>(
                        new SessionHandlerScope(
                            Handler,
                            owner: throwOnDispose
                                ? (IAsyncDisposable)new ThrowingOwner()
                                : new TrackingOwner(() => ScopeDisposed.TrySetResult())
                        )
                        {
                            OnCredentialRefreshed = async (_, _) =>
                            {
                                HookEntered.TrySetResult();
                                await release.ConfigureAwait(false);
                            },
                        }
                    )
            );
            _client = new SessionClient(
                _pair.Client,
                new SessionClientOptions
                {
                    TimeProvider = Time,
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) =>
                    new ValueTask<string?>(Interlocked.Increment(ref tokens) == 1 ? first : next)
            );
        }

        internal ManualTimeProvider Time { get; } =
            new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        internal SessionServer Server { get; }

        internal ScriptableHandler Handler { get; } = new();

        internal TaskCompletionSource HookEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ScopeDisposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task WhenClosed => _pair.Server.WhenClosed;

        internal static async Task<HookedSession> StartAsync(
            Task release,
            string first,
            string next,
            Action<SessionScopeFaultKind, Exception?>? onFault = null,
            bool throwOnDispose = false
        )
        {
            var session = new HookedSession(release, first, next, onFault, throwOnDispose);
            session.Server.Start();
            await session
                ._client.HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            return session;
        }

        internal async Task RefreshAsync()
        {
            // The renewed credential must expire later than the current one (OT-SES-252).
            Time.Advance(TimeSpan.FromSeconds(10));
            _ = await _client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }

        internal async Task<IDuplexStream> OpenAsync(string operation) =>
            await _client
                .OpenCallAsync(new Open(operation, []), CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            await Server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class FaultReports
    {
        private readonly object _gate = new();
        private readonly List<(SessionScopeFaultKind Kind, Exception? Exception)> _reports = [];
        private readonly Dictionary<
            SessionScopeFaultKind,
            TaskCompletionSource<Exception?>
        > _waits = [];

        internal void Add(SessionScopeFaultKind kind, Exception? exception)
        {
            lock (_gate)
            {
                _reports.Add((kind, exception));
                WaitLocked(kind).TrySetResult(exception);
            }
        }

        internal Task<Exception?> WhenReported(SessionScopeFaultKind kind)
        {
            lock (_gate)
            {
                return WaitLocked(kind).Task;
            }
        }

        internal void ExpectOne(SessionScopeFaultKind kind, Exception? exception)
        {
            lock (_gate)
            {
                Expect.That(
                    _reports.Count == 1
                        && _reports[0].Kind == kind
                        && ReferenceEquals(_reports[0].Exception, exception),
                    "scope fault reports: " + string.Join(";", _reports)
                );
            }
        }

        private TaskCompletionSource<Exception?> WaitLocked(SessionScopeFaultKind kind)
        {
            if (!_waits.TryGetValue(kind, out var wait))
            {
                wait = new TaskCompletionSource<Exception?>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _waits.Add(kind, wait);
            }

            return wait;
        }
    }

    private sealed class ObservingRecordHub(BoardHub inner, Func<string> state) : IRecordHub
    {
        /// <summary>The scoped state the first patch saw.</summary>
        internal TaskCompletionSource<string> Applying { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string OperationKey => inner.OperationKey;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => inner.OpenAsync(id, principal, codec, cancellationToken);

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            Applying.TrySetResult(state());
            return inner.ApplyAsync(id, message, principal, codec, cancellationToken);
        }

        public bool MayRead(Guid id, SessionPrincipal principal) => inner.MayRead(id, principal);
    }

    // Never opened: the server refuses the set of hubs it is part of.
    private sealed class KeyedRecordHub(
        string operationKey,
        InvalidOperationException? keyFault = null
    ) : IRecordHub
    {
        public string OperationKey => keyFault is null ? operationKey : throw keyFault;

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

    private sealed class ThrowingHubList(InvalidOperationException fault)
        : IReadOnlyList<IRecordHub>
    {
        public int Count => 1;

        public IRecordHub this[int index] => throw fault;

        public IEnumerator<IRecordHub> GetEnumerator() => throw fault;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ThrowingCloseSession(IDuplexSession inner) : IDuplexSession
    {
        private readonly TaskCompletionSource _closeAttempted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task CloseAttempted => _closeAttempted.Task;

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
        {
            _closeAttempted.TrySetResult();
            return ValueTask.FromException(new InvalidOperationException("close-boom"));
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);
    }

    private sealed class ThrowingOwner : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new InvalidOperationException("dispose-boom"));
    }

    private static async Task AssertHandshakeFailsClosedAsync(
        ManualTimeProvider time,
        DeskCatalog catalog,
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
            static (_, _) => new ValueTask<string?>("member")
        );
        server.Start();
        var threwClosed = false;
        try
        {
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            threwClosed = true;
            Expect.That(
                ex.Problem is null && ex.CloseCode == SessionCloseCode.InternalError,
                $"handshake threw {ex}"
            );
        }

        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(threwClosed, "handshake must fail");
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
