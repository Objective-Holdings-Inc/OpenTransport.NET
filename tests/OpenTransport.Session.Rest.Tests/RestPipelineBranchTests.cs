using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>Routes of one service provider that different routers see.</summary>
internal sealed class RestPipelineBranchTests
{
    private static readonly string[] Member = ["member"];

    [Test]
    public async Task EachBranchAnswersItsOwnUnknownPaths()
    {
        await using var app = await StartAsync(static app =>
            {
                foreach (var prefix in Prefixes)
                {
                    Branch(app, prefix, static map => map.MapOpenTransportRestFallback());
                }
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        foreach (var target in new[] { "/a/none", "/b/none" })
        {
            var answer = await SendAsync(client, "GET", target).ConfigureAwait(false);
            Expect.That(
                answer.Status == 404 && answer.Body.Length > 0,
                target + " " + answer.Status
            );
        }
    }

    [Test]
    public async Task ARouteOfAnotherBranchTakesNoRequest()
    {
        await using var app = await StartAsync(static app =>
            {
                var options = Options();
                Branch(
                    app,
                    "/a",
                    map =>
                        map.MapOpenTransportRest(
                            Operation("POST", "publish"),
                            RestHost.Start(options)
                        )
                );
                Branch(
                    app,
                    "/b",
                    map =>
                        map.MapOpenTransportRest(
                            Operation("GET", "{name}"),
                            RestHost.Start(options)
                        )
                );
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        // Builds both routers before either is judged.
        _ = await SendAsync(client, "GET", "/a/x").ConfigureAwait(false);
        _ = await SendAsync(client, "GET", "/b/x").ConfigureAwait(false);
        var read = await SendAsync(client, "GET", "/a/publish").ConfigureAwait(false);
        var publish = await SendAsync(client, "POST", "/b/publish").ConfigureAwait(false);

        ExpectNotAllowed(read, "POST");
        ExpectNotAllowed(publish, "GET");
    }

    [Test]
    public async Task OneServiceInTwoBranchesHidesAndRefusesInBoth()
    {
        await using var app = await StartAsync(static app =>
            {
                var options = Options();
                foreach (var prefix in Prefixes)
                {
                    Branch(
                        app,
                        prefix,
                        map =>
                        {
                            map.MapOpenTransportRest(
                                Operation("GET", "items/{name}"),
                                RestHost.Start(options)
                            );
                            map.MapOpenTransportNotAllowed(
                                "items/changed",
                                RestHost.Start(options)
                            );
                            map.MapOpenTransportNotAllowed(
                                "items/client/{**rest}",
                                RestHost.Start(options)
                            );
                            map.Map(
                                "/{**all}",
                                static context => context.Response.WriteAsync("host")
                            );
                        }
                    );
                }
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        foreach (var prefix in Prefixes)
        {
            foreach (var path in new[] { "/items/changed", "/items/client", "/items/client/a/b" })
            {
                ExpectNotAllowed(
                    await SendAsync(client, "GET", prefix + path).ConfigureAwait(false),
                    allow: null
                );
            }

            ExpectNotAllowed(
                await SendAsync(client, "DELETE", prefix + "/items/one").ConfigureAwait(false),
                "GET"
            );
        }
    }

    [Test]
    [Arguments("*.example", "a.example", "http://a.example/publish")]
    [Arguments("a.example", "a.example:80", "http://a.example/publish")]
    public async Task ARouteOfALessSpecificHostTakesNoRequest(
        string readHost,
        string publishHost,
        string target
    )
    {
        // Routing offers only the routes of the most specific host: here those of the publish route.
        await using var app = await StartAsync(app =>
            {
                var options = Options();
                app.MapOpenTransportRest(Operation("POST", "publish"), RestHost.Start(options))
                    .RequireHost(publishHost);
                app.MapOpenTransportRest(Operation("GET", "{name}"), RestHost.Start(options))
                    .RequireHost(readHost);
                app.Map("/{**all}", static context => context.Response.WriteAsync("host"));
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        ExpectNotAllowed(await SendAsync(client, "GET", target).ConfigureAwait(false), "POST");
    }

    [Test]
    public async Task ADotSegmentPathDoesNotLeaveTheClientChannelRoute()
    {
        await using var app = await StartAsync(static app =>
            {
                var options = Options();
                app.MapOpenTransportNotAllowed("h/client/{**rest}", RestHost.Start(options));
                app.MapOpenTransportRest(
                    Operation("GET", "h/{a}/{b}/{c}/{d}"),
                    RestHost.Start(options)
                );
                app.Map("/{**all}", static context => context.Response.WriteAsync("host"));
            })
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendFeatureAsync(
                app.GetTestServer(),
                "GET",
                "/h/client/y",
                "member",
                rawTarget: "/h/x/../client/y"
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status is 404 or 405, "status " + answer.Status);
    }

    private static readonly string[] Prefixes = ["/a", "/b"];

    private static void Branch(
        WebApplication app,
        string prefix,
        Action<IEndpointRouteBuilder> map
    ) =>
        app.Map(
            prefix,
            branch =>
            {
                branch.UseRouting();
                branch.UseEndpoints(map);
            }
        );

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    private static RestHostOptions Options() => new([], new RestValidator());

    private static RestOperation Operation(string method, string template)
    {
        var parameters = new System.Collections.Generic.List<ParameterSlot>();
        foreach (var part in template.Split('/'))
        {
            if (part.StartsWith('{', StringComparison.Ordinal))
            {
                parameters.Add(new ParameterSlot(part[1..^1], SlotKind.String));
            }
        }

        return new RestOperation(
            method,
            template,
            new OperationDescriptor(template, CallShape.Unary, [.. parameters], Member),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("handled"));
                return ValueTask.CompletedTask;
            }
        );
    }

    private static Task<RestAnswer> SendAsync(HttpClient client, string method, string target) =>
        RestHttp.SendAsync(client, method, target, "member");

    private static void ExpectNotAllowed(RestAnswer answer, string? allow)
    {
        Expect.That(answer.Status == 405, "status " + answer.Status);
        Expect.That(answer.Header("Allow") == allow, "Allow " + answer.Header("Allow"));
    }
}
