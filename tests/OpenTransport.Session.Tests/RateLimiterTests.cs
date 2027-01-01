using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Tests.Shared;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Per-call rate limiting (<see cref="IOpenTransportRateLimiter"/>) and <see cref="CallContext.RemoteAddress"/>
/// on <see cref="SessionServer"/> (issue #255).
/// </summary>
internal sealed partial class RateLimiterTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    [Test]
    public void CallContext_FourArgConstructorLeavesRemoteAddressNull_FiveArgSetsIt()
    {
        var principal = new SessionPrincipal("sub-1", "iss-1", ["member"], issuedAt: null);
        var legacy = new CallContext(
            "v1/items/get/{id}",
            principal,
            CallTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        Expect.That(legacy.RemoteAddress is null, "4-arg ctor must leave RemoteAddress null");

        var address = IPAddress.Parse("198.51.100.7");
        var full = new CallContext(
            "v1/items/get/{id}",
            principal,
            CallTransportKind.Rest,
            SessionCodecKind.Json,
            address
        );
        Expect.That(Equals(full.RemoteAddress, address), "5-arg ctor must preserve RemoteAddress");
    }

    [Test]
    public async Task UnsetRateLimiter_DefaultsToNoOpAndRemoteAddressIsNullOnInMemoryDuplex()
    {
        var handler = new RecordingHandler();
        var options = new SessionOptions();
        Expect.That(options.RateLimiter is null, "default RateLimiter must be null");

        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/public/welcome").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);

        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"expected END, got {end?.Type}");
        Expect.That(handler.Calls == 1, $"handler ran {handler.Calls} times");
        Expect.That(
            handler.LastRemoteAddress is null,
            "in-memory duplex RemoteAddress must be null"
        );
    }

    [Test]
    public async Task AuthenticatedCall_PassesContextToRateLimiterAndDenialReturns429WithoutRunningHandler()
    {
        var remoteAddress = IPAddress.Parse("203.0.113.10");
        var limiter = new ScriptableRateLimiter();
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            remoteAddress
        );

        var options = new SessionOptions { RateLimiter = limiter };
        await using var server = new SessionServer(
            serverDuplex,
            options,
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();

        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var idParam = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );

        // First call: denied -> 429 too-many-calls, handler does NOT run.
        limiter.NextResult = false;
        var deniedStream = await OpenRawAsync(clientDuplex, "v1/items/get/{id}", [idParam])
            .ConfigureAwait(false);
        var problemFrame = await ReadRawFrameAsync(deniedStream)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            problemFrame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {problemFrame?.Type}"
        );
        var problem = ReadProblem(clientDuplex.Codec, problemFrame!);
        Expect.That(problem.Status == 429, $"expected 429, got {problem.Status}");
        Expect.That(
            problem.Title == "too-many-calls",
            $"expected too-many-calls, got {problem.Title}"
        );
        Expect.That(
            problem.Type == "https://opentransport.dev/problems/too-many-calls",
            problem.Type
        );
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handler.Calls == 0, "handler must not run when rate-limited");
        Expect.That(limiter.Observed.Count == 1, $"limiter saw {limiter.Observed.Count} calls");
        var first = limiter.Observed[0];
        Expect.That(first.OperationKey == "v1/items/get/{id}", first.OperationKey);
        Expect.That(first.Operation.Key == "v1/items/get/{id}", first.Operation.Key);
        Expect.That(first.Principal?.Subject == "member", first.Principal?.Subject ?? "<null>");
        Expect.That(Equals(first.RemoteAddress, remoteAddress), $"{first.RemoteAddress}");
        Expect.That(first.Transport == CallTransportKind.WebTransport, $"{first.Transport}");
        Expect.That(first.Codec == SessionCodecKind.MessagePack, $"{first.Codec}");

        // Second call on same session: allowed -> handler runs and sees RemoteAddress.
        limiter.NextResult = true;
        var allowedStream = await OpenRawAsync(clientDuplex, "v1/items/get/{id}", [idParam])
            .ConfigureAwait(false);
        var endFrame = await ReadRawFrameAsync(allowedStream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(endFrame is { Type: FrameType.End }, $"expected END, got {endFrame?.Type}");
        Expect.That(handler.Calls == 1, $"handler ran {handler.Calls} times");
        Expect.That(
            Equals(handler.LastRemoteAddress, remoteAddress),
            $"{handler.LastRemoteAddress}"
        );
    }

    [Test]
    public async Task AnonymousCall_PassesNullPrincipalAndRemoteAddressToRateLimiter()
    {
        var remoteAddress = IPAddress.Parse("198.51.100.25");
        var limiter = new ScriptableRateLimiter { NextResult = false };
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebSocket,
            SessionCodecKind.Json,
            remoteAddress
        );

        var options = new SessionOptions { AllowAnonymous = true, RateLimiter = limiter };
        await using var server = new SessionServer(
            serverDuplex,
            options,
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();

        await HandshakeRawAsync(clientDuplex, token: null).ConfigureAwait(false);

        var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
            .ConfigureAwait(false);
        var problemFrame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            problemFrame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {problemFrame?.Type}"
        );
        var problem = ReadProblem(clientDuplex.Codec, problemFrame!);
        Expect.That(problem.Status == 429 && problem.Title == "too-many-calls", problem.Title);
        Expect.That(handler.Calls == 0, "handler must not run");
        Expect.That(limiter.Observed.Count == 1, $"limiter saw {limiter.Observed.Count}");
        Expect.That(limiter.Observed[0].Principal is null, "anonymous principal must be null");
        Expect.That(
            Equals(limiter.Observed[0].RemoteAddress, remoteAddress),
            "remote address mismatch"
        );
        Expect.That(
            limiter.Observed[0].Transport == CallTransportKind.WebSocket,
            "transport mismatch"
        );
    }

    [Test]
    public async Task AuthAndRoleChecksRunBeforeRateLimiter()
    {
        var limiter = new ScriptableRateLimiter { NextResult = false };
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );

        var options = new SessionOptions { AllowAnonymous = true, RateLimiter = limiter };
        await using var server = new SessionServer(
            serverDuplex,
            options,
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();

        await HandshakeRawAsync(clientDuplex, token: null).ConfigureAwait(false);

        var idParam = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );

        // Anonymous session calling protected operation -> 401 before limiter.
        var unauthStream = await OpenRawAsync(clientDuplex, "v1/items/get/{id}", [idParam])
            .ConfigureAwait(false);
        var unauthFrame = await ReadRawFrameAsync(unauthStream)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(unauthFrame is { Type: FrameType.Problem }, "expected 401");
        Expect.That(ReadProblem(clientDuplex.Codec, unauthFrame!).Status == 401, "expected 401");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run for 401");

        // Authenticated session with wrong role -> 403 before limiter.
        var (client2, server2) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var serverInstance2 = new SessionServer(
            server2,
            new SessionOptions { RateLimiter = limiter },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        serverInstance2.Start();
        await HandshakeRawAsync(client2, "guest").ConfigureAwait(false);

        var forbiddenStream = await OpenRawAsync(client2, "v1/items/get/{id}", [idParam])
            .ConfigureAwait(false);
        var forbiddenFrame = await ReadRawFrameAsync(forbiddenStream)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(forbiddenFrame is { Type: FrameType.Problem }, "expected 403");
        Expect.That(ReadProblem(client2.Codec, forbiddenFrame!).Status == 403, "expected 403");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run for 403");
    }

    [Test]
    public async Task LimiterException_FailsOpenByDefaultAndFailsClosedWhenFailureModeDeny()
    {
        var limiter = new ScriptableRateLimiter
        {
            ThrowOnCall = new InvalidOperationException("sensitive-limiter-failure-details"),
        };

        // Default failureModeDeny = false (OT-SES-317, P140): hook exception lets the call through.
        var failOpenHandler = new RecordingHandler();
        var (openClient, openServerDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var openServer = new SessionServer(
            openServerDuplex,
            new SessionOptions { RateLimiter = limiter },
            new TestTokens(),
            new DeskCatalog(),
            failOpenHandler
        );
        openServer.Start();
        await HandshakeRawAsync(openClient, "member").ConfigureAwait(false);
        var openStream = await OpenRawAsync(openClient, "v1/public/welcome", [])
            .ConfigureAwait(false);
        var endFrame = await ReadRawFrameAsync(openStream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(endFrame is { Type: FrameType.End }, $"expected END, got {endFrame?.Type}");
        Expect.That(failOpenHandler.Calls == 1, "handler must run when failureModeDeny is false");

        // failureModeDeny = true: answers 500 internal-error with detail null and never invokes handler.
        var failClosedHandler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions { RateLimiter = limiter, FailureModeDeny = true },
            new TestTokens(),
            new DeskCatalog(),
            failClosedHandler
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
            .ConfigureAwait(false);
        var problemFrame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            problemFrame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {problemFrame?.Type}"
        );
        var problem = ReadProblem(clientDuplex.Codec, problemFrame!);
        Expect.That(problem.Status == 500 && problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, "raw exception text must never leak");
        Expect.That(
            failClosedHandler.Calls == 0,
            "handler must not run when failureModeDeny is true"
        );
    }

    [Test]
    public async Task LimiterCancellation_PropagatesCancellationAndDoesNotRunHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new BlockingCancelRateLimiter(entered, cancelled);
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );

        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        _ = await OpenRawAsync(clientDuplex, "v1/public/welcome", []).ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Dispose server -> cancels session token -> limiter observes cancellation.
        await server.DisposeAsync().ConfigureAwait(false);
        await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(handler.Calls == 0, "handler must not run after cancellation");
    }

    [Test]
    public void IPv4MappedIPv6Address_IsNormalizedToIPv4()
    {
        var mapped = IPAddress.Parse("::ffff:203.0.113.10");
        var expected = IPAddress.Parse("203.0.113.10");
        Expect.That(mapped.IsIPv4MappedToIPv6, "precondition: mapped IPv6");

        var callCtx = new CallContext(
            "v1/public/welcome",
            principal: null,
            CallTransportKind.Rest,
            SessionCodecKind.Json,
            mapped
        );
        Expect.That(
            Equals(callCtx.RemoteAddress, expected),
            $"CallContext: {callCtx.RemoteAddress}"
        );
        Expect.That(!callCtx.RemoteAddress!.IsIPv4MappedToIPv6, "must be IPv4");

        var descriptor = new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null);
        var rlCtx = new CallRateLimitContext(
            descriptor,
            principal: null,
            mapped,
            CallTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        Expect.That(
            Equals(rlCtx.RemoteAddress, expected),
            $"CallRateLimitContext: {rlCtx.RemoteAddress}"
        );
        Expect.That(!rlCtx.RemoteAddress!.IsIPv4MappedToIPv6, "must be IPv4");
    }

    [Test]
    public async Task RevokedWhileAwaitingLimiter_AllowDenyAndThrow_NeverRunHandlerOrWriteProblemAcrossShapes()
    {
        // S-B1: Hold transport CloseAsync so RevokeAsync sets _closing=true before _runCts cancels.
        // Release limiter with allow, deny, and throw across unary, server-stream, record create, and client channel.
        var idParam = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );
        var nullRecordParam = new OpenParameter("id", SlotValue.NullValue.Instance);

        (string Key, IReadOnlyList<OpenParameter> Params, string Outcome)[] cases =
        [
            ("v1/items/get/{id}", [idParam], "allow"),
            ("v1/items/get/{id}", [idParam], "deny"),
            ("v1/items/get/{id}", [idParam], "throw"),
            ("v1/items/watch/{id}", [idParam], "allow"),
            ("v1/boards/open/{id}", [nullRecordParam], "allow"),
            ("v1/items/client", [], "allow"),
        ];

        foreach (var (key, parameters, outcome) in cases)
        {
            var limiterEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseLimiter = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var closeEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseClose = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            var holdingServer = new HoldingCloseSession(
                pair.Server,
                IPAddress.Loopback,
                closeEntered,
                releaseClose
            );
            var handler = new RecordingHandler();
            var recordHub = new CountingRecordHub("v1/boards/open/{id}");
            var limiter = new IgnoringCancelGateLimiter(limiterEntered, releaseLimiter.Task);

            await using var server = new SessionServer(
                holdingServer,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                handler,
                [recordHub]
            );
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            var stream = await OpenRawAsync(pair.Client, key, parameters).ConfigureAwait(false);
            await limiterEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            // Revoke sets _closing=true, then blocks inside HoldingCloseSession.CloseAsync before _runCts cancels.
            var revoking = server.RevokeAsync(CancellationToken.None).AsTask();
            await closeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            // Release limiter while session is ending (but _runCts is not yet cancelled).
            if (outcome == "allow")
            {
                releaseLimiter.SetResult(true);
            }
            else if (outcome == "deny")
            {
                releaseLimiter.SetResult(false);
            }
            else
            {
                releaseLimiter.SetException(new InvalidOperationException("boom"));
            }

            // Wait briefly for RunOperationAsync to complete its post-limiter path, then release close.
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (server.OpenOperations > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Expect.That(
                server.OpenOperations == 0,
                $"{key}/{outcome}: expected OpenOperations == 0 before close completes, got {server.OpenOperations}"
            );

            releaseClose.TrySetResult();
            await revoking.WaitAsync(Wait).ConfigureAwait(false);

            Expect.That(
                handler.Calls == 0,
                $"{key}/{outcome}: handler must not run on revoked session"
            );
            Expect.That(
                recordHub.Opens == 0,
                $"{key}/{outcome}: record hub must not open on revoked session"
            );

            Expect.That(
                holdingServer.ServerStreamWrites == 0,
                $"{key}/{outcome}: expected 0 frames written on closing session, got {holdingServer.ServerStreamWrites}"
            );
        }
    }

    [Test]
    public async Task ClosingAtBeforeLiveJoin_UnaryStreamRecordAndClientChannel_NeverJoinOrWriteFrame()
    {
        var idParam = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );
        var nullRecordParam = new OpenParameter("id", SlotValue.NullValue.Instance);

        (string Key, IReadOnlyList<OpenParameter> Params)[] cases =
        [
            ("v1/items/get/{id}", [idParam]),
            ("v1/items/watch/{id}", [idParam]),
            ("v1/boards/open/{id}", [nullRecordParam]),
            ("v1/items/client", []),
        ];

        foreach (var (key, parameters) in cases)
        {
            var closeEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseClose = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            var holdingServer = new HoldingCloseSession(
                pair.Server,
                IPAddress.Loopback,
                closeEntered,
                releaseClose
            );
            var handler = new RecordingHandler();
            var recordHub = new CountingRecordHub("v1/boards/open/{id}");
            var limiter = new ScriptableRateLimiter { NextResult = true };

            await using var server = new SessionServer(
                holdingServer,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                handler,
                [recordHub]
            );
            var revoking = new TaskCompletionSource<Task>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            server.BeforeLiveJoin = () =>
            {
                // Mark session closing right before live/channel join while CloseAsync is held.
                var revokeTask = server.RevokeAsync(CancellationToken.None).AsTask();
                closeEntered.Task.WaitAsync(Wait).GetAwaiter().GetResult();
                revoking.TrySetResult(revokeTask);
            };
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            _ = await OpenRawAsync(pair.Client, key, parameters).ConfigureAwait(false);

            var revokeTask = await revoking.Task.WaitAsync(Wait).ConfigureAwait(false);
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (server.OpenOperations > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Expect.That(
                server.OpenOperations == 0,
                $"{key}: expected OpenOperations == 0 before close completes, got {server.OpenOperations}"
            );

            releaseClose.TrySetResult();
            await revokeTask.WaitAsync(Wait).ConfigureAwait(false);

            Expect.That(handler.Calls == 0, $"{key}: handler must not run when closing at join");
            Expect.That(
                recordHub.Opens == 0,
                $"{key}: record hub must not open when closing at join"
            );
            Expect.That(
                holdingServer.ServerStreamWrites == 0,
                $"{key}: expected 0 frames written when closing at join, got {holdingServer.ServerStreamWrites}"
            );
        }
    }

    [Test]
    public async Task WithRateLimiter_PreservesDenyingCustomAuthorizer_AndAuthorizerRunsBeforeLimiter()
    {
        var authorizer = new DenyingAuthorizer();
        var diLimiter = new ScriptableRateLimiter { NextResult = true };
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );

        var options = new SessionOptions { Authorizer = authorizer }.WithRateLimiter(diLimiter);
        Expect.That(
            ReferenceEquals(options.Authorizer, authorizer),
            "WithRateLimiter must preserve Authorizer"
        );
        Expect.That(
            ReferenceEquals(options.RateLimiter, diLimiter),
            "WithRateLimiter must set RateLimiter"
        );

        await using var server = new SessionServer(
            serverDuplex,
            options,
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var idParam = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );
        var stream = await OpenRawAsync(clientDuplex, "v1/items/get/{id}", [idParam])
            .ConfigureAwait(false);
        var problemFrame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            problemFrame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {problemFrame?.Type}"
        );
        var problem = ReadProblem(clientDuplex.Codec, problemFrame!);
        Expect.That(problem.Status == 403 && problem.Title == "forbidden", problem.Title);
        Expect.That(authorizer.Calls == 1, $"authorizer ran {authorizer.Calls} times");
        Expect.That(diLimiter.Observed.Count == 0, "limiter must not run after authorizer denies");
        Expect.That(handler.Calls == 0, "handler must not run after authorizer denies");
    }

    [Test]
    public void WithRateLimiter_CopiesEverySessionOptionsProperty()
    {
        var customTime = new CustomTimeProvider();
        var customPolicy = new AlwaysAllowRefreshPolicy();
        var customAuthorizer = new DenyingAuthorizer();
        var originalLimiter = new ScriptableRateLimiter();
        var replacementLimiter = new ScriptableRateLimiter();
        var customMapper = new StubExceptionMapper();
        Action<SessionPrincipal> onRefreshed = _ => { };
        var holdAuth = Task.CompletedTask;
        var originPolicy = OriginPolicyFakes.Exact("https://app.example");

        var original = new SessionOptions
        {
            TimeProvider = customTime,
            MaximumCredentialLifetime = TimeSpan.FromMinutes(45),
            ExpiryGrace = TimeSpan.FromSeconds(12),
            HandshakeTimeout = TimeSpan.FromSeconds(15),
            IdleTimeout = TimeSpan.FromSeconds(45),
            KeepAliveInterval = TimeSpan.FromSeconds(5),
            WebSocketPingInterval = TimeSpan.FromSeconds(7),
            StreamResetDisposeTimeout = TimeSpan.FromSeconds(9),
            DrainDeadline = TimeSpan.FromSeconds(22),
            RejudgeDeadline = TimeSpan.FromSeconds(11),
            RefreshValidationDeadline = TimeSpan.FromSeconds(13),
            TerminalWriteDeadline = TimeSpan.FromSeconds(14),
            HeldInputDeadline = TimeSpan.FromSeconds(16),
            SessionBufferBytes = 1024 * 1024,
            FileMessageLimitBytes = 200_000,
            RefreshPolicy = customPolicy,
            Authorizer = customAuthorizer,
            OriginPolicy = originPolicy,
            RateLimiter = originalLimiter,
            RateLimitTimeout = TimeSpan.FromMilliseconds(50),
            FailureModeDeny = true,
            ExceptionMapper = customMapper,
            AllowAnonymous = true,
            OnCredentialRefreshed = onRefreshed,
            HoldAuthentication = holdAuth,
        };

        var copied = original.WithRateLimiter(replacementLimiter);
        var defaults = new SessionOptions();
        var properties = typeof(SessionOptions).GetProperties(
            BindingFlags.Public | BindingFlags.Instance
        );

        var covered = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(SessionOptions.TimeProvider),
            nameof(SessionOptions.MaximumCredentialLifetime),
            nameof(SessionOptions.ExpiryGrace),
            nameof(SessionOptions.HandshakeTimeout),
            nameof(SessionOptions.IdleTimeout),
            nameof(SessionOptions.KeepAliveInterval),
            nameof(SessionOptions.WebSocketPingInterval),
            nameof(SessionOptions.StreamResetDisposeTimeout),
            nameof(SessionOptions.DrainDeadline),
            nameof(SessionOptions.RejudgeDeadline),
            nameof(SessionOptions.RefreshValidationDeadline),
            nameof(SessionOptions.TerminalWriteDeadline),
            nameof(SessionOptions.HeldInputDeadline),
            nameof(SessionOptions.SessionBufferBytes),
            nameof(SessionOptions.FileMessageLimitBytes),
            nameof(SessionOptions.RefreshPolicy),
            nameof(SessionOptions.Authorizer),
            nameof(SessionOptions.OriginPolicy),
            nameof(SessionOptions.RateLimiter),
            nameof(SessionOptions.RateLimitTimeout),
            nameof(SessionOptions.FailureModeDeny),
            nameof(SessionOptions.ExceptionMapper),
            nameof(SessionOptions.AllowAnonymous),
            nameof(SessionOptions.OnCredentialRefreshed),
            nameof(SessionOptions.HoldAuthentication),
        };

        foreach (var prop in properties)
        {
            Expect.That(
                covered.Contains(prop.Name),
                $"SessionOptions.{prop.Name} is not covered by WithRateLimiter_CopiesEverySessionOptionsProperty; update SessionOptions.WithRateLimiter and this test."
            );

            var originalValue = prop.GetValue(original);
            var defaultValue = prop.GetValue(defaults);
            var copiedValue = prop.GetValue(copied);

            Expect.That(
                !Equals(originalValue, defaultValue),
                $"SessionOptions.{prop.Name} must be set to a non-default value in this test"
            );

            if (prop.Name == nameof(SessionOptions.RateLimiter))
            {
                Expect.That(
                    ReferenceEquals(copiedValue, replacementLimiter),
                    "WithRateLimiter must replace RateLimiter"
                );
            }
            else
            {
                Expect.That(
                    Equals(copiedValue, originalValue),
                    $"WithRateLimiter dropped SessionOptions.{prop.Name}: expected {originalValue}, got {copiedValue}"
                );
            }
        }
    }

    private sealed class StubExceptionMapper : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        ) => new((Problem?)null);
    }

    private sealed class DenyingAuthorizer : IOpenTransportAuthorizer
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            _ = principal;
            _ = operation;
            _ = cancellationToken;
            Interlocked.Increment(ref _calls);
            return new ValueTask<bool>(false);
        }
    }

    private sealed class AlwaysAllowRefreshPolicy : IRefreshPolicy
    {
        public bool Accept(SessionPrincipal previous, SessionPrincipal incoming) => true;
    }

    private sealed class CustomTimeProvider : TimeProvider { }

    [Test]
    public async Task PeerResetWhileAwaitingLimiter_CancelsLimiterTokenAndDoesNotRunHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new BlockingCancelRateLimiter(entered, cancelled);
        var handler = new RecordingHandler();

        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var observableServer = new ResetObservableSession(pair.Server);
        await using var server = new SessionServer(
            observableServer,
            new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

        var stream = await OpenRawAsync(pair.Client, "v1/public/welcome", []).ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        observableServer.NotifyLastStreamReset(StreamResetCode.Cancel);

        await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(handler.Calls == 0, "handler must not run after peer reset");
    }

    private sealed class HoldingCloseSession(
        IDuplexSession inner,
        IPAddress? remoteAddress,
        TaskCompletionSource closeEntered,
        TaskCompletionSource releaseClose
    ) : IDuplexSession
    {
        private int _serverStreamWrites;

        internal int ServerStreamWrites => Volatile.Read(ref _serverStreamWrites);
        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IPAddress? RemoteAddress => remoteAddress;
        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken
        )
        {
            await foreach (
                var s in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new WriteCountingStream(
                    s,
                    () => Interlocked.Increment(ref _serverStreamWrites)
                );
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            closeEntered.TrySetResult();
            await releaseClose.Task.ConfigureAwait(false);
            await inner.CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }

        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;
    }

    private sealed class WriteCountingStream(IDuplexStream inner, Action onWrite) : IDuplexStream
    {
        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            onWrite();
            return inner.WriteAsync(frame, cancellationToken);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private sealed class IgnoringCancelGateLimiter(
        TaskCompletionSource entered,
        Task<bool> decision
    ) : IOpenTransportRateLimiter
    {
        public async ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            _ = cancellationToken;
            entered.TrySetResult();
            return await decision.ConfigureAwait(false);
        }
    }

    private sealed class CountingRecordHub(string operationKey) : IRecordHub
    {
        private int _opens;
        public string OperationKey { get; } = operationKey;
        internal int Opens => Volatile.Read(ref _opens);

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = id;
            _ = principal;
            _ = codec;
            _ = cancellationToken;
            Interlocked.Increment(ref _opens);
            return new ValueTask<RecordOpenResult>(RecordOpenResult.NotFound());
        }

        public bool MayRead(Guid id, SessionPrincipal principal) => true;

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordApplyResult.Fault(ProblemCodes.InternalError));
    }

    private sealed class ResetObservableSession(IDuplexSession inner) : IDuplexSession
    {
        private ResetObservableStream? _last;

        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken
        )
        {
            await foreach (
                var s in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                var wrapped = new ResetObservableStream(s);
                _last = wrapped;
                yield return wrapped;
            }
        }

        internal void NotifyLastStreamReset(StreamResetCode code) => _last?.RaiseReset(code);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;
    }

    private sealed class ResetObservableStream(IDuplexStream inner)
        : IDuplexStream,
            IResetObservable
    {
        public event Action<StreamResetCode>? ResetObserved;
        public StreamResetCode? PeerReset => inner.PeerReset;

        internal void RaiseReset(StreamResetCode code) => ResetObserved?.Invoke(code);

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => inner.WriteAsync(frame, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private static (IDuplexSession Client, IDuplexSession Server) CreatePairWithAddress(
        SessionTransportKind transport,
        SessionCodecKind codec,
        IPAddress? remoteAddress
    )
    {
        var pair = new MemoryDuplexPair(transport, codec);
        return (pair.Client, new AddressSession(pair.Server, remoteAddress));
    }

    private static async Task HandshakeRawAsync(IDuplexSession client, string? token)
    {
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            client.Codec,
            (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
        );
        var auth = FrameBytes.Encode(
            FrameType.Authenticate,
            client.Codec,
            (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
        );
        await client.Control.WriteAsync(hello, CancellationToken.None).ConfigureAwait(false);
        await client.Control.WriteAsync(auth, CancellationToken.None).ConfigureAwait(false);
        var serverHello = await ReadRawFrameAsync(client.Control)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(serverHello is { Type: FrameType.Hello }, "expected server HELLO");
        var authed = await ReadRawFrameAsync(client.Control).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(authed is { Type: FrameType.Authenticated }, "expected AUTHENTICATED");
    }

    private static async Task<IDuplexStream> OpenRawAsync(
        IDuplexSession client,
        string key,
        IReadOnlyList<OpenParameter> parameters
    )
    {
        var stream = await client.OpenStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var openBytes = FrameBytes.Encode(
            FrameType.Open,
            client.Codec,
            (codec, output) => ProtocolCodec.WriteOpen(codec, output, new Open(key, parameters))
        );
        await stream.WriteAsync(openBytes, CancellationToken.None).ConfigureAwait(false);
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        return stream;
    }

    private static async Task<IDuplexStream> OpenRawWithoutEndAsync(
        IDuplexSession client,
        string key,
        IReadOnlyList<OpenParameter> parameters
    )
    {
        var stream = await client.OpenStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var openBytes = FrameBytes.Encode(
            FrameType.Open,
            client.Codec,
            (codec, output) => ProtocolCodec.WriteOpen(codec, output, new Open(key, parameters))
        );
        await stream.WriteAsync(openBytes, CancellationToken.None).ConfigureAwait(false);
        return stream;
    }

    private static async Task<SessionFrame?> ReadRawFrameAsync(IDuplexStream stream)
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None && frame is not null, reason.ToString());
        return frame;
    }

    private static Problem ReadProblem(SessionCodecKind codec, SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadProblem(codec, frame.Payload.Span, out var problem);
        Expect.That(
            reason == Serialization.WireReason.None && problem is not null,
            reason.ToString()
        );
        return problem!;
    }

    private sealed class TestTokens : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            return token switch
            {
                "member" => new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("member", "iss", ["member"], now),
                        now.AddHours(1)
                    )
                ),
                "guest" => new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("guest", "iss", ["guest"], now),
                        now.AddHours(1)
                    )
                ),
                "member-demoted" => new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("member", "iss", [], now),
                        now.AddHours(2)
                    )
                ),
                "member-renewed" => new ValueTask<CredentialValidation>(
                    CredentialValidation.Accept(
                        new SessionPrincipal("member", "iss", ["member"], now),
                        now.AddHours(2)
                    )
                ),
                _ => new ValueTask<CredentialValidation>(CredentialValidation.Refused),
            };
        }
    }

    private sealed class AddressSession(IDuplexSession inner, IPAddress? remoteAddress)
        : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IPAddress? RemoteAddress => remoteAddress;
        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;
    }

    private sealed class RecordingHandler : IOperationHandler
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);
        internal IPAddress? LastRemoteAddress { get; private set; }

        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            LastRemoteAddress = operation.RemoteAddress;
            Interlocked.Increment(ref _calls);
            return operation.WriteEndAsync(cancellationToken);
        }
    }

    private sealed class ScriptableRateLimiter : IOpenTransportRateLimiter
    {
        internal List<CallRateLimitContext> Observed { get; } = [];
        internal bool NextResult { get; set; } = true;
        internal Exception? ThrowOnCall { get; set; }

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            Observed.Add(context);
            if (ThrowOnCall is not null)
            {
                throw ThrowOnCall;
            }

            return new ValueTask<bool>(NextResult);
        }
    }

    private sealed class BlockingCancelRateLimiter(
        TaskCompletionSource entered,
        TaskCompletionSource cancelled
    ) : IOpenTransportRateLimiter
    {
        public async ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        }
    }

    [Test]
    public void RateLimitTimeout_OptionValidation()
    {
        var defaults = new SessionOptions();
        Expect.That(
            defaults.RateLimitTimeout == TimeSpan.FromMilliseconds(20),
            $"default RateLimitTimeout={defaults.RateLimitTimeout}"
        );
        Expect.That(!defaults.FailureModeDeny, "default FailureModeDeny must be false");

        new SessionOptions { RateLimitTimeout = TimeSpan.Zero }.Validate();
        new SessionOptions { RateLimitTimeout = TimeSpan.FromDays(100) }.Validate();

        var threw = false;
        try
        {
            new SessionOptions { RateLimitTimeout = TimeSpan.FromMilliseconds(-1) }.Validate();
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        Expect.That(threw, "negative RateLimitTimeout must be refused at Validate");
    }

    [Test]
    public async Task ClientChannel_DuplicateOpenWhileHeldInRateLimit_Answers409Before429AndReleasesClaimOnDenial()
    {
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirst = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var calls = 0;
        var limiter = new DelegateRateLimiter(
            async (_, _) =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    firstEntered.TrySetResult();
                    return await releaseFirst.Task.ConfigureAwait(false);
                }

                return true;
            }
        );

        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
            new TestTokens(),
            new DeskCatalog(),
            new RecordingHandler()
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        // First client channel claims the hub atomically at OT-SES-313 and enters OT-SES-317.
        var first = await OpenRawWithoutEndAsync(clientDuplex, "v1/items/client", [])
            .ConfigureAwait(false);
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // OT-SES-613: even if the client sends END while OT-SES-317 holds OPEN, pushes are not queued.
        await first
            .WriteAndFinishAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty)),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var pushWhileHeld = await server
            .PushAsync(
                "v1/items/notify",
                static (_, w) =>
                {
                    w.GetSpan(1)[0] = 0xc0;
                    w.Advance(1);
                    return OpenTransport.Serialization.WireReason.None;
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(
            pushWhileHeld == ClientPushResult.Closed,
            $"push while held in OT-SES-317 must be Closed, got {pushWhileHeld}"
        );

        // Second OPEN for the same hub gets 409 client-already-open and never invokes the rate limiter.
        var second = await OpenRawAsync(clientDuplex, "v1/items/client", []).ConfigureAwait(false);
        var secondFrame = await ReadRawFrameAsync(second).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(secondFrame is { Type: FrameType.Problem }, "expected 409 PROBLEM");
        var secondProblem = ReadProblem(clientDuplex.Codec, secondFrame!);
        Expect.That(
            secondProblem.Status == 409 && secondProblem.Title == "client-already-open",
            secondProblem.Title
        );
        Expect.That(Volatile.Read(ref calls) == 1, "second OPEN must not invoke rate limiter");

        // Denying the first channel answers 429 and releases the claim so a third OPEN succeeds.
        releaseFirst.TrySetResult(false);
        var firstFrame = await ReadRawFrameAsync(first).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(firstFrame is { Type: FrameType.Problem }, "expected 429 PROBLEM");
        var firstProblem = ReadProblem(clientDuplex.Codec, firstFrame!);
        Expect.That(
            firstProblem.Status == 429 && firstProblem.Title == "too-many-calls",
            firstProblem.Title
        );

        var third = await OpenRawAsync(clientDuplex, "v1/items/client", []).ConfigureAwait(false);
        var ready = await server
            .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(ready, "third client channel must open after denial released claim");
        _ = third;
    }

    [Test]
    public async Task RateLimitTimeout_AdvancesOnSessionClock_FailOpenAndFailClosed()
    {
        foreach (var deny in new[] { false, true })
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new DelegateRateLimiter(
                async (_, ct) =>
                {
                    entered.TrySetResult();
                    using var registration = ct.Register(() => cancelled.TrySetResult());
                    return await release.Task.ConfigureAwait(false);
                }
            );
            var handler = new RecordingHandler();
            var (clientDuplex, serverDuplex) = CreatePairWithAddress(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                IPAddress.Loopback
            );
            await using var server = new SessionServer(
                serverDuplex,
                new SessionOptions
                {
                    TimeProvider = time,
                    RateLimiter = limiter,
                    FailureModeDeny = deny,
                },
                new TestTokens(),
                new DeskCatalog(),
                handler
            );
            server.Start();
            await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

            var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            // At 19 ms: still waiting, no cancellation, handler not called.
            time.Advance(TimeSpan.FromMilliseconds(19));
            Expect.That(!cancelled.Task.IsCompleted, "must not time out at 19 ms");
            Expect.That(handler.Calls == 0, "handler must not run at 19 ms");

            // At 20 ms: timeout fires, cancellation signalled, outcome depends on FailureModeDeny.
            time.Advance(TimeSpan.FromMilliseconds(1));
            await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);

            var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            if (!deny)
            {
                Expect.That(frame is { Type: FrameType.End }, $"expected END, got {frame?.Type}");
                Expect.That(handler.Calls == 1, "fail-open timeout must invoke handler");
            }
            else
            {
                Expect.That(
                    frame is { Type: FrameType.Problem },
                    $"expected PROBLEM, got {frame?.Type}"
                );
                var problem = ReadProblem(clientDuplex.Codec, frame!);
                Expect.That(
                    problem.Status == 500 && problem.Title == "internal-error",
                    problem.Title
                );
                Expect.That(problem.Detail is null, "detail must be null");
                Expect.That(handler.Calls == 0, "fail-closed timeout must not invoke handler");
            }

            // Releasing the timed-out check later must be discarded with no error.
            release.TrySetResult(false);
        }
    }

    [Test]
    public async Task RefreshDemotionWhileHeldInRateLimit_ReRunsAuthorizationWhenLetThrough()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiterCalls = 0;
        var limiter = new DelegateRateLimiter(
            async (_, _) =>
            {
                Interlocked.Increment(ref limiterCalls);
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        var handler = new RecordingHandler();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions
            {
                TimeProvider = time,
                RateLimiter = limiter,
                RateLimitTimeout = TimeSpan.Zero,
            },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var stream = await OpenRawAsync(
                clientDuplex,
                "v1/items/get/{id}",
                [new OpenParameter("id", new SlotValue.UuidValue(Guid.NewGuid()))]
            )
            .ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Refresh demoting principal while OT-SES-317 holds OPEN does not re-judge at REFRESH itself.
        time.Advance(TimeSpan.FromSeconds(10));
        await clientDuplex
            .Control.WriteAsync(
                FrameBytes.Encode(
                    FrameType.Refresh,
                    clientDuplex.Codec,
                    static (codec, output) =>
                        ProtocolCodec.WriteRefresh(codec, output, new Refresh("member-demoted"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var refreshed = await ReadRawFrameAsync(clientDuplex.Control)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, "expected REFRESHED");

        // Letting the call through re-runs OT-SES-312 against the demoted principal -> 403, without repeating OT-SES-317.
        release.TrySetResult(true);
        var problemFrame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(problemFrame is { Type: FrameType.Problem }, "expected 403 PROBLEM");
        var problem = ReadProblem(clientDuplex.Codec, problemFrame!);
        Expect.That(problem.Status == 403 && problem.Title == "forbidden", problem.Title);
        Expect.That(handler.Calls == 0, "handler must not run after post-refresh 403");
        Expect.That(Volatile.Read(ref limiterCalls) == 1, "rate limiter must not run twice");
    }

    [Test]
    public async Task RateLimitTimeout_HookSwallowingCancellationCannotBypassFailureMode()
    {
        foreach (var (deny, lateReturn) in new[] { (true, true), (false, false) })
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new DelegateRateLimiter(
                async (_, ct) =>
                {
                    await Task.Yield();
                    var delay = Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    entered.TrySetResult();
                    try
                    {
                        await delay.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return lateReturn;
                    }

                    return lateReturn;
                }
            );
            var handler = new RecordingHandler();
            var (clientDuplex, serverDuplex) = CreatePairWithAddress(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                IPAddress.Loopback
            );
            await using var server = new SessionServer(
                serverDuplex,
                new SessionOptions
                {
                    TimeProvider = time,
                    RateLimiter = limiter,
                    FailureModeDeny = deny,
                },
                new TestTokens(),
                new DeskCatalog(),
                handler
            );
            server.Start();
            await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

            var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromMilliseconds(20));

            var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            if (deny)
            {
                Expect.That(frame is { Type: FrameType.Problem }, "expected 500 PROBLEM");
                var problem = ReadProblem(clientDuplex.Codec, frame!);
                Expect.That(
                    problem.Status == 500 && problem.Title == "internal-error",
                    problem.Title
                );
                Expect.That(
                    handler.Calls == 0,
                    "handler must not run when FailureModeDeny is true"
                );
            }
            else
            {
                Expect.That(frame is { Type: FrameType.End }, $"expected END, got {frame?.Type}");
                Expect.That(handler.Calls == 1, "fail-open timeout must let call through");
            }
        }
    }

    [Test]
    public async Task ClientChannel_ClaimReleasedOnTimeoutFaultResetAndPostRefresh403()
    {
        // (1) Timeout with FailureModeDeny = true releases claim immediately without waiting for check to return.
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var firstEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var neverReturns = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var calls = 0;
            var limiter = new DelegateRateLimiter(
                async (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        firstEntered.TrySetResult();
                        return await neverReturns.Task.ConfigureAwait(false);
                    }

                    return true;
                }
            );
            var (clientDuplex, serverDuplex) = CreatePairWithAddress(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                IPAddress.Loopback
            );
            await using var server = new SessionServer(
                serverDuplex,
                new SessionOptions
                {
                    TimeProvider = time,
                    RateLimiter = limiter,
                    FailureModeDeny = true,
                },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );
            server.Start();
            await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

            var first = await OpenRawAsync(clientDuplex, "v1/items/client", [])
                .ConfigureAwait(false);
            await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromMilliseconds(20));
            var firstFrame = await ReadRawFrameAsync(first).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(firstFrame is { Type: FrameType.Problem }, "expected 500 PROBLEM");
            Expect.That(ReadProblem(clientDuplex.Codec, firstFrame!).Status == 500, "expected 500");

            // Claim is released even though the first check never returned.
            _ = await OpenRawAsync(clientDuplex, "v1/items/client", []).ConfigureAwait(false);
            var ready = await server
                .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(ready, "second channel must open after timed-out claim released");
            neverReturns.TrySetResult(false);
        }

        // (1b) Fault (exception) with FailureModeDeny = true answers 500 and releases claim.
        {
            var calls = 0;
            var limiter = new DelegateRateLimiter(
                (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        throw new InvalidOperationException("boom");
                    }

                    return new ValueTask<bool>(true);
                }
            );
            var (clientDuplex, serverDuplex) = CreatePairWithAddress(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                IPAddress.Loopback
            );
            await using var server = new SessionServer(
                serverDuplex,
                new SessionOptions { RateLimiter = limiter, FailureModeDeny = true },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );
            server.Start();
            await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

            var first = await OpenRawAsync(clientDuplex, "v1/items/client", [])
                .ConfigureAwait(false);
            var firstFrame = await ReadRawFrameAsync(first).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(firstFrame is { Type: FrameType.Problem }, "expected 500 PROBLEM");
            Expect.That(ReadProblem(clientDuplex.Codec, firstFrame!).Status == 500, "expected 500");

            _ = await OpenRawAsync(clientDuplex, "v1/items/client", []).ConfigureAwait(false);
            var ready = await server
                .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(ready, "second channel must open after faulted claim released");
        }

        // (2) Stream reset while held in OT-SES-317 releases claim immediately without waiting for check.
        {
            var firstEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var neverReturns = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var calls = 0;
            var limiter = new DelegateRateLimiter(
                async (_, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        firstEntered.TrySetResult();
                        return await neverReturns.Task.ConfigureAwait(false);
                    }

                    return true;
                }
            );
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            var observableServer = new ResetObservableSession(pair.Server);
            await using var server = new SessionServer(
                observableServer,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            var first = await OpenRawWithoutEndAsync(pair.Client, "v1/items/client", [])
                .ConfigureAwait(false);
            await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            await first
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
            observableServer.NotifyLastStreamReset(StreamResetCode.Cancel);

            _ = await OpenRawAsync(pair.Client, "v1/items/client", []).ConfigureAwait(false);
            var ready = await server
                .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(ready, "second channel must open after reset released claim");
            neverReturns.TrySetResult(false);
        }

        // (3) Post-refresh 403 on client channel answers 403 and releases claim.
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new DelegateRateLimiter(
                async (_, _) =>
                {
                    entered.TrySetResult();
                    return await release.Task.ConfigureAwait(false);
                }
            );
            var (clientDuplex, serverDuplex) = CreatePairWithAddress(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                IPAddress.Loopback
            );
            await using var server = new SessionServer(
                serverDuplex,
                new SessionOptions
                {
                    TimeProvider = time,
                    RateLimiter = limiter,
                    RateLimitTimeout = TimeSpan.Zero,
                },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );
            server.Start();
            await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

            var channel = await OpenRawAsync(clientDuplex, "v1/items/client", [])
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromSeconds(10));
            await clientDuplex
                .Control.WriteAsync(
                    FrameBytes.Encode(
                        FrameType.Refresh,
                        clientDuplex.Codec,
                        static (codec, output) =>
                            ProtocolCodec.WriteRefresh(codec, output, new Refresh("member-demoted"))
                    ),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            var refreshed = await ReadRawFrameAsync(clientDuplex.Control)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, "expected REFRESHED");

            release.TrySetResult(true);
            var problemFrame = await ReadRawFrameAsync(channel)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(problemFrame is { Type: FrameType.Problem }, "expected 403 PROBLEM");
            Expect.That(
                ReadProblem(clientDuplex.Codec, problemFrame!).Status == 403,
                "expected 403"
            );

            // Refresh back to member-renewed (later expiry) and verify the claim was released so a second channel opens.
            time.Advance(TimeSpan.FromSeconds(10));
            await clientDuplex
                .Control.WriteAsync(
                    FrameBytes.Encode(
                        FrameType.Refresh,
                        clientDuplex.Codec,
                        static (codec, output) =>
                            ProtocolCodec.WriteRefresh(codec, output, new Refresh("member-renewed"))
                    ),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            var restored = await ReadRawFrameAsync(clientDuplex.Control)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(restored is { Type: FrameType.Refreshed }, "expected REFRESHED");

            _ = await OpenRawAsync(clientDuplex, "v1/items/client", []).ConfigureAwait(false);
            var ready = await server
                .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(ready, "second channel must open after post-refresh 403 released claim");
        }
    }

    [Test]
    public async Task RateLimit_SynchronousDenialOverTimeoutWindow_StillAnswers429()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var limiter = new DelegateRateLimiter(
            (_, _) =>
            {
                time.Advance(TimeSpan.FromMilliseconds(20));
                return new ValueTask<bool>(false);
            }
        );
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions { TimeProvider = time, RateLimiter = limiter },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
            .ConfigureAwait(false);
        var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, "expected 429 PROBLEM");
        var problem = ReadProblem(clientDuplex.Codec, frame!);
        Expect.That(problem.Status == 429 && problem.Title == "too-many-calls", problem.Title);
        Expect.That(handler.Calls == 0, "handler must not run on synchronous 429 denial");
    }

    [Test]
    public async Task ClientChannel_ResetDuringHeldAuthorizerOutsideRateLimitCheck_ReleasesClaimImmediately()
    {
        foreach (var withLimiter in new[] { true, false })
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var authHeld = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseAuth = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiterEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseLimiter = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var authCalls = 0;
            var authorizer = new DelegateAuthorizer(
                async (_, _, _) =>
                {
                    if (Interlocked.Increment(ref authCalls) == 2)
                    {
                        authHeld.TrySetResult();
                        return await releaseAuth.Task.ConfigureAwait(false);
                    }

                    return true;
                }
            );
            IOpenTransportRateLimiter? limiter = withLimiter
                ? new DelegateRateLimiter(
                    async (_, _) =>
                    {
                        if (limiterEntered.TrySetResult())
                        {
                            return await releaseLimiter.Task.ConfigureAwait(false);
                        }

                        return true;
                    }
                )
                : null;

            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebSocket,
                SessionCodecKind.MessagePack
            );
            var observableServer = new ResetObservableSession(pair.Server);
            await using var server = new SessionServer(
                observableServer,
                new SessionOptions
                {
                    TimeProvider = time,
                    Authorizer = authorizer,
                    RateLimiter = limiter,
                    RateLimitTimeout = TimeSpan.Zero,
                },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );

            var joinReached = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var allowJoin = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            if (!withLimiter)
            {
                server.BeforeLiveJoin = () =>
                {
                    if (joinReached.TrySetResult())
                    {
                        allowJoin.Task.GetAwaiter().GetResult();
                    }
                };
            }

            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            var first = await OpenRawWithoutEndAsync(pair.Client, "v1/items/client", [])
                .ConfigureAwait(false);
            if (withLimiter)
            {
                await limiterEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            }
            else
            {
                await joinReached.Task.WaitAsync(Wait).ConfigureAwait(false);
            }

            time.Advance(TimeSpan.FromSeconds(10));
            await pair
                .Client.Control.WriteAsync(
                    FrameBytes.Encode(
                        FrameType.Refresh,
                        pair.Client.Codec,
                        static (codec, output) =>
                            ProtocolCodec.WriteRefresh(codec, output, new Refresh("member-renewed"))
                    ),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            var refreshed = await ReadRawFrameAsync(pair.Client.Control)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, "expected REFRESHED");

            if (withLimiter)
            {
                releaseLimiter.TrySetResult(true);
            }
            else
            {
                allowJoin.TrySetResult();
            }

            await authHeld.Task.WaitAsync(Wait).ConfigureAwait(false);

            await first
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
            observableServer.NotifyLastStreamReset(StreamResetCode.Cancel);

            // Second channel must open BEFORE the held authorizer returns.
            _ = await OpenRawAsync(pair.Client, "v1/items/client", []).ConfigureAwait(false);
            var ready = await server
                .WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                ready,
                $"second channel must open while authorizer held (limiter={withLimiter})"
            );
            releaseAuth.TrySetResult(true);
        }
    }

    [Test]
    public async Task RateLimitFault_ReportsTelemetryAndHostCallbackOnceOnTimeoutAndException()
    {
        var telemetryCount = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                instrument.Meter.Name == SessionTelemetry.Name
                && instrument.Name == SessionTelemetry.RateLimitFaultsName
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, measurement, _, _) => Interlocked.Add(ref telemetryCount, measurement)
        );
        listener.Start();

        var callbackCalls = 0;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limiter = new DelegateRateLimiter(
            async (_, ct) =>
            {
                var delay = Task.Delay(Timeout.InfiniteTimeSpan, ct);
                entered.TrySetResult();
                try
                {
                    await delay.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("post-timeout-throw");
                }

                return true;
            }
        );
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );
        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions
            {
                TimeProvider = time,
                RateLimiter = limiter,
                OnRateLimiterFailed = (_, _) => Interlocked.Increment(ref callbackCalls),
            },
            new TestTokens(),
            new DeskCatalog(),
            new RecordingHandler()
        );
        server.Start();
        await HandshakeRawAsync(clientDuplex, "member").ConfigureAwait(false);

        var stream = await OpenRawAsync(clientDuplex, "v1/public/welcome", [])
            .ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(20));

        var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.End }, "fail-open timeout must let call through");
        Expect.That(
            Volatile.Read(ref callbackCalls) == 1,
            $"expected 1 callback, got {callbackCalls}"
        );
        Expect.That(
            Interlocked.Read(ref telemetryCount) >= 1,
            $"expected telemetry count >= 1, got {telemetryCount}"
        );
    }

    private sealed class DelegateAuthorizer(
        Func<SessionPrincipal?, OperationDescriptor, CancellationToken, ValueTask<bool>> authorize
    ) : IOpenTransportAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        ) => authorize(principal, operation, cancellationToken);
    }

    [Test]
    public async Task SessionEndDuringRateLimit_CancelsClientChannelAndIncompleteUnary_KeepsCompleteUnary()
    {
        // (a) Incomplete unary (no END) is cancelled immediately when session ends delivering.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new BlockingCancelRateLimiter(entered, cancelled);
            var handler = new RecordingHandler();
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            await using var server = new SessionServer(
                pair.Server,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                handler
            );
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            _ = await OpenRawWithoutEndAsync(pair.Client, "v1/public/welcome", [])
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            ((ILostConnection)pair.Client).LoseConnection();
            await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(handler.Calls == 0, "incomplete unary must not start after session end");
        }

        // (b) Client channel is cancelled immediately when session ends delivering.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new BlockingCancelRateLimiter(entered, cancelled);
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            await using var server = new SessionServer(
                pair.Server,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                new RecordingHandler()
            );
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            _ = await OpenRawAsync(pair.Client, "v1/items/client", []).ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            ((ILostConnection)pair.Client).LoseConnection();
            await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
        }

        // (c) Complete unary (with END) is NOT cancelled at session end and starts handler when allowed.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var handlerStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new DelegateRateLimiter(
                async (_, ct) =>
                {
                    entered.TrySetResult();
                    using var registration = ct.Register(() => cancelled.TrySetResult());
                    return await release.Task.ConfigureAwait(false);
                }
            );
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebSocket,
                SessionCodecKind.MessagePack
            );
            var handler = new SignallingHandler(handlerStarted);
            await using var server = new SessionServer(
                pair.Server,
                new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
                new TestTokens(),
                new DeskCatalog(),
                handler
            );
            server.Start();
            await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

            _ = await OpenRawAsync(pair.Client, "v1/public/welcome", []).ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

            ((ILostConnection)pair.Client).LoseConnection();
            await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                !cancelled.Task.IsCompleted,
                "complete unary check must not be cancelled at session end"
            );

            release.TrySetResult(true);
            await handlerStarted.Task.WaitAsync(Wait).ConfigureAwait(false);
        }
    }

    /// <summary>operations.json / OT-SES-321: incomplete FileDownload held in OT-SES-317 is cancelled on session end and dropped.</summary>
    [Test]
    public async Task SessionEndDuringRateLimit_CancelsIncompleteFileDownloadWithoutInvokingHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new BlockingCancelRateLimiter(entered, cancelled);
        var handler = new RecordingHandler();
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { RateLimiter = limiter, RateLimitTimeout = TimeSpan.Zero },
            new TestTokens(),
            new DeskCatalog(),
            handler
        );
        server.Start();
        await HandshakeRawAsync(pair.Client, "member").ConfigureAwait(false);

        var id = new OpenParameter(
            "id",
            new SlotValue.UuidValue(Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b"))
        );
        _ = await OpenRawWithoutEndAsync(pair.Client, "v1/items/file/{id}", [id])
            .ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        ((ILostConnection)pair.Client).LoseConnection();
        await cancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            handler.Calls == 0,
            "incomplete file-download must not start after session end"
        );
    }

    /// <summary>session.json::rate-limit-timeout-negative-refused</summary>
    [Test]
    public void Scenario_RateLimitTimeoutNegativeRefused()
    {
        var threw = false;
        try
        {
            new SessionOptions { RateLimitTimeout = TimeSpan.FromMilliseconds(-1) }.Validate();
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        Expect.That(threw, "negative RateLimitTimeout must be refused");
    }

    /// <summary>session.json::rate-limit-timeout-zero-accepted</summary>
    [Test]
    public void Scenario_RateLimitTimeoutZeroAccepted()
    {
        new SessionOptions { RateLimitTimeout = TimeSpan.Zero }.Validate();
    }

    /// <summary>session.json::rate-limit-timeout-above-30-seconds-accepted</summary>
    [Test]
    public void Scenario_RateLimitTimeoutAbove30SecondsAccepted()
    {
        new SessionOptions { RateLimitTimeout = TimeSpan.FromMilliseconds(60_000) }.Validate();
    }

    private sealed class SignallingHandler(TaskCompletionSource started) : IOperationHandler
    {
        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            _ = operation;
            _ = cancellationToken;
            started.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegateRateLimiter(
        Func<CallRateLimitContext, CancellationToken, ValueTask<bool>> allow
    ) : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        ) => allow(context, cancellationToken);
    }
}
