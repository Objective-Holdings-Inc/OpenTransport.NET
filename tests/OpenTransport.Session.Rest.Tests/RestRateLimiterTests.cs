using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// Per-call rate limiting (<see cref="IOpenTransportRateLimiter"/>) and <see cref="CallContext.RemoteAddress"/>
/// on the REST binding (issue #255).
/// </summary>
internal sealed class RestRateLimiterTests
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
    public async Task LimiterException_FailsClosedWith500InternalErrorAndNoExceptionLeak()
    {
        var limiter = new RecordingRateLimiter
        {
            ThrowOnCall = new InvalidOperationException("secret-rest-limiter-error"),
        };
        var handlerRuns = 0;
        await using var host = await StartCustomHostAsync(
                remoteAddress: IPAddress.Loopback,
                rateLimiter: limiter,
                onHandler: _ => Interlocked.Increment(ref handlerRuns)
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 500, $"expected 500, got {answer.Status}");
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.Json);
        Expect.That(problem.Status == 500 && problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, "exception message must not leak");
        Expect.That(handlerRuns == 0, "handler must not run when limiter throws");
    }

    [Test]
    public async Task LimiterCancellation_PropagatesOperationCanceledExceptionAndBlocksHandler()
    {
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var limiter = new CancellingRateLimiter(cancelled);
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
        var options = new RestHostOptions(["https://app.example"], new RestValidator())
        {
            RateLimiter = limiter,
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
        var options = new RestHostOptions(["https://app.example"], new RestValidator())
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
        Action<CallContext>? onHandler = null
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

        var options = new RestHostOptions(["https://app.example"], validator)
        {
            RateLimiter = rateLimiter,
        };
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
            RestHost.Start(options)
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
            RestHost.Start(options)
        );
        await app.StartAsync().ConfigureAwait(false);
        return new CustomRestHost(app, app.GetTestClient());
    }

    private sealed class CustomRestHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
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

    private sealed class CancellingRateLimiter(TaskCompletionSource cancelled)
        : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return new ValueTask<bool>(true);
        }
    }
}
