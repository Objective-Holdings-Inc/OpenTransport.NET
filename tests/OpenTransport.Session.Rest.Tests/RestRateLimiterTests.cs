using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// Per-call rate limiting (<see cref="IOpenTransportRateLimiter"/>) and <see cref="CallContext.RemoteAddress"/>
/// on the REST binding (issue #255).
/// </summary>
internal sealed partial class RestRateLimiterTests
{
    [Test]
    public async Task CallContext_PopulatesRemoteAddressFromHttpContext()
    {
        var remote = IPAddress.Parse("203.0.113.42");
        IPAddress? observedInHandler = null;
        await using var host = await StartCustomHostAsync(
                remoteAddress: remote,
                onHandler: ctx => observedInHandler = ctx.RemoteAddress
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        Expect.That(
            Equals(observedInHandler, remote),
            $"expected {remote}, got {observedInHandler}"
        );
    }

    [Test]
    public async Task UnsetRateLimiter_DefaultsToNoOp()
    {
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId, principal: "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        Expect.That(handlerRuns == 1, $"handler ran {handlerRuns}");
    }

    [Test]
    public async Task AuthenticatedAndAnonymousCalls_PassPrincipalAndRemoteAddress_DenialReturns429()
    {
        var remote = IPAddress.Parse("198.51.100.77");
        var limiter = new RecordingRateLimiter { NextResult = false };
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: remote,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        // Authenticated call denied -> 429 too-many-calls + Cache-Control: no-store
        var authDenied = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId, principal: "member")
            .ConfigureAwait(false);
        Expect.That(authDenied.Status == 429, $"expected 429, got {authDenied.Status}");
        Expect.That(
            authDenied.Header("Content-Type") == "application/problem+json",
            authDenied.Header("Content-Type") ?? "<null>"
        );
        Expect.That(authDenied.Header("Cache-Control") == "no-store", "missing no-store");
        var authProblem = RestHttp.ReadProblem(authDenied.Body, SessionCodecKind.Json);
        Expect.That(
            authProblem.Status == 429 && authProblem.Title == "too-many-calls",
            authProblem.Title
        );
        Expect.That(
            authProblem.Type == "https://opentransport.dev/problems/too-many-calls",
            authProblem.Type
        );
        Expect.That(authProblem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run on 429");
        Expect.That(limiter.Observed.Count == 1, $"observed {limiter.Observed.Count}");
        Expect.That(limiter.Observed[0].Principal?.Subject == "s1", "principal mismatch");
        Expect.That(Equals(limiter.Observed[0].RemoteAddress, remote), "remote address mismatch");
        Expect.That(limiter.Observed[0].Transport == CallTransportKind.Rest, "transport mismatch");
        Expect.That(limiter.Observed[0].OperationKey == "v1/items/get/{id}", "operation mismatch");

        // MessagePack Accept negotiation returns application/problem+msgpack
        var mpDenied = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId,
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/msgpack" }
            )
            .ConfigureAwait(false);
        Expect.That(mpDenied.Status == 429, $"expected 429, got {mpDenied.Status}");
        Expect.That(
            mpDenied.Header("Content-Type") == "application/problem+msgpack",
            mpDenied.Header("Content-Type") ?? "<null>"
        );
        var mpProblem = RestHttp.ReadProblem(mpDenied.Body, SessionCodecKind.MessagePack);
        Expect.That(
            mpProblem.Status == 429 && mpProblem.Title == "too-many-calls",
            mpProblem.Title
        );

        // Anonymous call denied -> Principal is null, RemoteAddress is set
        var anonDenied = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(anonDenied.Status == 429, $"expected 429, got {anonDenied.Status}");
        Expect.That(handlerRuns == 0, "handler must not run on anonymous 429");
        Expect.That(limiter.Observed[^1].Principal is null, "anonymous principal must be null");
        Expect.That(Equals(limiter.Observed[^1].RemoteAddress, remote), "anonymous remote address");

        // Allowed call -> handler runs
        limiter.NextResult = true;
        var allowed = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(allowed.Status == 200, $"expected 200, got {allowed.Status}");
        Expect.That(handlerRuns == 1, $"handler ran {handlerRuns}");
    }

