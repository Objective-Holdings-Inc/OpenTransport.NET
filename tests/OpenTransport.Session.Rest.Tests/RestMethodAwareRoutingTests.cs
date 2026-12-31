using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>A literal <c>POST publish</c> beside <c>GET {name}</c>, and non-REST paths beside them.</summary>
internal sealed class RestMethodAwareRoutingTests
{
    private const string AllowedOrigin = "https://app.example";

    private static readonly string[] Member = ["member"];

    private static readonly string[] FallbackHosts = ["one", "two", "one"];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EachMethodReachesItsRouteInEitherMappingOrder(bool reversed)
    {
        await using var app = await StartAsync(reversed: reversed).ConfigureAwait(false);
        using var client = app.GetTestClient();

        var post = await PostPublishAsync(client, "/publish").ConfigureAwait(false);
        var get = await RestHttp
            .SendAsync(client, "GET", "/publish", "member")
            .ConfigureAwait(false);

        ExpectBody(post, "published");
        ExpectBody(get, "read:publish");
    }

    [Test]
    [Arguments("GET")]
    [Arguments("POST")]
    public async Task PreflightIsAnsweredByTheRouteOfTheRequestedMethod(string requested)
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await PreflightAsync(client, requested, AllowedOrigin).ConfigureAwait(false);

