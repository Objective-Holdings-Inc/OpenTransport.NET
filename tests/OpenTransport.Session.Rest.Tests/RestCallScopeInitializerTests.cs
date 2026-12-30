using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestCallScopeInitializerTests
{
    [Test]
    public async Task Initializers_RunInOrderBeforeHandler_AndReceiveCallContext()
    {
        var events = new List<string>();
        CallContext? observed = null;
        await using var host = await StartHostAsync(
                services =>
                {
                    services.AddScoped(_ => new ScopedPrincipalState());
                    services.AddScoped<IOpenTransportCallScopeInitializer>(
                        _ => new RecordingInitializer("first", events, ctx => observed = ctx)
                    );
                    services.AddScoped<IOpenTransportCallScopeInitializer>(
                        _ => new RecordingInitializer("second", events)
                    );
                },
                (app, options) =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/items/whoami",
                            new OperationDescriptor(
                                "v1/items/whoami",
                                CallShape.Unary,
                                [],
                                ["member"],
                                problems: []
                            ),
                            (invocation, _) =>
                            {
                                var state =
                                    invocation.RequestServices.GetRequiredService<ScopedPrincipalState>();
                                events.Add("handler:" + state.Subject);
                                invocation.CompleteUnary(Wires.JsonString(state.Subject ?? "none"));
                                return ValueTask.CompletedTask;
                            }
                        ),
                        RestHost.Start(options)
                    );
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/public/ping",
                            new OperationDescriptor(
                                "v1/public/ping",
                                CallShape.Unary,
                                [],
                                null,
                                problems: []
                            ),
                            (invocation, _) =>
                            {
                                var state =
                                    invocation.RequestServices.GetRequiredService<ScopedPrincipalState>();
                                events.Add("anon-handler:" + (state.Subject ?? "null"));
                                invocation.CompleteUnary(
                                    Wires.JsonString(state.Subject ?? "anonymous")
                                );
                                return ValueTask.CompletedTask;
                            }
                        ),
                        RestHost.Start(options)
                    );
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/admin/only",
                            new OperationDescriptor(
                                "v1/admin/only",
                                CallShape.Unary,
                                [],
                                ["admin"],
                                problems: []
                            ),
                            (_, _) =>
                            {
                                events.Add("admin-handler");
                                return ValueTask.CompletedTask;
                            }
                        ),
                        RestHost.Start(options)
                    );
                }
            )
            .ConfigureAwait(false);

        var ok = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/whoami",
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(ok.Status == 200, $"whoami status {ok.Status}");
        Expect.That(
            events.Count == 3
                && events[0] == "first"
                && events[1] == "second"
                && events[2] == "handler:s1",
            "events: " + string.Join(",", events)
        );
        Expect.That(
            observed is not null
                && observed.OperationKey == "v1/items/whoami"
                && observed.Transport == CallTransportKind.Rest
                && observed.Principal?.Subject == "s1",
            "observed call context"
        );

        events.Clear();
        var anon = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/ping",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(anon.Status == 200, $"anon status {anon.Status}");
        Expect.That(
            observed is not null && observed.Principal is null,
            "anonymous initializer sees null principal"
        );
        Expect.That(
            events.Count == 3
                && events[0] == "first"
                && events[1] == "second"
                && events[2] == "anon-handler:null",
            "anon events: " + string.Join(",", events)
        );

        // 401 and 403 skip initializers.
        events.Clear();
        var unauth = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/whoami",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(
            unauth.Status == 401 && events.Count == 0,
            $"401 skipped init ({events.Count})"
        );

        var forbidden = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/admin/only",
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(
            forbidden.Status == 403 && events.Count == 0,
            $"403 skipped init ({events.Count})"
        );
    }

    [Test]
    public async Task RateLimitedCall_DoesNotRunTheInitializer()
    {
        var events = new List<string>();
        var handlerCalls = 0;
        await using var host = await StartHostAsync(
                services =>
                {
                    services.AddSingleton<IOpenTransportRateLimiter>(new RefusingLimiter());
                    services.AddScoped(_ => new ScopedPrincipalState());
                    services.AddScoped<IOpenTransportCallScopeInitializer>(
                        _ => new RecordingInitializer("init", events)
                    );
                },
                (app, options) =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/items/limited",
                            new OperationDescriptor(
                                "v1/items/limited",
                                CallShape.Unary,
                                [],
                                ["member"],
                                problems: []
                            ),
                            (_, _) =>
                            {
                                handlerCalls++;
                                return ValueTask.CompletedTask;
                            }
                        ),
                        RestHost.Start(options)
                    );
                }
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/limited",
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(
            answer.Status == 429 && events.Count == 0 && handlerCalls == 0,
            $"429 skipped init: status={answer.Status}, inits={events.Count}, calls={handlerCalls}"
        );
    }

    [Test]
    public async Task ThrowingInitializer_FailsClosedWith500InternalErrorWithoutCallingHandler()
    {
        Exception[] faults =
        [
            new InvalidOperationException("secret-details"),
            new ProblemException(ProblemCodes.Forbidden),
            new OperationCanceledException("spurious-cancel"),
        ];

        foreach (var fault in faults)
        {
            await AssertThrowingInitializerFailsClosedAsync(fault).ConfigureAwait(false);
        }
    }

    private static async Task AssertThrowingInitializerFailsClosedAsync(Exception fault)
    {
        var handlerCalls = 0;
        await using var host = await StartHostAsync(
                services =>
                {
                    services.AddScoped<IOpenTransportCallScopeInitializer>(
                        _ => new ThrowingInitializer(fault)
                    );
                },
                (app, options) =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/items/fail",
                            new OperationDescriptor(
                                "v1/items/fail",
                                CallShape.Unary,
                                [],
                                ["member"],
                                problems: [403]
                            ),
                            (_, _) =>
                            {
                                handlerCalls++;
                                return ValueTask.CompletedTask;
                            }
                        ),
                        RestHost.Start(options)
                    );
                }
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/fail",
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(
            answer.Status == 500
                && problem.Title == "internal-error"
                && problem.Detail is null
                && handlerCalls == 0,
            $"fault {fault.GetType().Name}: status={answer.Status}, title={problem.Title}, detail={problem.Detail}, calls={handlerCalls}"
        );
    }

    [Test]
    public async Task ThrowingInitializer_IsNotOfferedToTheMapper_AndIsLogged()
    {
        Exception[] faults =
        [
            new InvalidOperationException("init-failed"),
            new ProblemException(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            ),
        ];

        foreach (var fault in faults)
        {
            await AssertThrowingInitializerNotMappedAndLoggedAsync(fault).ConfigureAwait(false);
        }
    }

    private static async Task AssertThrowingInitializerNotMappedAndLoggedAsync(Exception fault)
    {
        var mapper = new ConflictMapper();
        using var logs = new InitializerLogs("v1/items/fail");
        await using var host = await StartHostAsync(
                services =>
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                    services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
                    services.AddScoped<IOpenTransportCallScopeInitializer>(
                        _ => new ThrowingInitializer(fault)
                    );
                },
                (app, options) =>
                {
                    app.MapOpenTransportRest(
                        new RestOperation(
                            "GET",
                            "v1/items/fail",
                            new OperationDescriptor(
                                "v1/items/fail",
                                CallShape.Unary,
                                [],
                                ["member"],
                                problems: [409]
                            ),
                            (_, _) => ValueTask.CompletedTask
                        ),
                        RestHost.Start(options)
                    );
                }
            )
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/fail",
                principal: "member",
                headers: new Dictionary<string, string> { ["Accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(
            answer.Status == 500 && problem.Title == "internal-error",
            $"fault {fault.GetType().Name}: status={answer.Status}, title={problem.Title}"
        );
        Expect.That(mapper.Calls == 0, $"mapper calls: {mapper.Calls}");
        var events = logs.Events();
        Expect.That(
            events.Count == 1
                && events[0].Level == LogLevel.Error
                && events[0].EventId == 10
                && ReferenceEquals(events[0].Exception, fault),
            $"events: {string.Join(",", events)}"
        );
    }

    private static async Task<HostFixture> StartHostAsync(
        Action<IServiceCollection> configureServices,
        Action<WebApplication, RestHostOptions> map
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        configureServices(builder.Services);
        var app = builder.Build();
        var options = new RestHostOptions(["https://app.example"], new RestValidator());
        map(app, options);
        await app.StartAsync().ConfigureAwait(false);
        return new HostFixture(app, app.GetTestClient());
    }

    private sealed class HostFixture(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ConflictMapper : IOpenTransportExceptionMapper
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return new ValueTask<Problem?>(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            );
        }
    }

    // The library's events that name the operation.
    private sealed class InitializerLogs(string operationKey) : ILoggerProvider
    {
        private readonly ConcurrentQueue<(
            LogLevel Level,
            int EventId,
            Exception? Exception
        )> _events = new();

        public ILogger CreateLogger(string categoryName) =>
            new Logger(
                this,
                string.Equals(categoryName, "OpenTransport.Session.Rest", StringComparison.Ordinal)
            );

        public void Dispose() { }

        internal List<(LogLevel Level, int EventId, Exception? Exception)> Events() => [.. _events];

        private sealed class Logger(InitializerLogs owner, bool watched) : ILogger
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
                if (
                    watched
                    && formatter(state, exception).Contains(owner.Key, StringComparison.Ordinal)
                )
                {
                    owner._events.Enqueue((logLevel, eventId.Id, exception));
                }
            }
        }

        private string Key => operationKey;
    }

    private sealed class ScopedPrincipalState
    {
        internal string? Subject { get; set; }
    }

    private sealed class RecordingInitializer(
        string name,
        List<string> events,
        Action<CallContext>? onContext = null
    ) : IOpenTransportCallScopeInitializer
    {
        public ValueTask InitializeAsync(
            IServiceProvider services,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            events.Add(name);
            onContext?.Invoke(context);
            var state = services.GetRequiredService<ScopedPrincipalState>();
            state.Subject = context.Principal?.Subject;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RefusingLimiter : IOpenTransportRateLimiter
    {
        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        ) => new(false);
    }

    private sealed class ThrowingInitializer(Exception fault) : IOpenTransportCallScopeInitializer
    {
        public ValueTask InitializeAsync(
            IServiceProvider services,
            CallContext context,
            CancellationToken cancellationToken
        ) => ValueTask.FromException(fault);
    }
}