    [Test]
    public async Task DiRegisteredRateLimiter_IsInvokedWhenOptionsRateLimiterIsUnset()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                configureServices: services =>
                    services.AddSingleton<IOpenTransportRateLimiter>(limiter),
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 429, $"expected 429, got {answer.Status}");
        Expect.That(handlerRuns == 0, "handler must not run");
        Expect.That(limiter.Observed.Count == 1, $"observed {limiter.Observed.Count}");
    }

    [Test]
    public async Task AuthAndRoleChecksRunBeforeRateLimiterOnRest()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter
            )
            .ConfigureAwait(false);

        var unauth = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId)
            .ConfigureAwait(false);
        Expect.That(unauth.Status == 401, $"expected 401, got {unauth.Status}");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run on 401");

        var forbidden = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId, principal: "outsider")
            .ConfigureAwait(false);
        Expect.That(forbidden.Status == 403, $"expected 403, got {forbidden.Status}");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run on 403");
    }

    [Test]
    public async Task LimiterException_FailsOpenByDefaultAndFailsClosedWhenFailureModeDeny()
    {
        var limiter = new RecordingRateLimiter
        {
            ThrowOnCall = new InvalidOperationException("secret-rest-limiter-error"),
        };

        // Default failureModeDeny = false (OT-SES-317, OT-SES-803 step 9, P140): hook exception lets call through.
        var failOpenRuns = 0;
        await using var failOpenHost = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref failOpenRuns)
            )
            .ConfigureAwait(false);

        var openAnswer = await RestHttp
            .SendAsync(failOpenHost.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(openAnswer.Status == 200, $"expected 200, got {openAnswer.Status}");
        Expect.That(failOpenRuns == 1, "handler must run when failureModeDeny is false");

        // failureModeDeny = true: answers 500 internal-error with detail null and never invokes handler.
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                failureModeDeny: true
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 500, $"expected 500, got {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 500 && problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, "exception message must not leak");
        Expect.That(handlerRuns == 0, "handler must not run when failureModeDeny is true");
    }

    [Test]
    public async Task LimiterCancellation_PropagatesOperationCanceledExceptionAndBlocksHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new BlockingCancelRestRateLimiter(entered, cancelled);
        var handlerRuns = 0;
        var descriptor = new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null);
        var op = new RestOperation(
            "GET",
            "v1/public/welcome",
            descriptor,
            (invocation, _) =>
            {
                Interlocked.Increment(ref handlerRuns);
                invocation.CompleteUnary(Wires.JsonString("welcome"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(new RestValidator())
        {
            RateLimiter = limiter,
            RateLimitTimeout = TimeSpan.Zero,
        };

        using var cts = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/public/welcome";
        context.RequestAborted = cts.Token;

        var handling = RestEndpointRuntime.HandleAsync(context, op, RestHost.Start(options));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);

        var threwCanceled = false;
        try
        {
            await handling.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threwCanceled = true;
        }

        Expect.That(threwCanceled, "expected OperationCanceledException to propagate");
        Expect.That(cancelled.Task.IsCompleted, "limiter must observe cancellation");
        Expect.That(handlerRuns == 0, "handler must not run after cancellation");
    }

    [Test]
    public async Task IPv4MappedIPv6Address_IsNormalizedToIPv4OnRest()
    {
        var mapped = IPAddress.Parse("::ffff:203.0.113.42");
        var expected = IPAddress.Parse("203.0.113.42");
        var limiter = new RecordingRateLimiter { NextResult = true };
        IPAddress? observedInHandler = null;
        await using var host = await StartCustomHostAsync(
                remoteAddress: mapped,
                rateLimiter: limiter,
                onHandler: ctx => observedInHandler = ctx.RemoteAddress
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
        Expect.That(Equals(observedInHandler, expected), $"handler: {observedInHandler}");
        Expect.That(
            Equals(limiter.Observed[0].RemoteAddress, expected),
            $"limiter: {limiter.Observed[0].RemoteAddress}"
        );
    }

    [Test]
    public async Task ExplicitOptionsRateLimiter_WinsOverDiRegisteredLimiterOnRest()
    {
        var explicitLimiter = new RecordingRateLimiter { NextResult = false };
        var diLimiter = new RecordingRateLimiter { NextResult = true };
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: explicitLimiter,
                configureServices: services =>
                    services.AddSingleton<IOpenTransportRateLimiter>(diLimiter),
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(
            answer.Status == 429,
            $"expected 429 from explicit limiter, got {answer.Status}"
        );
        Expect.That(explicitLimiter.Observed.Count == 1, "explicit limiter must run");
        Expect.That(
            diLimiter.Observed.Count == 0,
            "DI limiter must not run when explicit option is set"
        );
        Expect.That(handlerRuns == 0, "handler must not run");
    }

    [Test]
    public async Task LimiterIgnoringToken_RechecksRequestAbortedBeforeRunningHandler()
    {
        var handlerRuns = 0;
        var descriptor = new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null);
        var op = new RestOperation(
            "GET",
            "v1/public/welcome",
            descriptor,
            (invocation, _) =>
            {
                Interlocked.Increment(ref handlerRuns);
                invocation.CompleteUnary(Wires.JsonString("welcome"));
                return ValueTask.CompletedTask;
            }
        );
        var options = new RestHostOptions(new RestValidator())
        {
            RateLimiter = new TokenIgnoringAllowLimiter(),
        };

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().ConfigureAwait(false);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/v1/public/welcome";
        context.RequestAborted = cts.Token;

        var threwCanceled = false;
        try
        {
            await RestEndpointRuntime
                .HandleAsync(context, op, RestHost.Start(options))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threwCanceled = true;
        }

        Expect.That(
            threwCanceled,
            "expected OperationCanceledException after RequestAborted recheck"
        );
        Expect.That(handlerRuns == 0, "handler must not run after client abort");
    }

    private sealed class TokenIgnoringAllowLimiter : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            _ = cancellationToken;
            return new ValueTask<bool>(true);
        }
    }

    private static async Task<CustomRestHost> StartCustomHostAsync(
        IPAddress? remoteAddress,
        IOpenTransportRateLimiter? rateLimiter = null,
        Action<IServiceCollection>? configureServices = null,
        Action<CallContext>? onHandler = null,
        TimeProvider? timeProvider = null,
        Func<bool>? isDraining = null,
        TimeSpan? rateLimitTimeout = null,
        bool failureModeDeny = false,
        TimeSpan? requestTimeout = null,
        bool mapAudit = false,
        int messageLimit = SessionLimits.MessagePayload
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var validator = new RestValidator();
        builder.Services.AddSingleton(validator);
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        if (remoteAddress is not null)
        {
            app.Use(
                async (context, next) =>
                {
                    context.Connection.RemoteIpAddress = remoteAddress;
                    await next().ConfigureAwait(false);
                }
            );
        }

        var options = new RestHostOptions(
            validator,
            timeProvider: timeProvider,
            isDraining: isDraining,
            messageLimit: messageLimit
        )
        {
            RateLimiter = rateLimiter,
            RateLimitTimeout =
                rateLimitTimeout
                ?? TimeSpan.FromMilliseconds(SessionLimits.RateLimitTimeoutMilliseconds),
            FailureModeDeny = failureModeDeny,
            RequestTimeout = requestTimeout,
        };
        var restHost = RestHost.Start(options);
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/items/get/{id}",
                new OperationDescriptor(
                    "v1/items/get/{id}",
                    CallShape.Unary,
                    [new ParameterSlot("id", SlotKind.Uuid)],
                    ["member"],
                    problems: [404]
                ),
                (invocation, _) =>
                {
                    onHandler?.Invoke(invocation.Context);
                    invocation.CompleteUnary(Wires.Item(invocation.Codec, Wires.ItemId, "ok"));
                    return ValueTask.CompletedTask;
                }
            ),
            restHost
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/public/welcome",
                new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null),
                (invocation, _) =>
                {
                    onHandler?.Invoke(invocation.Context);
                    invocation.CompleteUnary(Wires.JsonString("welcome"));
                    return ValueTask.CompletedTask;
                }
            ),
            restHost
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/items",
                new OperationDescriptor(
                    "v1/items",
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [400]
                ),
                (invocation, _) =>
                {
                    // Fail closed: if step 10 ever runs before rate-limit/drain and a malformed body
                    // reaches invoke, answer 400 invalid-data instead of silently succeeding.
                    try
                    {
                        using var document = JsonDocument.Parse(invocation.RequestBody);
                        if (document.RootElement.ValueKind == JsonValueKind.Undefined)
                        {
                            invocation.CompleteProblem(ProblemCodes.Create(400, "invalid-data"));
                            return ValueTask.CompletedTask;
                        }
                    }
                    catch (JsonException)
                    {
                        invocation.CompleteProblem(ProblemCodes.Create(400, "invalid-data"));
                        return ValueTask.CompletedTask;
                    }

                    onHandler?.Invoke(invocation.Context);
                    invocation.CompleteUnary(Wires.JsonString("created"));
                    return ValueTask.CompletedTask;
                }
            ),
            restHost
        );
        if (mapAudit)
        {
            app.MapOpenTransportRest(
                new RestOperation(
                    "GET",
                    "v1/items/audit",
                    new OperationDescriptor("v1/items/audit", CallShape.Unary, [], ["admin"]),
                    (invocation, _) =>
                    {
                        onHandler?.Invoke(invocation.Context);
                        invocation.CompleteUnary(Wires.JsonString("audit"));
                        return ValueTask.CompletedTask;
                    }
                ),
                restHost
            );
        }

        await app.StartAsync().ConfigureAwait(false);
        return new CustomRestHost(app, app.GetTestClient(), restHost);
    }

    private sealed class CustomRestHost(WebApplication app, HttpClient client, RestHost restHost)
        : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        internal RestHost RestHost { get; } = restHost;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await RestHost.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RecordingRateLimiter : IOpenTransportRateLimiter
    {
        internal List<CallRateLimitContext> Observed { get; } = [];
        internal bool NextResult { get; set; } = true;
        internal Exception? ThrowOnCall { get; set; }

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            Observed.Add(context);
            if (ThrowOnCall is not null)
            {
                throw ThrowOnCall;
            }

            return new ValueTask<bool>(NextResult);
        }
    }

    private sealed class BlockingCancelRestRateLimiter(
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
    public async Task RestRateLimitTimeout_FailOpenAndFailClosed_AndDiscardsLateResult()
    {
        await RunRateLimitTimeoutCaseAsync(deny: false).ConfigureAwait(false);
        await RunRateLimitTimeoutCaseAsync(deny: true).ConfigureAwait(false);
    }

    private static async Task RunRateLimitTimeoutCaseAsync(bool deny)
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new DelegateRestRateLimiter(
            async (_, ct) =>
            {
                entered.TrySetResult();
                using var registration = ct.Register(() => cancelled.TrySetResult());
                return await release.Task.ConfigureAwait(false);
            }
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time,
                failureModeDeny: deny
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromMilliseconds(19));
        Expect.That(!cancelled.Task.IsCompleted, "must not time out at 19 ms");
        Expect.That(Volatile.Read(ref handlerRuns) == 0, "handler must not run at 19 ms");

        time.Advance(TimeSpan.FromMilliseconds(1));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!deny)
        {
            Expect.That(answer.Status == 200, $"expected 200, got {answer.Status}");
            Expect.That(Volatile.Read(ref handlerRuns) == 1, "fail-open timeout must run");
        }
        else
        {
            Expect.That(answer.Status == 500, $"expected 500, got {answer.Status}");
            var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
            Expect.That(problem.Status == 500 && problem.Title == "internal-error", problem.Title);
            Expect.That(problem.Detail is null, "detail must be null");
            Expect.That(Volatile.Read(ref handlerRuns) == 0, "fail-closed must not run");
            // Late allow after the timeout must be discarded.
            release.TrySetResult(true);
            Expect.That(
                Volatile.Read(ref handlerRuns) == 0,
                "late allow after fail-closed timeout must not invoke the handler"
            );
            return;
        }

        release.TrySetResult(false);
    }

    [Test]
    public async Task RestRateLimitTimeout_HookSwallowingCancellationCannotBypassFailureMode()
    {
        await RunHookSwallowingCaseAsync(
                deny: true,
                lateReturn: true,
                expectedStatus: 500,
                expectedRuns: 0
            )
            .ConfigureAwait(false);
        await RunHookSwallowingCaseAsync(
                deny: false,
                lateReturn: false,
                expectedStatus: 200,
                expectedRuns: 1
            )
            .ConfigureAwait(false);
    }

    private static async Task RunHookSwallowingCaseAsync(
        bool deny,
        bool lateReturn,
        int expectedStatus,
        int expectedRuns
    )
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limiter = new DelegateRestRateLimiter(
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
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time,
                failureModeDeny: deny
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromMilliseconds(20));

        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            answer.Status == expectedStatus,
            $"deny={deny} lateReturn={lateReturn}: expected {expectedStatus}, got {answer.Status}"
        );
        Expect.That(
            Volatile.Read(ref handlerRuns) == expectedRuns,
            $"expected {expectedRuns} handler runs, got {handlerRuns}"
        );
    }

    [Test]
    public async Task RestRateLimit_SynchronousDenialOverTimeoutWindow_StillAnswers429()
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var limiter = new DelegateRestRateLimiter(
            (_, _) =>
            {
                time.Advance(TimeSpan.FromMilliseconds(20));
                return new ValueTask<bool>(false);
            }
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 429, $"expected 429, got {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 429 && problem.Title == "too-many-calls", problem.Title);
        Expect.That(Volatile.Read(ref handlerRuns) == 0, "handler must not run on 429");
    }

    [Test]
    public async Task RestRateLimitTimeout_LogsFailure()
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        var hostEvents = new List<(string Category, LogLevel Level, int EventId)>();
        using var loggerProvider = new EventRecordingLoggerProvider(hostEvents);
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                configureServices: services =>
                    services.AddSingleton<ILoggerProvider>(loggerProvider),
                timeProvider: time
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromMilliseconds(20));
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 200, $"expected 200 fail-open, got {answer.Status}");
        bool sawRestLog;
        lock (hostEvents)
        {
            sawRestLog = hostEvents.Exists(static e =>
                e.Category == RestLog.Category && e.Level == LogLevel.Error && e.EventId == 3
            );
        }

        Expect.That(sawRestLog, "expected RestLog event 3 on rate-limiter timeout");
        release.TrySetResult(false);
    }

    private sealed class EventRecordingLoggerProvider(
        List<(string Category, LogLevel Level, int EventId)> events
    ) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            new EventRecordingLogger(categoryName, events);

        public void Dispose() { }
    }

    private sealed class EventRecordingLogger(
        string category,
        List<(string Category, LogLevel Level, int EventId)> events
    ) : ILogger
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
            _ = state;
            _ = exception;
            _ = formatter;
            lock (events)
            {
                events.Add((category, logLevel, eventId.Id));
            }
        }
    }

    private sealed class ManualRestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _utcNow.UtcTicks;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        internal void Advance(TimeSpan delta)
        {
            List<ManualTimer> due = [];
            lock (_gate)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    if (timer.Due <= _utcNow)
                    {
                        due.Add(timer);
                    }
                }

                foreach (var timer in due)
                {
                    _timers.Remove(timer);
                    timer.Due = DateTimeOffset.MaxValue;
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private void Register(ManualTimer timer, TimeSpan dueTime)
        {
            var fireNow = false;
            lock (_gate)
            {
                _timers.Remove(timer);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    timer.Due = DateTimeOffset.MaxValue;
                }
                else if (dueTime <= TimeSpan.Zero)
                {
                    timer.Due = DateTimeOffset.MaxValue;
                    fireNow = true;
                }
                else
                {
                    timer.Due = _utcNow + dueTime;
                    _timers.Add(timer);
                }
            }

            if (fireNow)
            {
                timer.Fire();
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
                timer.Due = DateTimeOffset.MaxValue;
            }
        }

        private sealed class ManualTimer(
            ManualRestTimeProvider owner,
            TimerCallback callback,
            object? state
        ) : ITimer
        {
            internal DateTimeOffset Due { get; set; } = DateTimeOffset.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _ = period;
                owner.Register(this, dueTime);
                return true;
            }

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            internal void Fire() => callback(state);
        }
    }

    [Test]
    public void RestHostOptions_RateLimitTimeoutValidation()
    {
        var defaults = new RestHostOptions(new RestValidator());
        Expect.That(
            defaults.RateLimitTimeout == TimeSpan.FromMilliseconds(20),
            $"default RateLimitTimeout={defaults.RateLimitTimeout}"
        );
        Expect.That(!defaults.FailureModeDeny, "default FailureModeDeny must be false");

        _ = new RestHostOptions(new RestValidator()) { RateLimitTimeout = TimeSpan.Zero };
        _ = new RestHostOptions(new RestValidator()) { RateLimitTimeout = TimeSpan.FromDays(100) };

        var threw = false;
        try
        {
            _ = new RestHostOptions(new RestValidator())
            {
                RateLimitTimeout = TimeSpan.FromMilliseconds(-1),
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        Expect.That(threw, "negative RateLimitTimeout must be refused at construction");
    }

    [Test]
    public async Task DrainStartingDuringRateLimitCheck_Answers503UnavailableAndDoesNotRunHandler()
    {
        var draining = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var request = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        Volatile.Write(ref draining, true);
        release.TrySetResult(true);

        var answer = await request.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 503 && problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run when host started draining");
    }

    /// <summary>B3: post-rate-limit drain/dispose 503 write uses response token and host.IsDisposed.</summary>
    [Test]
    public async Task PostRateLimitDrainOrDispose_WriteProblemUsesResponseToken()
    {
        // (1) host disposed while check held -> 503 under response token path.
        {
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var limiter = new DelegateRestRateLimiter(
                async (_, _) =>
                {
                    entered.TrySetResult();
                    return await release.Task.ConfigureAwait(false);
                }
            );
            var handlerRuns = 0;
            await using var host = await StartCustomHostAsync(
                    remoteAddress: IPAddress.Loopback,
                    rateLimiter: limiter,
                    onHandler: _ => Interlocked.Increment(ref handlerRuns),
                    rateLimitTimeout: TimeSpan.Zero
                )
                .ConfigureAwait(false);

            var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await host.RestHost.DisposeAsync().ConfigureAwait(false);
            release.TrySetResult(true);
            var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Expect.That(answer.Status == 503, $"expected 503 after dispose, got {answer.Status}");
            var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
            Expect.That(problem.Status == 503 && problem.Title == "unavailable", problem.Title);
            Expect.That(handlerRuns == 0, "handler must not run after host dispose");
        }

        // (2) drain during held check: 503 PROBLEM write uses the response token
        // (RequestTimeout / TerminalWriteDeadline). A stalled body proves `, response: response`
        // at RestEndpointRuntime drain recheck is required — without it WriteAsync uses None and never aborts.
        {
            var wait = TimeSpan.FromSeconds(5);
            var clock = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var draining = false;
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var handlerRuns = 0;
            var limiter = new DelegateRestRateLimiter(
                async (_, _) =>
                {
                    entered.TrySetResult();
                    return await release.Task.ConfigureAwait(false);
                }
            );
            var operation = new RestOperation(
                "GET",
                "v1/public/welcome",
                new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null),
                (invocation, _) =>
                {
                    Interlocked.Increment(ref handlerRuns);
                    invocation.CompleteUnary(Wires.JsonString("welcome"));
                    return ValueTask.CompletedTask;
                }
            );
            var options = new RestHostOptions(
                new RestValidator(),
                timeProvider: clock,
                isDraining: () => Volatile.Read(ref draining)
            )
            {
                RateLimiter = limiter,
                RateLimitTimeout = TimeSpan.Zero,
                RequestTimeout = TimeSpan.FromSeconds(5),
            };

            using var responseBody = new StalledWriteStream();
            using var lifetime = new RecordingLifetimeFeature();
            using var services = new ServiceCollection().BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = services };
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            context.Request.Method = "GET";
            context.Request.Path = "/v1/public/welcome";
            context.Request.Headers.Accept = "application/json";
            context.Response.Body = responseBody;

            var restHost = RestHost.Start(options, terminalWriteDeadline: TimeSpan.FromSeconds(5));
            await using var restHostLifetime = restHost.ConfigureAwait(false);
            var handleTask = RestEndpointRuntime.HandleAsync(context, operation, restHost);
            await entered.Task.WaitAsync(wait).ConfigureAwait(false);
            Volatile.Write(ref draining, true);
            release.TrySetResult(true);
            await responseBody.WriteStarted.WaitAsync(wait).ConfigureAwait(false);
            Expect.That(context.Response.StatusCode == 503, "drain 503 PROBLEM head before abort");
            Expect.That(!lifetime.Aborted, "503 PROBLEM body is offered before any abort");
            Expect.That(handlerRuns == 0, "handler must not run after drain");
            clock.Advance(TimeSpan.FromSeconds(5));
            var cancelled = false;
            try
            {
                await handleTask.WaitAsync(wait).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Expect.That(
                cancelled,
                "stalled drain 503 PROBLEM write must end with OperationCanceledException after Abort"
            );
            Expect.That(
                lifetime.Aborted,
                "context.Abort() when response token cancels stalled write"
            );
            Expect.That(handlerRuns == 0, "handler must not run after abort");
        }
    }

    /// <summary>S1: WithCorsPolicyName copies RateLimitTimeout and FailureModeDeny (every property).</summary>
    [Test]
    public void WithCorsPolicyName_CopiesEveryRestHostOptionsProperty()
    {
        var validator = new RestValidator();
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        Func<bool> draining = static () => false;
        var limiter = new RecordingRateLimiter();
        var mapper = new FixedProblemMapper();
        var authorizer = new AlwaysAllowAuthorizer();
        Action<RestOperation, Microsoft.AspNetCore.Builder.IEndpointConventionBuilder> configure =
            static (_, _) => { };
        var original = new RestHostOptions(
            validator,
            timeProvider: time,
            isDraining: draining,
            messageLimit: 1024,
            authorizer: authorizer,
            clientStreamLimit: 2048
        )
        {
            RateLimiter = limiter,
            RateLimitTimeout = TimeSpan.FromMilliseconds(50),
            FailureModeDeny = true,
            ExceptionMapper = mapper,
            CorsPolicyName = "original",
            RequestTimeout = TimeSpan.FromSeconds(3),
            OperationOptions = new Dictionary<string, RestOperationOptions>
            {
                ["v1/public/welcome"] = new RestOperationOptions { MessageLimit = 512 },
            },
            ConfigureEndpoint = configure,
        };

        var copied = original.WithCorsPolicyName("renamed");
        Expect.That(copied.CorsPolicyName == "renamed", "CorsPolicyName replaced");
        Expect.That(ReferenceEquals(copied.Validator, original.Validator), "Validator");
        Expect.That(ReferenceEquals(copied.TimeProvider, original.TimeProvider), "TimeProvider");
        Expect.That(ReferenceEquals(copied.IsDraining, original.IsDraining), "IsDraining");
        Expect.That(copied.MessageLimit == original.MessageLimit, "MessageLimit");
        Expect.That(ReferenceEquals(copied.Authorizer, original.Authorizer), "Authorizer");
        Expect.That(copied.ClientStreamLimit == original.ClientStreamLimit, "ClientStreamLimit");
        Expect.That(ReferenceEquals(copied.RateLimiter, original.RateLimiter), "RateLimiter");
        Expect.That(copied.RateLimitTimeout == original.RateLimitTimeout, "RateLimitTimeout");
        Expect.That(copied.FailureModeDeny == original.FailureModeDeny, "FailureModeDeny");
        Expect.That(
            ReferenceEquals(copied.ExceptionMapper, original.ExceptionMapper),
            "ExceptionMapper"
        );
        Expect.That(copied.RequestTimeout == original.RequestTimeout, "RequestTimeout");
        Expect.That(
            ReferenceEquals(copied.ConfigureEndpoint, original.ConfigureEndpoint),
            "ConfigureEndpoint"
        );
        Expect.That(
            copied.OperationOptions.Count == original.OperationOptions.Count
                && copied.OperationOptions["v1/public/welcome"].MessageLimit == 512,
            "OperationOptions"
        );

        var covered = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(RestHostOptions.Validator),
            nameof(RestHostOptions.TimeProvider),
            nameof(RestHostOptions.IsDraining),
            nameof(RestHostOptions.MessageLimit),
            nameof(RestHostOptions.Authorizer),
            nameof(RestHostOptions.ClientStreamLimit),
            nameof(RestHostOptions.RateLimiter),
            nameof(RestHostOptions.RateLimitTimeout),
            nameof(RestHostOptions.FailureModeDeny),
            nameof(RestHostOptions.ExceptionMapper),
            nameof(RestHostOptions.CorsPolicyName),
            nameof(RestHostOptions.RequestTimeout),
            nameof(RestHostOptions.OperationOptions),
            nameof(RestHostOptions.ConfigureEndpoint),
        };
        foreach (
            var prop in typeof(RestHostOptions).GetProperties(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
            )
        )
        {
            Expect.That(
                covered.Contains(prop.Name),
                $"RestHostOptions.{prop.Name} is not covered by WithCorsPolicyName_CopiesEveryRestHostOptionsProperty; update WithCorsPolicyName and this test."
            );
            if (prop.Name == nameof(RestHostOptions.CorsPolicyName))
            {
                continue;
            }

            if (prop.Name == nameof(RestHostOptions.OperationOptions))
            {
                Expect.That(
                    copied.OperationOptions.Count == original.OperationOptions.Count
                        && copied.OperationOptions["v1/public/welcome"].MessageLimit
                            == original.OperationOptions["v1/public/welcome"].MessageLimit,
                    "OperationOptions content must be preserved"
                );
                continue;
            }

            var left = prop.GetValue(original);
            var right = prop.GetValue(copied);
            Expect.That(
                Equals(left, right) || ReferenceEquals(left, right),
                $"WithCorsPolicyName dropped RestHostOptions.{prop.Name}: expected {left}, got {right}"
            );
        }
    }

    /// <summary>rest.json::rest-drain-403-before-503</summary>
    [Test]
    public async Task Scenario_RestDrain403Before503()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                isDraining: static () => true,
                mapAudit: true
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/audit", principal: "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 403, $"expected 403, got {answer.Status}");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run on 403 before drain");
    }

    /// <summary>rest.json::rest-drain-503-before-429</summary>
    [Test]
    public async Task Scenario_RestDrain503Before429()
    {
        var limiter = new RecordingRateLimiter { NextResult = false };
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                isDraining: static () => true
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + "0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b",
                principal: "member"
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(limiter.Observed.Count == 0, "limiter must not run when host already draining");
    }

    /// <summary>rest.json::rest-rate-limit-held-revoked-answers-401-at-once</summary>
    [Test]
    public async Task Scenario_RestRateLimitHeldRevokedAnswers401AtOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, ct) =>
            {
                entered.TrySetResult();
                using var reg = ct.Register(() => cancelled.TrySetResult());
                await release.Task.ConfigureAwait(false);
                throw new InvalidOperationException("late-limiter-result-after-revoke");
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/items/get/0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b",
            principal: "member"
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var revoked = await host
            .RestHost.RevokeBySubjectAsync("s1", RestValidator.Issuer)
            .ConfigureAwait(false);
        Expect.That(revoked >= 1, $"expected revoke count >= 1, got {revoked}");
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 401, $"expected 401, got {answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            answer.Header("WWW-Authenticate") ?? "<null>"
        );
        Expect.That(answer.Header("Cache-Control") == "no-store", "missing no-store");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        release.TrySetResult();
        Expect.That(handlerRuns == 0, "handler must not run after revoke");
    }

    /// <summary>rest.json::rest-rate-limit-held-expiry-answers-401-at-once</summary>
    [Test]
    public async Task Scenario_RestRateLimitHeldExpiryAnswers401AtOnce()
    {
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, ct) =>
            {
                await Task.Yield();
                entered.TrySetResult();
                using var reg = ct.Register(() => cancelled.TrySetResult());
                await release.Task.ConfigureAwait(false);
                throw new InvalidOperationException("late-limiter-result-after-expiry");
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time,
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/items/get/0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b",
            principal: "member"
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        // member token expires 300s after validation; default ExpiryGrace is 5s (OT-SES-225) → 305_000 ms.
        time.Advance(TimeSpan.FromMilliseconds(304_999));
        Expect.That(!cancelled.Task.IsCompleted, "must not cancel before grace");
        time.Advance(TimeSpan.FromMilliseconds(1));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 401, $"expected 401 on expiry, got {answer.Status}");
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            answer.Header("WWW-Authenticate") ?? "<null>"
        );
        Expect.That(answer.Header("Cache-Control") == "no-store", "missing no-store");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        release.TrySetResult();
        Expect.That(handlerRuns == 0, "handler must not run after expiry");
    }

    /// <summary>rest.json::rest-drain-starts-while-rate-limit-held-deny-answers-429</summary>
    [Test]
    public async Task Scenario_RestDrainStartsWhileHeld_DenyAnswers429()
    {
        var draining = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Volatile.Write(ref draining, true);
        release.TrySetResult(false);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            answer.Status == 429,
            $"expected 429 on deny before drain recheck, got {answer.Status}"
        );
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "too-many-calls", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
    }

    /// <summary>rest.json::rest-drain-starts-while-rate-limit-held-throw-answers-503</summary>
    [Test]
    public async Task Scenario_RestDrainStartsWhileHeld_ThrowAnswers503()
    {
        var draining = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                if (await release.Task.ConfigureAwait(false))
                {
                    return true;
                }

                throw new InvalidOperationException("limiter-boom");
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Volatile.Write(ref draining, true);
        release.TrySetResult(false);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            answer.Status == 503,
            $"expected 503 fail-open then drain, got {answer.Status}"
        );
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
    }

    /// <summary>rest.json::rest-drain-starts-while-rate-limit-held-timeout-answers-503</summary>
    [Test]
    public async Task Scenario_RestDrainStartsWhileHeld_TimeoutAnswers503()
    {
        var draining = false;
        var time = new ManualRestTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                await Task.Yield();
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                timeProvider: time,
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.FromMilliseconds(20)
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(host.Client, "GET", "/v1/public/welcome");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Volatile.Write(ref draining, true);
        time.Advance(TimeSpan.FromMilliseconds(20));
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            answer.Status == 503,
            $"expected 503 fail-open timeout then drain, got {answer.Status}"
        );
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
        release.TrySetResult(true);
    }

    /// <summary>rest.json::rest-drain-starts-while-rate-limit-held-answers-503</summary>
    [Test]
    public async Task Scenario_RestDrainStartsWhileRateLimitHeldAnswers503()
    {
        var draining = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(
            host.Client,
            "GET",
            "/v1/items/get/0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b",
            principal: "member"
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Volatile.Write(ref draining, true);
        release.TrySetResult(true);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(answer.Status == 503, $"expected 503, got {answer.Status}");
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler must not run");
    }

    /// <summary>rest.json::rest-drain-starts-while-rate-limit-held-503-before-body</summary>
    [Test]
    public async Task Scenario_RestDrainStartsWhileHeld_503BeforeBody()
    {
        // Oversized malformed body (21 > messageLimit 8): if step 10 runs before the post-rate-limit
        // drain check, ReadBodyAsync answers 413 payload-too-large instead of 503 unavailable.
        var draining = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerRuns = 0;
        var limiter = new DelegateRestRateLimiter(
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task.ConfigureAwait(false);
            }
        );
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns),
                isDraining: () => Volatile.Read(ref draining),
                rateLimitTimeout: TimeSpan.Zero,
                messageLimit: 8
            )
            .ConfigureAwait(false);

        var pending = RestHttp.SendAsync(
            host.Client,
            "POST",
            "/v1/items",
            principal: "member",
            headers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["content-type"] = "application/json",
            },
            body: "{bad-body-over-limit}"u8.ToArray()
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Volatile.Write(ref draining, true);
        release.TrySetResult(true);
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            answer.Status == 503,
            $"expected 503 unavailable before body, got {answer.Status}; body={System.Text.Encoding.UTF8.GetString(answer.Body)}"
        );
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type") ?? "<null>"
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(problem.Detail is null, "detail must be null");
        Expect.That(handlerRuns == 0, "handler/body must not run");
    }

    private sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature, IDisposable
    {
        private readonly CancellationTokenSource _aborted = new();

        public RecordingLifetimeFeature() => RequestAborted = _aborted.Token;

        public CancellationToken RequestAborted { get; set; }

        internal bool Aborted => _aborted.IsCancellationRequested;

        public void Abort() => _aborted.Cancel();

        public void Dispose() => _aborted.Dispose();
    }

    private sealed class StalledWriteStream(int delivered = 0) : Stream
    {
        private int _remaining = delivered;

        private readonly TaskCompletionSource _writeStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task WriteStarted => _writeStarted.Task;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_remaining > 0)
            {
                _remaining--;
                return;
            }

            _writeStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class FixedProblemMapper : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            _ = exception;
            _ = context;
            _ = cancellationToken;
            return new ValueTask<Problem?>(ProblemCodes.InternalError);
        }
    }

    private sealed class AlwaysAllowAuthorizer : IOpenTransportAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            _ = principal;
            _ = operation;
            _ = cancellationToken;
            return new ValueTask<bool>(true);
        }
    }

    private sealed class DelegateRestRateLimiter(
        Func<CallRateLimitContext, CancellationToken, ValueTask<bool>> allow
    ) : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        ) => allow(context, cancellationToken);
    }
}
