using System;
using System.Collections.Generic;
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
internal sealed class RateLimiterTests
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
    public async Task LimiterException_FailsClosedWith500InternalErrorAndNeverLeaksMessage()
    {
        var limiter = new ScriptableRateLimiter
        {
            ThrowOnCall = new InvalidOperationException("sensitive-limiter-failure-details"),
        };
        var handler = new RecordingHandler();
        var (clientDuplex, serverDuplex) = CreatePairWithAddress(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack,
            IPAddress.Loopback
        );

        await using var server = new SessionServer(
            serverDuplex,
            new SessionOptions { RateLimiter = limiter },
            new TestTokens(),
            new DeskCatalog(),
            handler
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
        Expect.That(handler.Calls == 0, "handler must not run when limiter throws");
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
            new SessionOptions { RateLimiter = limiter },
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
                new SessionOptions { RateLimiter = limiter },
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
                new SessionOptions { RateLimiter = limiter },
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
            new SessionOptions { RateLimiter = limiter },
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
}