        Expect.That(answer.Status == 204, "status " + answer.Status);
        Expect.That(
            answer.Header("Access-Control-Allow-Methods") == requested,
            answer.Header("Access-Control-Allow-Methods")
        );
    }

    [Test]
    [Arguments("PUT")]
    [Arguments("get")]
    public async Task PreflightForAnUnservedMethodIs405(string requested)
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await PreflightAsync(client, requested, AllowedOrigin).ConfigureAwait(false);

        ExpectNotAllowed(answer, "GET, POST");
        ExpectNoCors(answer);
    }

    // OT-SES-832: a preflight that selects no operation is 405 whatever its origin.
    [Test]
    public async Task PreflightForAnUnservedMethodFromAnotherOriginIs405WithoutCors()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await PreflightAsync(client, "DELETE", "https://elsewhere.example")
            .ConfigureAwait(false);

        ExpectNotAllowed(answer, "GET, POST");
        ExpectNoCors(answer);
    }

    [Test]
    public async Task PreflightWithoutAnOriginIs403WhenServedAnd405WhenNot()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var served = await PreflightAsync(client, "GET", origin: null).ConfigureAwait(false);
        var unserved = await PreflightAsync(client, "DELETE", origin: null).ConfigureAwait(false);

        Expect.That(served.Status == 403, "status " + served.Status);
        Expect.That(served.Header("Allow") is null, served.Header("Allow"));
        ExpectNoCors(served);
        ExpectNotAllowed(unserved, "GET, POST");
        ExpectNoCors(unserved);
    }

    [Test]
    [Arguments("")]
    [Arguments("GET,GET")]
    public async Task PreflightWithoutExactlyOneNamedMethodIs405(string fields)
    {
        await using var app = await StartAsync().ConfigureAwait(false);

        var context = await app.GetTestServer()
            .SendAsync(ctx =>
            {
                ctx.Request.Method = "OPTIONS";
                ctx.Request.Path = "/publish";
                ctx.Request.Headers.Origin = AllowedOrigin;
                ctx.Request.Headers.AccessControlRequestMethod = new StringValues(
                    fields.Split(',')
                );
            })
            .ConfigureAwait(false);

        Expect.That(context.Response.StatusCode == 405, "status " + context.Response.StatusCode);
        var allow = context.Response.Headers.Allow.ToString();
        Expect.That(allow == "GET, POST", allow);
    }

    [Test]
    public async Task PreflightFromAnotherOriginIs403()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await PreflightAsync(client, "GET", "https://elsewhere.example")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 403, "status " + answer.Status);
        Expect.That(answer.Header("Allow") is null, answer.Header("Allow"));
        ExpectNoCors(answer);
    }

    [Test]
    [Arguments("DELETE")]
    [Arguments("HEAD")]
    [Arguments("OPTIONS")]
    public async Task UnservedMethodIs405NamingBothMethods(string method)
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, method, "/publish", "member")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 405, "status " + answer.Status);
        Expect.That(answer.Header("Allow") == "GET, POST", answer.Header("Allow"));
    }

    [Test]
    public async Task LiteralSegmentsAreCaseSensitive()
    {
        await using var app = await StartAsync().ConfigureAwait(false);

        var get = await SendRawAsync(app, "GET", "/PUBLISH").ConfigureAwait(false);
        var post = await SendRawAsync(app, "POST", "/PUBLISH").ConfigureAwait(false);

        ExpectBody(get, "read:PUBLISH");
        ExpectNotAllowed(post, "GET");
    }

    [Test]
    public async Task EncodedLiteralIsAParameterAndNonCanonical()
    {
        await using var app = await StartAsync().ConfigureAwait(false);

        var answer = await SendRawAsync(app, "GET", "/%70ublish").ConfigureAwait(false);

        Expect.That(answer.Status == 400, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Detail == "non-canonical-text", problem.Detail);
    }

    [Test]
    [Arguments("/live")]
    [Arguments("/changed")]
    [Arguments("/client")]
    public async Task NonRestPathIsNotTakenByTheParameterizedRoute(string path)
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp.SendAsync(client, "GET", path, "member").ConfigureAwait(false);

        ExpectNotAllowed(answer, allow: null);
    }

    [Test]
    public async Task AnotherCasingOfANonRestPathReachesTheParameterizedRoute()
    {
        await using var app = await StartAsync().ConfigureAwait(false);

        var answer = await SendRawAsync(app, "GET", "/LIVE").ConfigureAwait(false);

        ExpectBody(answer, "read:LIVE");
    }

    [Test]
    public async Task UnauthenticatedReadOfTheLiteralPathIs401()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp.SendAsync(client, "GET", "/publish").ConfigureAwait(false);

        Expect.That(answer.Status == 401, "status " + answer.Status);
    }

    [Test]
    public async Task TheSelectedEndpointCarriesItsOwnMetadata()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var get = await RestHttp
            .SendAsync(client, "GET", "/publish", "member")
            .ConfigureAwait(false);
        var post = await PostPublishAsync(client, "/publish").ConfigureAwait(false);

        Expect.That(get.Header("X-Endpoint-Marker") == "read", get.Header("X-Endpoint-Marker"));
        Expect.That(post.Header("X-Endpoint-Marker") is null, "marker on publish");
    }

    [Test]
    public async Task FallbackPolicyAndPathBaseDoNotChangeTheRoute()
    {
        await using var app = await StartAsync(pathBase: "/base").ConfigureAwait(false);
        using var client = app.GetTestClient();

        var post = await PostPublishAsync(client, "/base/publish").ConfigureAwait(false);
        var get = await RestHttp
            .SendAsync(client, "GET", "/base/publish", "member")
            .ConfigureAwait(false);
        var delete = await RestHttp
            .SendAsync(client, "DELETE", "/base/publish", "member")
            .ConfigureAwait(false);

        ExpectBody(post, "published");
        ExpectBody(get, "read:publish");
        ExpectNotAllowed(delete, "GET, POST");
    }

    [Test]
    public async Task HostCatchAllDoesNotTakeAnUnservedMethod()
    {
        await using var app = await StartAsync(catchAll: true).ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "DELETE", "/publish", "member")
            .ConfigureAwait(false);

        ExpectNotAllowed(answer, "GET, POST");
    }

    [Test]
    public async Task RoutesSplitByHostServeTheirOwnHost()
    {
        await using var app = await StartAsync(publishHost: "a.example", readHost: "b.example")
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var post = await PostPublishAsync(client, "http://a.example/publish").ConfigureAwait(false);
        var get = await RestHttp
            .SendAsync(client, "GET", "http://b.example/publish", "member")
            .ConfigureAwait(false);
        var otherHost = await PostPublishAsync(client, "http://b.example/publish")
            .ConfigureAwait(false);

        var readOnPublishHost = await RestHttp
            .SendAsync(client, "GET", "http://a.example/publish", "member")
            .ConfigureAwait(false);

        ExpectBody(post, "published");
        ExpectBody(get, "read:publish");
        ExpectNotAllowed(otherHost, "GET");
        ExpectNotAllowed(readOnPublishHost, "POST");
    }

    [Test]
    [Arguments("a.example", "a.example", "GET, POST")]
    [Arguments("*.example", "a.example", "GET, POST")]
    [Arguments("a.example:80", "a.example", "GET, POST")]
    [Arguments("a.example:81", "a.example", "GET")]
    [Arguments("a.example", "b.example", "GET")]
    public async Task AllowNamesOnlyTheRoutesOfTheRequestHost(
        string publishHost,
        string host,
        string allow
    )
    {
        await using var app = await StartAsync(publishHost: publishHost).ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "DELETE", "http://" + host + "/publish", "member")
            .ConfigureAwait(false);

        ExpectNotAllowed(answer, allow);
    }

    [Test]
    public async Task RoutesOfOneShapeOnDifferentHostsRefuseForTheirOwnHost()
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                var options = Options();
                endpoints
                    .MapOpenTransportRest(
                        Operation("GET", "v1/items/{id}"),
                        RestHost.Start(options)
                    )
                    .RequireHost("a.example");
                endpoints
                    .MapOpenTransportRest(
                        Operation("DELETE", "v1/items/{key}"),
                        RestHost.Start(options)
                    )
                    .RequireHost("b.example");
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var first = await RestHttp
            .SendAsync(client, "PATCH", "http://a.example/v1/items/one", "member")
            .ConfigureAwait(false);
        var second = await RestHttp
            .SendAsync(client, "PATCH", "http://b.example/v1/items/one", "member")
            .ConfigureAwait(false);

        ExpectNotAllowed(first, "GET");
        ExpectNotAllowed(second, "DELETE");
    }

    [Test]
    [Arguments("", "", "/publish")]
    [Arguments("/api", "/api", "/api/publish")]
    [Arguments("/t/{tenant}", "/t/{tenant}", "/t/one/publish")]
    public async Task OverlappingRoutesOfSeparateGroupsShareTheirMethods(
        string publishPrefix,
        string readPrefix,
        string path
    )
    {
        await using var app = await StartAsync(map: endpoints =>
            {
                var options = Options();
                endpoints
                    .MapGroup(publishPrefix)
                    .MapOpenTransportRest(Operation("POST", "publish"), RestHost.Start(options));
                endpoints
                    .MapGroup(readPrefix)
                    .MapOpenTransportRest(Operation("GET", "{name}"), RestHost.Start(options));
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var post = await PostPublishAsync(client, path).ConfigureAwait(false);
        var get = await RestHttp.SendAsync(client, "GET", path, "member").ConfigureAwait(false);
        var delete = await RestHttp
            .SendAsync(client, "DELETE", path, "member")
            .ConfigureAwait(false);

        ExpectBody(post, "published");
        ExpectBody(get, "read:publish");
        ExpectNotAllowed(delete, "GET, POST");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NotAllowedWithTheShapeOfARestRouteIsRefusedWhenMapped(bool restFirst)
    {
        await using var app = App();
        Action rest = () =>
            app.MapOpenTransportRest(Operation("GET", "v1/items/{id}"), RestHost.Start(Options()));
        Action notAllowed = () => app.MapOpenTransportNotAllowed("v1/items/{key}");
        (restFirst ? rest : notAllowed)();

        Expect.Throws<InvalidOperationException>(restFirst ? notAllowed : rest);
    }

    [Test]
    public async Task AnotherCasingOfALoneNonRestPathIs404()
    {
        await using var app = await StartAsync(map: static endpoints =>
                endpoints.MapOpenTransportNotAllowed("v1/chat")
            )
            .ConfigureAwait(false);

        var answer = await SendRawAsync(app, "GET", "/v1/CHAT").ConfigureAwait(false);

        Expect.That(answer.Status == 404, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unknown-operation", problem.Title);
    }

    [Test]
    public async Task RoutesOfOneShapeRefuseAnUnservedMethodTogether()
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                var options = Options();
                endpoints.MapOpenTransportRest(
                    Operation("GET", "v1/items/{id}"),
                    RestHost.Start(options)
                );
                endpoints.MapOpenTransportRest(
                    Operation("DELETE", "v1/items/{key}"),
                    RestHost.Start(options)
                );
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "PATCH", "/v1/items/one", "member")
            .ConfigureAwait(false);

        ExpectNotAllowed(answer, "DELETE, GET");
    }

    // Separate builders cannot be compared as they map: routing reports the clash.
    [Test]
    public async Task NotAllowedWithTheShapeOfAnotherBuildersRestRouteIsAmbiguous()
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                endpoints.MapOpenTransportRest(
                    Operation("GET", "v1/items/{id}"),
                    RestHost.Start(Options())
                );
                endpoints.MapGroup("/v1").MapOpenTransportNotAllowed("items/{key}");
            })
            .ConfigureAwait(false);

        // Routing's own exception type is internal to ASP.NET Core.
        var thrown = await Expect
            .ThrowsAsync<Exception>(async () =>
            {
                using var client = app.GetTestClient();
                _ = await RestHttp
                    .SendAsync(client, "GET", "/v1/items/one", "member")
                    .ConfigureAwait(false);
            })
            .ConfigureAwait(false);

        Expect.That(thrown.GetType().Name == "AmbiguousMatchException", thrown.GetType().Name);
    }

    [Test]
    public void ThreeOverlappingRoutesAreSearchedInRankOrder()
    {
        var literal = Route("a/b/c", "POST");
        var notProjected = Route("a/b/{x}", method: null);
        var parameterized = Route("a/{y}/c", "GET");
        List<(RestRoute, int)> offered = [(parameterized, 0), (notProjected, 0), (literal, 0)];

        var post = RestSelection.Of(offered, "/a/b/c", "POST");
        var get = RestSelection.Of(offered, "/a/b/c", "GET");
        var beside = RestSelection.Of(offered, "/a/z/c", "PUT");

        Expect.That(ReferenceEquals(post.Selected, literal), "the literal serves POST");
        Expect.That(ReferenceEquals(get.Selected, notProjected), "a non-REST path ends the search");
        Expect.That(get.Allow == "POST", get.Allow);
        Expect.That(beside.Selected is null, "PUT is not served");
        Expect.That(beside.Allow == "GET", beside.Allow);
    }

    [Test]
    [Arguments("operation")]
    [Arguments("notAllowed")]
    [Arguments("fallback")]
    public async Task MappingWithoutAddOpenTransportRestIsRefused(string mapping)
    {
        await using var app = WebApplication.CreateBuilder().Build();

        Action map = () =>
        {
            _ = mapping switch
            {
                "operation" => app.MapOpenTransportRest(
                    Operation("GET", "items"),
                    RestHost.Start(Options())
                ),
                "notAllowed" => app.MapOpenTransportNotAllowed("live"),
                _ => app.MapOpenTransportRestFallback(),
            };
        };

        Expect.Throws<InvalidOperationException>(map);
    }

    [Test]
    public void AddOpenTransportRestRegistersOnePolicy()
    {
        var services = new ServiceCollection();

        services.AddOpenTransportRest();
        var afterFirst = services.Count;
        services.AddOpenTransportRest();

        Expect.That(
            services.Count == afterFirst,
            "registrations: " + afterFirst + " after one call, " + services.Count + " after two"
        );
    }

    [Test]
    [Arguments("/v1/entries/client")]
    [Arguments("/v1/entries/client/")]
    [Arguments("/v1/entries/client/detail")]
    [Arguments("/v1/entries/client/a/b")]
    [Arguments("/v1/entries/client/a/b/c/d")]
    [Arguments("/v1/local/client")]
    [Arguments("/v1/local/client/detail")]
    public async Task ClientChannelSubtreeHidesThePlaceholderRoutes(string path)
    {
        await using var app = await StartAsync(map: MapClientChannels).ConfigureAwait(false);
        using var client = app.GetTestClient();

        foreach (var method in new[] { "GET", "DELETE" })
        {
            var answer = await RestHttp
                .SendAsync(client, method, path, "member")
                .ConfigureAwait(false);

            ExpectNotAllowed(answer, allow: null);
        }

        var preflight = await PreflightAsync(client, "GET", AllowedOrigin, path)
            .ConfigureAwait(false);

        ExpectNotAllowed(preflight, allow: null);
        ExpectNoCors(preflight);
    }

    [Test]
    public async Task APathBesideTheClientChannelStillReachesThePlaceholderRoute()
    {
        await using var app = await StartAsync(map: MapClientChannels).ConfigureAwait(false);
        using var client = app.GetTestClient();

        var other = await RestHttp
            .SendAsync(client, "GET", "/v1/entries/clients/a", "member")
            .ConfigureAwait(false);
        var otherCasing = await SendRawAsync(app, "GET", "/v1/entries/CLIENT/a")
            .ConfigureAwait(false);
        var encoded = await SendRawAsync(app, "GET", "/v1/entries/%63lient/a")
            .ConfigureAwait(false);

        ExpectBody(other, "read:clients");
        ExpectBody(otherCasing, "read:CLIENT");
        Expect.That(encoded.Status == 400, "status " + encoded.Status);
        var problem = RestHttp.ReadProblem(encoded.Body);
        Expect.That(problem.Detail == "non-canonical-text", problem.Detail);
    }

    [Test]
    public async Task EncodedSlashStaysInsideThePlaceholderSegment()
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                var options = Options();
                endpoints.MapOpenTransportRest(Operation("GET", "{name}"), RestHost.Start(options));
                endpoints.MapOpenTransportRest(
                    Operation("GET", "publish/{part}"),
                    RestHost.Start(options)
                );
            })
            .ConfigureAwait(false);

        // TestServer keeps %2F in the path, as Kestrel does.
        var answer = await RestHttp
            .SendFeatureAsync(
                app.GetTestServer(),
                "GET",
                "/publish%2Fdetail",
                "member",
                rawTarget: "/publish%2Fdetail"
            )
            .ConfigureAwait(false);

        ExpectBody(answer, "read:publish/detail");
    }

    [Test]
    public async Task EncodedLiteralIsNotTheLiteralOfAPost()
    {
        await using var app = await StartAsync().ConfigureAwait(false);

        var answer = await SendRawAsync(app, "POST", "/%70ublish").ConfigureAwait(false);

        ExpectNotAllowed(answer, "GET");
    }

    [Test]
    [Arguments("DELETE", "/publish", 405)]
    [Arguments("GET", "/client", 405)]
    [Arguments("GET", "/no/such/path", 404)]
    public async Task ARefusalBeforeSelectionIsProblemJsonWhateverAcceptSays(
        string method,
        string path,
        int status
    )
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        foreach (var accept in new[] { "application/msgpack", "text/html" })
        {
            var answer = await RestHttp
                .SendAsync(
                    client,
                    method,
                    path,
                    "member",
                    new Dictionary<string, string> { ["accept"] = accept }
                )
                .ConfigureAwait(false);

            Expect.That(answer.Status == status, "status " + answer.Status);
            var type = answer.Header("Content-Type");
            Expect.That(type == "application/problem+json", type);
            Expect.That(RestHttp.ReadProblem(answer.Body).Status == status, "problem status");
        }
    }

    [Test]
    [Arguments("GET", "/publish", "member", 200)]
    [Arguments("GET", "/publish", null, 401)]
    [Arguments("GET", "/publish?page=2", "member", 400)]
    [Arguments("DELETE", "/publish", "member", 405)]
    [Arguments("OPTIONS", "/publish", null, 405)]
    [Arguments("GET", "/client", "member", 405)]
    [Arguments("GET", "/no/such/path", "member", 404)]
    public async Task AnActualResponseVariesOnOriginAndOnlyAnAllowedOriginReadsIt(
        string method,
        string path,
        string? principal,
        int status
    )
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var without = await RestHttp
            .SendAsync(client, method, path, principal)
            .ConfigureAwait(false);
        var allowed = await RestHttp
            .SendAsync(client, method, path, principal, Origin(AllowedOrigin))
            .ConfigureAwait(false);

        Expect.That(without.Status == status, "status " + without.Status);
        Expect.That(without.Header("Vary") == "Origin", without.Header("Vary"));
        ExpectNoCors(without);
        Expect.That(allowed.Status == status, "status " + allowed.Status);
        Expect.That(allowed.Header("Vary") == "Origin", allowed.Header("Vary"));
        Expect.That(
            allowed.Header("Access-Control-Allow-Origin") == AllowedOrigin,
            allowed.Header("Access-Control-Allow-Origin")
        );
        Expect.That(
            allowed.Header("Access-Control-Expose-Headers") == "Allow, WWW-Authenticate",
            allowed.Header("Access-Control-Expose-Headers")
        );
        Expect.That(allowed.Header("Access-Control-Allow-Credentials") is null, "credentials");
    }

    // The 403 of the origin itself, and the refusals that come before it in OT-SES-803.
    [Test]
    [Arguments("GET", "/publish", 403)]
    [Arguments("GET", "/publish?page=2", 400)]
    [Arguments("GET", "/publish?access_token=x", 400)]
    [Arguments("DELETE", "/publish", 405)]
    [Arguments("GET", "/client", 405)]
    [Arguments("GET", "/no/such/path", 404)]
    public async Task AForeignOriginGetsNoCorsHeaderAndNeverReachesTheHandler(
        string method,
        string path,
        int status
    )
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, method, path, "member", Origin("https://elsewhere.example"))
            .ConfigureAwait(false);

        Expect.That(answer.Status == status, "status " + answer.Status);
        Expect.That(answer.Header("Content-Type") == "application/problem+json", "problem");
        Expect.That(answer.Header("Vary") == "Origin", answer.Header("Vary"));
        ExpectNoCors(answer);
    }

    [Test]
    [Arguments("/publish", "GET", "https://elsewhere.example", 403)]
    [Arguments("/publish", "DELETE", AllowedOrigin, 405)]
    [Arguments("/client", "GET", AllowedOrigin, 405)]
    [Arguments("/no/such/path", "GET", AllowedOrigin, 404)]
    public async Task ARefusedPreflightCarriesNoCorsHeader(
        string path,
        string requested,
        string origin,
        int status
    )
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await PreflightAsync(client, requested, origin, path).ConfigureAwait(false);

        Expect.That(answer.Status == status, "status " + answer.Status);
        ExpectNoCors(answer);
    }

    [Test]
    [Arguments("/b/client", "https://a.example", "https://a.example")]
    [Arguments("/b/client/x/y", "https://a.example", "https://a.example")]
    [Arguments("/no/such/path", "https://a.example", "https://a.example")]
    [Arguments("/no/such/path", "https://b.example", "https://b.example")]
    [Arguments("/b/live", "https://b.example", "https://b.example")]
    [Arguments("/b/client", "https://b.example", "https://b.example")]
    [Arguments("/b/live", AllowedOrigin, AllowedOrigin)]
    [Arguments("/no/such/path", AllowedOrigin, AllowedOrigin)]
    [Arguments("/b/live", "https://c.example", null)]
    [Arguments("/no/such/path", "https://c.example", null)]
    public async Task ARefusalCarriesOnlyTheListedOrigin(
        string path,
        string origin,
        string? allowed
    )
    {
        await using var app = await StartAsync(map: static endpoints => MapTwoServices(endpoints))
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "GET", path, "member", Origin(origin))
            .ConfigureAwait(false);

        Expect.That(answer.Status is 404 or 405, "status " + answer.Status);
        Expect.That(answer.Header("Vary") == "Origin", answer.Header("Vary"));
        var readable = answer.Header("Access-Control-Allow-Origin");
        Expect.That(readable == allowed, readable);
    }

    [Test]
    public async Task AnUnknownPathAnswersTheOneListWhateverItsHost()
    {
        await using var app = await StartAsync(map: static endpoints =>
                MapTwoServices(endpoints, secondHost: "second.example")
            )
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var alone = await RestHttp
            .SendAsync(
                client,
                "GET",
                "http://first.example/no/such/path",
                headers: Origin("https://a.example")
            )
            .ConfigureAwait(false);
        var shared = await RestHttp
            .SendAsync(
                client,
                "GET",
                "http://second.example/no/such/path",
                headers: Origin("https://a.example")
            )
            .ConfigureAwait(false);

        Expect.That(
            alone.Header("Access-Control-Allow-Origin") == "https://a.example",
            alone.Header("Access-Control-Allow-Origin")
        );
        Expect.That(
            shared.Header("Access-Control-Allow-Origin") == "https://a.example",
            shared.Header("Access-Control-Allow-Origin")
        );
        var unlisted = await RestHttp
            .SendAsync(
                client,
                "GET",
                "http://second.example/no/such/path",
                headers: Origin("https://c.example")
            )
            .ConfigureAwait(false);
        ExpectNoCors(unlisted);
    }

    // StartAsync maps one more fallback after those of the map, as a second service does.
    [Test]
    [Arguments("/no/such/path")]
    [Arguments("/no/such/file.json")]
    public async Task TwoServicesWithAFallbackEachAnswerOneUnknownOperation(string path)
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                MapTwoServices(endpoints);
                endpoints.MapOpenTransportRestFallback();
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var shared = await RestHttp
            .SendAsync(client, "GET", path, headers: Origin(AllowedOrigin))
            .ConfigureAwait(false);
        var partial = await RestHttp
            .SendAsync(client, "GET", path, headers: Origin("https://b.example"))
            .ConfigureAwait(false);

        ExpectUnknown(shared);
        Expect.That(
            shared.Header("Access-Control-Allow-Origin") == AllowedOrigin,
            shared.Header("Access-Control-Allow-Origin")
        );
        ExpectUnknown(partial);
        Expect.That(
            partial.Header("Access-Control-Allow-Origin") == "https://b.example",
            partial.Header("Access-Control-Allow-Origin")
        );
        var unlisted = await RestHttp
            .SendAsync(client, "GET", path, headers: Origin("https://c.example"))
            .ConfigureAwait(false);
        ExpectUnknown(unlisted);
        ExpectNoCors(unlisted);
    }

    [Test]
    [Arguments("/no/such/path")]
    [Arguments("/g/no/such/path")]
    public async Task AFallbackMappedTwiceOnOneBuilderOrPrefixAnswersOnce(string path)
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                endpoints.MapOpenTransportRestFallback();
                endpoints.MapGroup("/g").MapOpenTransportRestFallback();
                endpoints.MapGroup("/G").MapOpenTransportRestFallback();
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp.SendAsync(client, "GET", path).ConfigureAwait(false);

        ExpectUnknown(answer);
    }

    [Test]
    [Arguments("http://one.example/g/x", "one")]
    [Arguments("http://two.example/g/x", "two")]
    public async Task FallbacksOfDifferentHostsKeepTheirOwnConventions(string url, string marker)
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                foreach (var name in FallbackHosts)
                {
                    endpoints
                        .MapGroup("/g")
                        .MapOpenTransportRestFallback()
                        .WithMetadata(new Marker(name))
                        .RequireHost(name + ".example");
                }
            })
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp.SendAsync(client, "GET", url).ConfigureAwait(false);

        ExpectUnknown(answer);
        Expect.That(
            answer.Header("X-Endpoint-Marker") == marker,
            answer.Header("X-Endpoint-Marker")
        );
    }

    [Test]
    public async Task AFileLikeUnknownPathIsAProblem()
    {
        await using var app = await StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "GET", "/no/such/file.json", "member")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 404, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type")
        );
        Expect.That(answer.Header("Vary") == "Origin", answer.Header("Vary"));
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unknown-operation", problem.Title);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ANonRestPathThatDiffersInCaseFromARestPathIsNotAmbiguous(bool restFirst)
    {
        await using var app = await StartAsync(map: endpoints =>
            {
                var options = Options();
                Action rest = () =>
                    endpoints.MapOpenTransportRest(
                        Operation("GET", "foo"),
                        RestHost.Start(options)
                    );
                Action notAllowed = () =>
                    endpoints.MapOpenTransportNotAllowed("Foo", RestHost.Start(options));
                (restFirst ? rest : notAllowed)();
                (restFirst ? notAllowed : rest)();
            })
            .ConfigureAwait(false);

        foreach (var method in new[] { "GET", "POST" })
        {
            var session = await SendRawAsync(app, method, "/Foo").ConfigureAwait(false);
            var neither = await SendRawAsync(app, method, "/FOO").ConfigureAwait(false);

            ExpectNotAllowed(session, allow: null);
            Expect.That(neither.Status == 404, "status " + neither.Status);
        }

        var served = await SendRawAsync(app, "GET", "/foo").ConfigureAwait(false);
        var refused = await SendRawAsync(app, "POST", "/foo").ConfigureAwait(false);

        ExpectBody(served, "published");
        ExpectNotAllowed(refused, "GET");
    }

    [Test]
    public async Task NonRestPathsMappedTwiceOrInTwoCasingsAreNotAmbiguous()
    {
        await using var app = await StartAsync(map: static endpoints =>
            {
                endpoints.MapOpenTransportNotAllowed("foo");
                endpoints.MapOpenTransportNotAllowed("Foo");
                endpoints.MapOpenTransportNotAllowed("foo");
            })
            .ConfigureAwait(false);

        foreach (var path in new[] { "/foo", "/Foo" })
        {
            var answer = await SendRawAsync(app, "GET", path).ConfigureAwait(false);

            ExpectNotAllowed(answer, allow: null);
        }

        var neither = await SendRawAsync(app, "GET", "/FOO").ConfigureAwait(false);

        Expect.That(neither.Status == 404, "status " + neither.Status);
    }

    [Test]
    [Arguments("/t/{tenant:int}")]
    [Arguments("/t/{tenant=one}")]
    public async Task AGroupPrefixWithAConstraintOrADefaultIsRefused(string prefix)
    {
        await using var app = App();
        app.MapGroup(prefix)
            .MapOpenTransportRest(Operation("GET", "items"), RestHost.Start(Options()));

        Expect.Throws<InvalidOperationException>(() =>
            _ = ((IEndpointRouteBuilder)app)
                .DataSources.SelectMany(static source => source.Endpoints)
                .ToArray()
        );
    }

    // Two services, each with its own allow list and one origin they share.
    private static void MapTwoServices(WebApplication endpoints, string? secondHost = null)
    {
        var first = new RestHostOptions(new RestValidator());
        var second = new RestHostOptions(new RestValidator());
        endpoints.MapOpenTransportRest(Operation("GET", "a/{name}"), RestHost.Start(first));
        IEndpointConventionBuilder[] others =
        [
            endpoints.MapOpenTransportRest(Operation("GET", "b/{name}"), RestHost.Start(second)),
            endpoints.MapOpenTransportNotAllowed("b/live", RestHost.Start(second)),
            endpoints.MapOpenTransportNotAllowed(
                "b/client/{**opentransportClientChannel}",
                RestHost.Start(second)
            ),
        ];
        if (secondHost is not null)
        {
            foreach (var other in others)
            {
                other.RequireHost(secondHost);
            }
        }
    }

    private static void MapClientChannels(WebApplication endpoints)
    {
        var options = Options();
        endpoints.MapOpenTransportRest(
            Operation("GET", "v1/entries/{name}"),
            RestHost.Start(options)
        );
        endpoints.MapOpenTransportRest(
            Operation("GET", "v1/entries/{name}/{b}"),
            RestHost.Start(options)
        );
        endpoints.MapOpenTransportRest(
            Operation("GET", "v1/entries/{name}/{b}/{c}"),
            RestHost.Start(options)
        );
        endpoints.MapOpenTransportRest(
            Operation("GET", "v1/local/{name}"),
            RestHost.Start(options)
        );
        endpoints.MapOpenTransportRest(
            Operation("GET", "v1/local/{name}/detail"),
            RestHost.Start(options)
        );
        endpoints.MapOpenTransportNotAllowed("v1/entries/changed");
        endpoints.MapOpenTransportNotAllowed("v1/entries/client/{**opentransportClientChannel}");
        endpoints.MapOpenTransportNotAllowed("v1/local/client/{**opentransportClientChannel}");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ATwinRoutingRanksHigherAnswersInEitherMappingOrder(
        bool preferredFirst,
        bool byOrder
    )
    {
        await using var app = await StartAsync(map: endpoints =>
                MapTwins(
                    preferredFirst,
                    byOrder,
                    () =>
                        endpoints.MapOpenTransportRest(
                            Operation("GET", "items"),
                            RestHost.Start(Options())
                        )
                )
            )
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var read = await RestHttp
            .SendAsync(client, "GET", "http://admin.example/items", "member")
            .ConfigureAwait(false);
        var preflight = await PreflightAsync(
                client,
                "GET",
                AllowedOrigin,
                "http://admin.example/items"
            )
            .ConfigureAwait(false);

        Expect.That(read.Status == 200, "status " + read.Status);
        Expect.That(read.Header("X-Endpoint-Marker") == "preferred", "read");
        Expect.That(preflight.Status == 204, "preflight " + preflight.Status);
        Expect.That(preflight.Header("X-Endpoint-Marker") == "preferred", "preflight");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ANotAllowedTwinRoutingRanksHigherAnswersInEitherMappingOrder(
        bool preferredFirst,
        bool byOrder
    )
    {
        await using var app = await StartAsync(map: endpoints =>
                MapTwins(
                    preferredFirst,
                    byOrder,
                    () => endpoints.MapOpenTransportNotAllowed("items")
                )
            )
            .ConfigureAwait(false);
        using var client = app.GetTestClient();

        var read = await RestHttp
            .SendAsync(client, "GET", "http://admin.example/items", "member")
            .ConfigureAwait(false);

        ExpectNotAllowed(read, null);
        Expect.That(read.Header("X-Endpoint-Marker") == "preferred", "marker");
    }

    [Test]
    public async Task ADirectCallInsideARoutedRequestIsJudgedByItsOwnOperation()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        ListOrigins(builder.Services);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var options = Options();
        var other = Operation("GET", "things/{name}");
        app.UseRouting();
        app.Use(
            (HttpContext context, RequestDelegate _) =>
                RestEndpointRuntime.HandleAsync(context, other, RestHost.Start(options))
        );
        app.MapOpenTransportRest(Operation("GET", "items/{name}"), RestHost.Start(options));
        await app.StartAsync().ConfigureAwait(false);
        using var client = app.GetTestClient();

        var answer = await RestHttp
            .SendAsync(client, "GET", "/items/one", "member")
            .ConfigureAwait(false);

        ExpectUnknown(answer);
    }

    [Test]
    public void SelectingARouteCapturesNoParameter()
    {
        List<(RestRoute, int)> offered = [(Route("items/{name}", "GET"), 0)];
        var path = "/items/" + new string('a', 30_000);
        _ = RestSelection.Of(offered, path, "GET");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var selection = RestSelection.Of(offered, path, "GET");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Expect.That(selection.Selected is not null, "not selected");
        Expect.That(allocated < 4096, "allocated " + allocated);
    }

    private static void MapTwins(
        bool preferredFirst,
        bool byOrder,
        Func<IEndpointConventionBuilder> map
    )
    {
        Action generic = () => map().WithMetadata(new Marker("generic"));
        Action preferred = () =>
        {
            var endpoint = map();
            endpoint.WithMetadata(new Marker("preferred"));
            if (byOrder)
            {
                endpoint.Add(static built => ((RouteEndpointBuilder)built).Order = -1);
            }
            else
            {
                endpoint.RequireHost("admin.example");
            }
        };

        (preferredFirst ? preferred : generic)();
        (preferredFirst ? generic : preferred)();
    }

    private static Dictionary<string, string> Origin(string origin) =>
        new() { ["origin"] = origin };

    private static RestRoute Route(string template, string? method) =>
        new(RestPath.ParseTemplate(template), method);

    private static WebApplication App()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        ListOrigins(builder.Services);
        return builder.Build();
    }

    // The one allowed-origin list (design section 1) of every app in this file. These are the origins the per-service
    // lists used to hold: a listed origin is allowed on every route of the app, an unlisted one on none.
    private static readonly string[] ListedOrigins =
    [
        AllowedOrigin,
        "https://a.example",
        "https://b.example",
    ];

    private static void ListOrigins(IServiceCollection services) =>
        services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins(ListedOrigins))
        );

    private static async Task<WebApplication> StartAsync(
        bool reversed = false,
        string? pathBase = null,
        string? publishHost = null,
        string? readHost = null,
        bool catchAll = false,
        Action<WebApplication>? map = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        ListOrigins(builder.Services);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (pathBase is not null)
        {
            builder.Services.AddAuthorization(static authorization =>
                authorization.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build()
            );
        }

        var app = builder.Build();
        if (pathBase is not null)
        {
            app.UsePathBase(pathBase);
            app.UseRouting();
            app.UseAuthorization();
        }

        app.Use(
            static (context, next) =>
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<Marker>() is { } marker)
                {
                    context.Response.Headers["X-Endpoint-Marker"] = marker.Name;
                }

                return next(context);
            }
        );

        if (map is null)
        {
            MapOverlapping(app, reversed, publishHost, readHost);
        }
        else
        {
            map(app);
        }

        if (catchAll)
        {
            app.Map("{**rest}", static () => "host");
        }

        app.MapOpenTransportRestFallback();
        await app.StartAsync().ConfigureAwait(false);
        return app;
    }

    private static void MapOverlapping(
        WebApplication app,
        bool reversed,
        string? publishHost,
        string? readHost
    )
    {
        var options = Options();
        Action publish = () =>
        {
            var endpoint = app.MapOpenTransportRest(
                Operation("POST", "publish"),
                RestHost.Start(options)
            );
            if (publishHost is not null)
            {
                endpoint.RequireHost(publishHost);
            }
        };
        Action read = () =>
        {
            var endpoint = app.MapOpenTransportRest(
                    Operation("GET", "{name}"),
                    RestHost.Start(options)
                )
                .WithMetadata(new Marker("read"));
            if (readHost is not null)
            {
                endpoint.RequireHost(readHost);
            }
        };

        (reversed ? read : publish)();
        (reversed ? publish : read)();
        app.MapOpenTransportNotAllowed("live");
        app.MapOpenTransportNotAllowed("changed");
        app.MapOpenTransportNotAllowed("client");
    }

    private static RestHostOptions Options() => new(new RestValidator());

    private static RestOperation Operation(string method, string template)
    {
        var parameters = template
            .Split('/')
            .Where(static part => part.StartsWith('{', StringComparison.Ordinal))
            .Select(static part => new ParameterSlot(part[1..^1], SlotKind.String))
            .ToArray();
        return new RestOperation(
            method,
            template,
            new OperationDescriptor(template, CallShape.Unary, parameters, Member),
            (invocation, _) =>
            {
                var text =
                    invocation.Parameters.Count == 0
                        ? "published"
                        : "read:" + ((SlotValue.StringValue)invocation.Parameters[0]).Value;
                invocation.CompleteUnary(Wires.JsonString(text));
                return ValueTask.CompletedTask;
            }
        );
    }

    private static Task<RestAnswer> PostPublishAsync(HttpClient client, string target) =>
        RestHttp.SendAsync(
            client,
            "POST",
            target,
            "member",
            new Dictionary<string, string> { ["content-type"] = "application/json" },
            Encoding.UTF8.GetBytes("{}")
        );

    private static Task<RestAnswer> PreflightAsync(
        HttpClient client,
        string requested,
        string? origin,
        string path = "/publish"
    )
    {
        var headers = new Dictionary<string, string>
        {
            ["access-control-request-method"] = requested,
        };
        if (origin is not null)
        {
            headers["origin"] = origin;
        }

        return RestHttp.SendAsync(client, "OPTIONS", path, headers: headers);
    }

    // HttpClient normalizes the target, so the raw target is set on the server's request.
    private static Task<RestAnswer> SendRawAsync(
        WebApplication app,
        string method,
        string rawTarget
    ) =>
        RestHttp.SendFeatureAsync(
            app.GetTestServer(),
            method,
            Uri.UnescapeDataString(rawTarget),
            "member",
            rawTarget: rawTarget
        );

    [Test]
    [Arguments("x/{id}.json")]
    [Arguments("x/v{version}")]
    [Arguments("x/{id?}")]
    [Arguments("x/{id:int}")]
    [Arguments("x/{id=1}")]
    [Arguments("x/{*rest}")]
    [Arguments("x/{**rest}/y")]
    [Arguments("x/{}")]
    public async Task ANotAllowedPathOfAnotherSegmentFormIsRefusedAsItIsMapped(string path)
    {
        await using var app = App();

        Action map = () => app.MapOpenTransportNotAllowed(path);

        Expect.Throws<ArgumentException>(map);
    }

    [Test]
    public void MatchingALongPathDoesNotSplitIt()
    {
        var template = RestPath.ParseTemplate("h/client");
        var path = "/h/client" + new string('/', 30_000);
        _ = RestPath.TryMatch(path, template, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var matched = RestPath.TryMatch(path, template, out _);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Expect.That(!matched, "matched");
        Expect.That(allocated < 1024, "allocated " + allocated);
    }

    private static void ExpectBody(RestAnswer answer, string text)
    {
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(BytesEqual.Of(answer.Body, Wires.JsonString(text)), "body is not " + text);
    }

    private static void ExpectNoCors(RestAnswer answer)
    {
        Expect.That(answer.Header("Access-Control-Allow-Origin") is null, "Allow-Origin");
        Expect.That(answer.Header("Access-Control-Allow-Methods") is null, "Allow-Methods");
        Expect.That(answer.Header("Access-Control-Allow-Headers") is null, "Allow-Headers");
        Expect.That(answer.Header("Access-Control-Expose-Headers") is null, "Expose-Headers");
        Expect.That(answer.Header("Access-Control-Allow-Credentials") is null, "Credentials");
    }

    private static void ExpectUnknown(RestAnswer answer)
    {
        Expect.That(answer.Status == 404, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unknown-operation", problem.Title);
    }

    private static void ExpectNotAllowed(RestAnswer answer, string? allow)
    {
        Expect.That(answer.Status == 405, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "not-allowed", problem.Title);
        Expect.That(answer.Header("Allow") == allow, answer.Header("Allow"));
    }

    private sealed record Marker(string Name);
}
