using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestApp : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _disposed;

    private RestApp(
        WebApplication app,
        HttpClient client,
        TestServer server,
        RestValidator validator,
        TrackingHub tracking
    )
    {
        _app = app;
        Client = client;
        Server = server;
        Validator = validator;
        Tracking = tracking;
    }

    internal HttpClient Client { get; }

    internal TestServer Server { get; }

    internal RestValidator Validator { get; }

    internal TrackingHub Tracking { get; }

    internal static async Task<RestApp> StartAsync(
        Func<bool>? draining = null,
        Action<IServiceCollection>? configure = null,
        bool fallback = true,
        IOpenTransportAuthorizer? authorizer = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        // The one allowed-origin list of this app (design section 1): the origin the scenarios send.
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var validator = new RestValidator();
        var tracking = new TrackingHub();
        builder.Services.AddSingleton(validator);
        builder.Services.AddSingleton(tracking);
        builder.Services.AddScoped<PerRequestHub>();
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        var options = new RestHostOptions(validator, isDraining: draining, authorizer: authorizer);
        MapRest(app, options, tracking);
        MapNotAllowed(app);
        app.MapGet("/healthz", () => Results.Text("ok", "text/plain"));
        if (fallback)
        {
            app.MapOpenTransportRestFallback();
        }

        await app.StartAsync().ConfigureAwait(false);
        return new RestApp(app, app.GetTestClient(), app.GetTestServer(), validator, tracking);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Client.Dispose();
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private static void MapRest(WebApplication app, RestHostOptions options, TrackingHub tracking)
    {
        Map(
            app,
            options,
            "GET",
            "v1/items/get/{id}",
            Op(
                "v1/items/get/{id}",
                CallShape.Unary,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                [404, 503]
            ),
            async (invocation, cancellation) =>
            {
                _ = cancellation;
                tracking.Gets++;
                tracking.LastCallContext = invocation.Context;
                var id = ((SlotValue.UuidValue)invocation.Parameters[0]).Value;
                if (id == Wires.MissingId)
                {
                    invocation.CompleteProblem(
                        new Problem(
                            null,
                            [],
                            404,
                            "No such item",
                            "https://app.example/problems/no-such-item"
                        )
                    );
                    return;
                }

                if (id == Wires.UndeclaredProblemId)
                {
                    // 409 is OT-SES-401-allowed but not on this operation's Problems (OT-SES-411).
                    invocation.CompleteProblem(
                        new Problem(
                            null,
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    );
                    return;
                }

                invocation.CompleteUnary(Wires.Item(invocation.Codec, id, tracking.GetText));
                await ValueTask.CompletedTask.ConfigureAwait(false);
            }
        );
        Map(
            app,
            options,
            "GET",
            "v1/items/at/{index}/{day}",
            Op(
                "v1/items/at/{index}/{day}",
                CallShape.Unary,
                [
                    new ParameterSlot("index", SlotKind.Int32),
                    new ParameterSlot("day", SlotKind.Date),
                ],
                ["member"],
                [404]
            ),
            (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.Item(invocation.Codec, Wires.ItemId, "seventh"));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "POST",
            "v1/items",
            Op("v1/items", CallShape.Unary, [], ["member"], [400, 409, 422]),
            async (invocation, cancellation) =>
            {
                // Mirrors ServerDispatchEmitter.RestValidate (OT-SES-803 step 9 / OT-SES-315).
                var validator =
                    invocation.RequestServices.GetService(
                        typeof(IRequestValidator<ReadOnlyMemory<byte>>)
                    ) as IRequestValidator<ReadOnlyMemory<byte>>;
                if (validator is not null)
                {
                    var validationErrors = await validator
                        .ValidateAsync(invocation.RequestBody, cancellation)
                        .ConfigureAwait(false);
                    if (validationErrors is { Count: > 0 })
                    {
                        invocation.CompleteProtocolProblem(
                            ProblemCodes.Create(422, "validation", errors: validationErrors)
                        );
                        return;
                    }
                }

                tracking.Posts++;
                invocation.CompleteUnary(Wires.Item(invocation.Codec, Wires.ItemId, "saved"));
            }
        );
        Map(
            app,
            options,
            "POST",
            "v1/items/watch/{id}",
            Op(
                "v1/items/watch/{id}",
                CallShape.ServerStream,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                [404]
            ),
            (invocation, _) =>
            {
                invocation.CompleteServerStream(WatchAsync(invocation, tracking));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "POST",
            "v1/items/upload",
            Op("v1/items/upload", CallShape.ClientStream, [], ["member"], [400, 413]),
            async (invocation, cancellation) =>
            {
                await foreach (
                    var _ in invocation
                        .RequestFrames.WithCancellation(cancellation)
                        .ConfigureAwait(false)
                ) { }

                invocation.CompleteUnary(Wires.Tick(invocation.Codec, 3));
            }
        );
        Map(
            app,
            options,
            "POST",
            "v1/echo",
            Op("v1/echo", CallShape.Unary, [], ["member"], [400]),
            (invocation, _) =>
            {
                invocation.CompleteUnary(invocation.RequestBody);
                return ValueTask.CompletedTask;
            }
        );
        MapCounted(
            app,
            options,
            tracking,
            "GET",
            "v1/public/welcome",
            Op("v1/public/welcome", CallShape.Unary, [], null, []),
            Wires.JsonString("welcome")
        );
        MapEntries(app, options, tracking);
        Map(
            app,
            options,
            "GET",
            "v1/public/locked",
            Op("v1/public/locked", CallShape.Unary, [], [], []),
            (invocation, _) =>
            {
                tracking.LockedCalls++;
                invocation.CompleteUnary(Wires.JsonString("locked"));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "GET",
            "v1/lounge/hello",
            Op("v1/lounge/hello", CallShape.Unary, [], null, []),
            (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("hello"));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "GET",
            "v1/lounge/members",
            Op("v1/lounge/members", CallShape.Unary, [], ["member"], []),
            (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("members"));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "POST",
            "v1/lounge/feed",
            Op("v1/lounge/feed", CallShape.ServerStream, [], null, []),
            (invocation, _) =>
            {
                invocation.CompleteServerStream(LoungeFeedAsync(invocation.Codec));
                return ValueTask.CompletedTask;
            }
        );
        Map(
            app,
            options,
            "GET",
            "v1/items/label/{text}",
            Op(
                "v1/items/label/{text}",
                CallShape.Unary,
                [new ParameterSlot("text", SlotKind.String)],
                ["member"],
                []
            ),
            (invocation, _) =>
            {
                var text = ((SlotValue.StringValue)invocation.Parameters[0]).Value;
                invocation.CompleteUnary(Wires.Item(invocation.Codec, Wires.ItemId, text));
                return ValueTask.CompletedTask;
            }
        );
        app.Map(
                "/v1/items/scope",
                async context =>
                {
                    var operation = new RestOperation(
                        "GET",
                        "v1/items/scope",
                        Op("v1/items/scope", CallShape.Unary, [], ["member"], []),
                        (invocation, _) =>
                        {
                            var hub = (PerRequestHub)
                                invocation.RequestServices.GetService(typeof(PerRequestHub))!;
                            hub.Hits++;
                            tracking.LastScopeHits = hub.Hits;
                            tracking.ScopeInstances++;
                            invocation.CompleteUnary(Wires.JsonString(hub.Id.ToString("N")));
                            return ValueTask.CompletedTask;
                        }
                    );
                    await RestEndpointRuntime
                        .HandleAsync(context, operation, RestHost.Start(options))
                        .ConfigureAwait(false);
                }
            )
            .AllowAnonymous();
    }

    // The hub "entries" of session.catalog.json: REST routes that overlap.
    private static void MapEntries(
        WebApplication app,
        RestHostOptions options,
        TrackingHub tracking
    )
    {
        foreach (
            var (template, parameter) in new[]
            {
                ("v1/entries/{name}/detail", "name"),
                ("v1/entries/latest", null),
                ("v1/entries/publish/{part}", "part"),
                ("v1/entries/{name}", "name"),
            }
        )
        {
            ParameterSlot[] parameters = parameter is null
                ? []
                : [new ParameterSlot(parameter, SlotKind.String)];
            MapCounted(
                app,
                options,
                tracking,
                "GET",
                template,
                Op(template, CallShape.Unary, parameters, ["member"], []),
                Wires.JsonString(template)
            );
        }

        MapCounted(
            app,
            options,
            tracking,
            "POST",
            "v1/entries/publish",
            Op("v1/entries/publish", CallShape.Unary, [], ["member"], []),
            Wires.Empty(SessionCodecKind.Json)
        );
    }

    // An operation whose calls are counted and whose JSON answer a scenario step can replace.
    private static void MapCounted(
        WebApplication app,
        RestHostOptions options,
        TrackingHub tracking,
        string method,
        string template,
        OperationDescriptor descriptor,
        byte[] answer
    )
    {
        tracking.Calls[template] = 0;
        tracking.Returns[template] = answer;
        Map(
            app,
            options,
            method,
            template,
            descriptor,
            (invocation, _) =>
            {
                tracking.Calls[template]++;
                invocation.CompleteUnary(tracking.Returns[template]);
                return ValueTask.CompletedTask;
            }
        );
    }

    private static void MapNotAllowed(WebApplication app)
    {
        app.MapOpenTransportNotAllowed("v1/entries/changed");
        app.MapOpenTransportNotAllowed("v1/entries/live");
        app.MapOpenTransportNotAllowed("v1/entries/{name}/tags");
        app.MapOpenTransportNotAllowed("v1/entries/client/{**opentransportClientChannel}");
        app.MapOpenTransportNotAllowed("v1/local/client/{**opentransportClientChannel}");
        app.MapOpenTransportNotAllowed("v1/items/chat/{id}");
        app.MapOpenTransportNotAllowed("v1/items/notify");
        app.MapOpenTransportNotAllowed("v1/items/client");
        app.MapOpenTransportNotAllowed("v1/local/latest");
        app.MapOpenTransportNotAllowed("v1/local/follow");
        app.MapOpenTransportNotAllowed("v1/boards/open/{id}");
        app.MapOpenTransportNotAllowed("v1/public/announce");
    }

    private static void Map(
        WebApplication app,
        RestHostOptions options,
        string method,
        string template,
        OperationDescriptor descriptor,
        RestInvoke invoke
    ) =>
        app.MapOpenTransportRest(
            new RestOperation(method, template, descriptor, invoke),
            RestHost.Start(options)
        );

    private static OperationDescriptor Op(
        string key,
        CallShape shape,
        ParameterSlot[] parameters,
        string[]? roles,
        int[] problems
    ) => new(key, shape, parameters, roles, problems: problems);

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WatchAsync(
        RestInvocation invocation,
        TrackingHub tracking
    )
    {
        yield return Wires.Tick(invocation.Codec, 1);
        if (tracking.WatchFailAfterFirst)
        {
            throw new ProblemException(
                new Problem(
                    null,
                    [],
                    404,
                    "Item removed",
                    "https://app.example/problems/item-removed"
                )
            );
        }

        yield return Wires.Tick(invocation.Codec, 2);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> LoungeFeedAsync(
        SessionCodecKind codec
    )
    {
        yield return Wires.Tick(codec, 1);
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

internal sealed class TrackingHub
{
    internal int Gets;
    internal int Posts;
    internal int LockedCalls;
    internal int ScopeInstances;
    internal int LastScopeHits;
    internal string GetText = "first";
    internal bool WatchFailAfterFirst;
    internal CallContext? LastCallContext;

    // Keyed by the composed template of each counted operation.
    internal readonly Dictionary<string, int> Calls = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, byte[]> Returns = new(StringComparer.Ordinal);
}

[SuppressMessage(
    "Performance",
    "CA1812:Avoid uninstantiated internal classes",
    Justification = "Resolved from DI as IRequestValidator (OT-SES-315)."
)]
internal sealed class RejectingItemValidator : IRequestValidator<ReadOnlyMemory<byte>>
{
    public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
        ReadOnlyMemory<byte> request,
        CancellationToken cancellationToken
    )
    {
        _ = request;
        _ = cancellationToken;
        return new([new ProblemError("tag is refused", "/tag")]);
    }
}

[SuppressMessage(
    "Performance",
    "CA1812:Avoid uninstantiated internal classes",
    Justification = "Resolved from the request DI scope (OT-SES-840)."
)]
internal sealed class PerRequestHub
{
    internal Guid Id { get; } = Guid.NewGuid();

    internal int Hits;
}
