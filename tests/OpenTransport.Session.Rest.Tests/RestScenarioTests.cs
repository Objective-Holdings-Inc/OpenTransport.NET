using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestScenarioTests
{
    [Test]
    public async Task RestUnaryGet()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/json",
            answer.Header("Content-Type")
        );
        Expect.That(answer.Header("Cache-Control") == "no-store", answer.Header("Cache-Control"));
        Expect.That(
            BytesEqual.Of(answer.Body, Wires.Item(SessionCodecKind.Json, Wires.ItemId, "first")),
            "item"
        );
    }

    [Test]
    public async Task RestDefaultAcceptIsJson()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string> { ["accept"] = "*/*" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/json",
            answer.Header("Content-Type")
        );
    }

    [Test]
    public async Task RestUnaryPostMsgpack()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/msgpack",
                    ["accept"] = "application/msgpack",
                },
                Wires.Item(SessionCodecKind.MessagePack, Wires.ItemId, "draft")
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/msgpack",
            answer.Header("Content-Type")
        );
        Expect.That(
            BytesEqual.Of(
                answer.Body,
                Wires.Item(SessionCodecKind.MessagePack, Wires.ItemId, "saved")
            ),
            "saved"
        );
    }

    [Test]
    public async Task RestTwoParameters()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/at/7/2026-12-02", "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            BytesEqual.Of(answer.Body, Wires.Item(SessionCodecKind.Json, Wires.ItemId, "seventh")),
            "seventh"
        );
    }

    [Test]
    public async Task RestNonCanonicalParameter()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/0B9E3F2A-4C1D-4E8F-9A7B-1C2D3E4F5A6B",
                "member",
                400,
                "invalid-data",
                "non-canonical-text"
            )
            .ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/at/07/2026-12-02",
                "member",
                400,
                "invalid-data",
                "syntax"
            )
            .ConfigureAwait(false);
        var encodedHyphen = await RestHttp
            .SendFeatureAsync(
                host.Server,
                "GET",
                "/v1/items/at/7/2026-12-02",
                principal: "member",
                rawTarget: "/v1/items/at/7/2026%2D12%2D02"
            )
            .ConfigureAwait(false);
        Expect.That(encodedHyphen.Status == 400, "encoded hyphen " + encodedHyphen.Status);
        var encodedProblem = RestHttp.ReadProblem(encodedHyphen.Body);
        Expect.That(encodedProblem.Title == "invalid-data", encodedProblem.Title);
        Expect.That(encodedProblem.Detail == "non-canonical-text", encodedProblem.Detail);
    }

    [Test]
    public async Task RestServerStream()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/watch/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/vnd.opentransport.json-frames",
                },
                Wires.Empty(SessionCodecKind.Json)
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/vnd.opentransport.json-frames",
            answer.Header("Content-Type")
        );
        var frames = ReadFrames(answer.Body);
        Expect.That(frames.Count == 3, "message, message, end: " + frames.Count);
        Expect.That(frames[0].Type == FrameType.Message, "first");
        Expect.That(
            BytesEqual.Of(frames[0].Payload.ToArray(), Wires.Tick(SessionCodecKind.Json, 1)),
            "tick 1"
        );
        Expect.That(
            BytesEqual.Of(frames[1].Payload.ToArray(), Wires.Tick(SessionCodecKind.Json, 2)),
            "tick 2"
        );
        Expect.That(frames[2].Type == FrameType.End, "end");
    }

    [Test]
    public async Task RestServerStreamProblemAfter200()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        host.Tracking.WatchFailAfterFirst = true;
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/watch/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/msgpack",
                    ["accept"] = "application/vnd.opentransport.msgpack-frames",
                },
                Wires.Empty(SessionCodecKind.MessagePack)
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/vnd.opentransport.msgpack-frames",
            answer.Header("Content-Type")
        );
        var frames = ReadFrames(answer.Body);
        Expect.That(frames.Count == 2, "message then problem: " + frames.Count);
        Expect.That(frames[0].Type == FrameType.Message, "first");
        Expect.That(frames[1].Type == FrameType.Problem, "problem frame");
        var problem = RestHttp.ReadProblem(
            frames[1].Payload.ToArray(),
            SessionCodecKind.MessagePack
        );
        Expect.That(problem.Status == 404, "404");
        Expect.That(problem.Title == "Item removed", problem.Title);
        Expect.That(problem.Type == "https://app.example/problems/item-removed", problem.Type);
    }

    [Test]
    public async Task RestClientStream()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items/upload",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                    ["accept"] = "application/json",
                },
                Wires.Frames(
                    SessionCodecKind.Json,
                    Wires.Tick(SessionCodecKind.Json, 1),
                    Wires.Tick(SessionCodecKind.Json, 2)
                )
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(BytesEqual.Of(answer.Body, Wires.Tick(SessionCodecKind.Json, 3)), "count 3");
    }

    [Test]
    public async Task RestClientStreamMissingEnd()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "POST",
                "/v1/items/upload",
                "member",
                400,
                "invalid-data",
                "missing-end",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.opentransport.json-frames",
                },
                Wires.MessageOnly(Wires.Tick(SessionCodecKind.Json, 1))
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestNotProjected()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/chat/" + Wires.ItemId.ToString("D"),
                "member",
                405,
                "not-allowed"
            )
            .ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/items/notify", "member", 405, "not-allowed")
            .ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/items/client", "member", 405, "not-allowed")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestSessionOnlyHubOperation()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/local/latest", "member", 405, "not-allowed")
            .ConfigureAwait(false);
        await ExpectProblem(host, "POST", "/v1/local/follow", "member", 405, "not-allowed")
            .ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/local/latest", principal: null, 405, "not-allowed")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestWrongMethod()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "DELETE",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member"
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 405, "status " + answer.Status);
        Expect.That(answer.Header("Allow") == "GET", answer.Header("Allow"));
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "not-allowed", problem.Title);
    }

    [Test]
    public async Task RestUnknownPath()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/items/nothing", "member", 404, "unknown-operation")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestQueryRefused()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D") + "?page=2",
                "member",
                400,
                "query-not-allowed"
            )
            .ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D") + "?access_token=abc",
                principal: null,
                400,
                "token-in-url"
            )
            .ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D") + "?access%5Ftoken=abc",
                principal: null,
                400,
                "token-in-url"
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestGetWithBodyIsInvalidData()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string>
                {
                    ["accept"] = "application/json",
                    ["content-type"] = "application/json",
                },
                Wires.JsonString("body")
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 400, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "invalid-data", problem.Title);
        Expect.That(host.Tracking.Gets == 0, "handler reached");
    }

    [Test]
    public async Task RestNoToken()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                headers: new Dictionary<string, string> { ["cookie"] = "session=abc" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 401, "status " + answer.Status);
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            answer.Header("WWW-Authenticate")
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
    }

    [Test]
    public async Task RestAnonymousOperation()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/welcome",
                headers: new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(BytesEqual.Of(answer.Body, Wires.JsonString("welcome")), "welcome");
    }

    [Test]
    public async Task RestAnonymousOperationRefusedToken()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/welcome",
                "refused",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 401, "status " + answer.Status);
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            answer.Header("WWW-Authenticate")
        );
    }

    [Test]
    public async Task RestAnonymousOperationMalformedAuthorization()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        string[] values =
        [
            "Basic dXNlcjpwYXNz",
            "Bearer",
            "bearer abc",
            "",
            "Bearer abc, Bearer def",
            "Bearer  x",
            "Bearer\tx",
            "Bearer ab$c",
        ];
        foreach (var value in values)
        {
            var answer = await RestHttp
                .SendFeatureAsync(host.Server, "GET", "/v1/public/welcome", authorization: value)
                .ConfigureAwait(false);
            Expect.That(answer.Status == 401, value + " -> " + answer.Status);
            Expect.That(answer.Header("WWW-Authenticate") == "Bearer", value + " www-authenticate");
        }
    }

    [Test]
    public async Task RestForbidden()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "POST",
                "/v1/echo",
                "outsider",
                403,
                "forbidden",
                headers: new Dictionary<string, string> { ["content-type"] = "application/json" },
                body: "{\"a\":1}"u8.ToArray()
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestEmptyRolesDeniesAll()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/public/locked", "member", 403, "forbidden")
            .ConfigureAwait(false);
        var unauthenticated = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/locked",
                headers: new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(unauthenticated.Status == 401, "status " + unauthenticated.Status);
        Expect.That(host.Tracking.LockedCalls == 0, "handler reached");
    }

    [Test]
    public async Task RestMediaTypes()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "POST",
                "/v1/items",
                "member",
                400,
                "unsupported-media-type",
                headers: new Dictionary<string, string>
                {
                    ["content-type"] = "application/json; charset=utf-8",
                },
                body: Wires.Item(SessionCodecKind.Json, Wires.ItemId, "draft")
            )
            .ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                400,
                "unsupported-media-type",
                headers: new Dictionary<string, string> { ["accept"] = "text/html" }
            )
            .ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                400,
                "invalid-data",
                headers: new Dictionary<string, string> { ["content-type"] = "application/json" },
                body: "{}"u8.ToArray()
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestProblemSameAsSession()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.MissingId.ToString("D"),
                "member",
                new Dictionary<string, string> { ["accept"] = "application/msgpack" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 404, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/problem+msgpack",
            answer.Header("Content-Type")
        );
        var problem = RestHttp.ReadProblem(answer.Body, SessionCodecKind.MessagePack);
        Expect.That(problem.Title == "No such item", problem.Title);
        Expect.That(problem.Type == "https://app.example/problems/no-such-item", problem.Type);
    }

    [Test]
    public async Task RestCorsPreflight()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var allowed = await RestHttp
            .SendAsync(
                host.Client,
                "OPTIONS",
                "/v1/items",
                headers: new Dictionary<string, string>
                {
                    ["origin"] = "https://app.example",
                    ["access-control-request-method"] = "POST",
                    ["access-control-request-headers"] = "authorization,content-type",
                }
            )
            .ConfigureAwait(false);
        Expect.That(allowed.Status == 204, "status " + allowed.Status);
        Expect.That(
            allowed.Header("Access-Control-Allow-Origin") == "https://app.example",
            allowed.Header("Access-Control-Allow-Origin")
        );
        Expect.That(
            allowed.Header("Access-Control-Allow-Methods") == "POST",
            allowed.Header("Access-Control-Allow-Methods")
        );
        Expect.That(
            allowed.Header("Access-Control-Allow-Headers") == "Authorization, Content-Type, Accept",
            allowed.Header("Access-Control-Allow-Headers")
        );
        Expect.That(
            allowed.Header("Access-Control-Expose-Headers") == "Allow, WWW-Authenticate",
            allowed.Header("Access-Control-Expose-Headers")
        );
        Expect.That(allowed.Header("Vary") == "Origin", allowed.Header("Vary"));
        var refused = await RestHttp
            .SendAsync(
                host.Client,
                "OPTIONS",
                "/v1/items",
                headers: new Dictionary<string, string>
                {
                    ["origin"] = "https://elsewhere.example",
                    ["access-control-request-method"] = "POST",
                }
            )
            .ConfigureAwait(false);
        Expect.That(refused.Status == 403, "status " + refused.Status);
        Expect.That(
            refused.Header("Access-Control-Allow-Origin") is null,
            "no CORS on refused origin"
        );
        ExpectScenarioAbsentHeaders("rest-cors-preflight", allowed, refused);
    }

    [Test]
    public void AbsentHeadersAreRefusedWhateverTheirCase()
    {
        var answer = new RestAnswer(
            403,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Access-Control-Allow-Origin"] = "https://app.example",
            },
            []
        );
        using var named = JsonDocument.Parse(
            """{ "status": 403, "absentHeaders": ["access-control-allow-origin"] }"""
        );
        using var other = JsonDocument.Parse(
            """{ "status": 403, "absentHeaders": ["access-control-allow-credentials"] }"""
        );
        using var none = JsonDocument.Parse("""{ "status": 403 }""");

        Expect.Throws<InvalidOperationException>(() =>
            ExpectAbsentHeaders(named.RootElement, answer)
        );
        ExpectAbsentHeaders(other.RootElement, answer);
        ExpectAbsentHeaders(none.RootElement, answer);
    }

    [Test]
    public async Task RestCorsOnActualRequest()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var allowed = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string>
                {
                    ["accept"] = "application/json",
                    ["origin"] = "https://app.example",
                }
            )
            .ConfigureAwait(false);
        Expect.That(allowed.Status == 200, "status " + allowed.Status);
        Expect.That(
            allowed.Header("Access-Control-Allow-Origin") == "https://app.example",
            allowed.Header("Access-Control-Allow-Origin")
        );
        Expect.That(
            allowed.Header("Access-Control-Expose-Headers") == "Allow, WWW-Authenticate",
            allowed.Header("Access-Control-Expose-Headers")
        );
        Expect.That(allowed.Header("Vary") == "Origin", allowed.Header("Vary"));
        var refused = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member",
                new Dictionary<string, string>
                {
                    ["accept"] = "application/json",
                    ["origin"] = "https://elsewhere.example",
                }
            )
            .ConfigureAwait(false);
        Expect.That(refused.Status == 403, "status " + refused.Status);
        Expect.That(
            refused.Header("Access-Control-Allow-Origin") is null,
            "no CORS on refused origin"
        );
        Expect.That(
            refused.Header("Access-Control-Expose-Headers") is null,
            "no expose on refused origin"
        );
    }

    [Test]
    public async Task RestRequestValidatorReturns422()
    {
        await using var host = await RestApp
            .StartAsync(configure: services =>
                services.AddSingleton<
                    IRequestValidator<ReadOnlyMemory<byte>>,
                    RejectingItemValidator
                >()
            )
            .ConfigureAwait(false);
        var posts = host.Tracking.Posts;
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items",
                "member",
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/json",
                },
                Wires.Item(SessionCodecKind.Json, Wires.ItemId, "draft")
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 422, "status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type")
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "validation", problem.Title);
        Expect.That(problem.Type == ProblemCodes.TypePrefix + "validation", problem.Type);
        Expect.That(problem.Errors.Count == 1, "errors");
        Expect.That(problem.Errors[0].Path == "/tag", problem.Errors[0].Path);
        Expect.That(host.Tracking.Posts == posts, "handler reached");
    }

    [Test]
    public async Task RestUndeclaredHandlerProblemIs500()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.UndeclaredProblemId.ToString("D"),
                "member",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 500, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Type == ProblemCodes.TypePrefix + "internal-error", problem.Type);
    }

    [Test]
    public async Task RestJudgingOrder()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/nothing",
                principal: null,
                404,
                "unknown-operation"
            )
            .ConfigureAwait(false);
        var beforeMedia = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/0B9E3F2A-4C1D-4E8F-9A7B-1C2D3E4F5A6B",
                headers: new Dictionary<string, string> { ["accept"] = "text/html" }
            )
            .ConfigureAwait(false);
        Expect.That(beforeMedia.Status == 401, "credentials before media " + beforeMedia.Status);
        await ExpectProblem(
                host,
                "GET",
                "/v1/items/get/0B9E3F2A-4C1D-4E8F-9A7B-1C2D3E4F5A6B",
                "member",
                400,
                "unsupported-media-type",
                headers: new Dictionary<string, string> { ["accept"] = "text/html" }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestBearerTokenAtTheLimit()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member-8192-bytes",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(answer.Header("Cache-Control") == "no-store", answer.Header("Cache-Control"));
    }

    [Test]
    public async Task RestBearerTokenOverTheLimit()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var gets = host.Tracking.Gets;
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "member-8193-bytes",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 401, "status " + answer.Status);
        Expect.That(
            answer.Header("WWW-Authenticate") == "Bearer",
            answer.Header("WWW-Authenticate")
        );
        Expect.That(host.Tracking.Gets == gets, "handler reached");
    }

    [Test]
    public async Task RestTwoAuthorizationFields()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var gets = host.Tracking.Gets;
        var welcome = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/welcome",
                headers: new Dictionary<string, string> { ["accept"] = "application/json" },
                authorizationFields: ["Bearer abc", "Bearer def"]
            )
            .ConfigureAwait(false);
        Expect.That(welcome.Status == 401, "welcome " + welcome.Status);
        var get = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                headers: new Dictionary<string, string> { ["accept"] = "application/json" },
                authorizationFields: ["Bearer abc", "Bearer def"]
            )
            .ConfigureAwait(false);
        Expect.That(get.Status == 401, "get " + get.Status);
        Expect.That(host.Tracking.Gets == gets, "handler reached");
    }

    [Test]
    [Arguments("rest-overlap-selects-by-method")]
    [Arguments("rest-overlap-literal-before-placeholder")]
    [Arguments("rest-overlap-literal-is-case-sensitive")]
    [Arguments("rest-overlap-raw-path")]
    [Arguments("rest-overlap-method-not-allowed")]
    [Arguments("rest-overlap-no-candidate")]
    [Arguments("rest-overlap-preflight")]
    [Arguments("rest-overlap-not-projected-hides-placeholder")]
    [Arguments("rest-cors-vary-on-actual-responses")]
    public async Task SharedScenario(string id)
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        using var document = ReadScenarios();
        RestAnswer? answer = null;
        foreach (var step in Steps(document, id))
        {
            var actor = step.GetProperty("actor").GetString();
            if (actor == "client")
            {
                answer = await SendAsync(host, step.GetProperty("http")).ConfigureAwait(false);
            }
            else if (actor == "server")
            {
                Expect.That(answer is not null, id + ": a response without a request");
                ExpectResponse(step.GetProperty("httpResponse"), answer!.Value);
            }
            else
            {
                ApplyApp(host, step);
            }
        }
    }

    private static JsonDocument ReadScenarios() =>
        JsonDocument.Parse(
            File.ReadAllBytes(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "rest.json")
            )
        );

    private static JsonElement.ArrayEnumerator Steps(JsonDocument document, string id) =>
        document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(scenario => scenario.GetProperty("id").GetString() == id)
            .GetProperty("steps")
            .EnumerateArray();

    private static void ApplyApp(RestApp host, JsonElement step)
    {
        var operation = step.GetProperty("operation").GetString()!;
        var action = step.GetProperty("do").GetString();
        if (action == "expect-not-called")
        {
            var calls = host.Tracking.Calls[operation];
            Expect.That(calls == 0, operation + " calls: " + calls);
            return;
        }

        Expect.That(action == "return", "unknown app step: " + action);
        Expect.That(host.Tracking.Returns.ContainsKey(operation), "not mapped: " + operation);
        var value = step.GetProperty("value");
        host.Tracking.Returns[operation] =
            value.ValueKind == JsonValueKind.String
                ? Wires.JsonString(value.GetString()!)
                : Encoding.UTF8.GetBytes(value.GetRawText());
    }

    // Sent on the server's request, so the method's casing and the raw target arrive as written.
    private static async Task<RestAnswer> SendAsync(RestApp host, JsonElement http)
    {
        var target = http.GetProperty("target").GetString()!;
        var context = await host
            .Server.SendAsync(ctx =>
            {
                ctx.Request.Method = http.GetProperty("method").GetString()!;
                // As Kestrel does, the path is decoded except for an encoded slash.
                ctx.Request.Path = string.Join(
                    "%2F",
                    target.Split("%2F").Select(Uri.UnescapeDataString)
                );
                ctx.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
                if (http.TryGetProperty("principal", out var principal))
                {
                    ctx.Request.Headers.Authorization =
                        "Bearer " + RestHttp.Token(principal.GetString()!);
                }

                if (http.TryGetProperty("headers", out var headers))
                {
                    foreach (var header in headers.EnumerateObject())
                    {
                        ctx.Request.Headers[header.Name] =
                            header.Value.ValueKind == JsonValueKind.Array
                                ? new StringValues(
                                    header
                                        .Value.EnumerateArray()
                                        .Select(static item => item.GetString())
                                        .ToArray()
                                )
                                : new StringValues(header.Value.GetString());
                    }
                }

                if (http.TryGetProperty("body", out var body))
                {
                    var bytes = Encoding.UTF8.GetBytes(body.GetProperty("value").GetRawText());
                    ctx.Request.Body = new MemoryStream(bytes);
                    ctx.Request.ContentLength = bytes.Length;
                }
            })
            .ConfigureAwait(false);
        using var memory = new MemoryStream();
        await context.Response.Body.CopyToAsync(memory).ConfigureAwait(false);
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in context.Response.Headers)
        {
            collected[header.Key] = string.Join(", ", header.Value.ToArray());
        }

        return new RestAnswer(context.Response.StatusCode, collected, memory.ToArray());
    }

    private static void ExpectResponse(JsonElement expected, RestAnswer answer)
    {
        var status = expected.GetProperty("status").GetInt32();
        Expect.That(answer.Status == status, "status " + answer.Status + ", expected " + status);
        if (expected.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                var actual = answer.Header(header.Name);
                Expect.That(actual == header.Value.GetString(), header.Name + ": " + actual);
            }
        }

        ExpectAbsentHeaders(expected, answer);
        if (!expected.TryGetProperty("body", out var body))
        {
            return;
        }

        if (body.TryGetProperty("value", out var value))
        {
            using var actual = JsonDocument.Parse(answer.Body);
            Expect.That(
                JsonElement.DeepEquals(value, actual.RootElement),
                "body: " + Encoding.UTF8.GetString(answer.Body)
            );
            return;
        }

        var wanted = body.GetProperty("problem");
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Status == wanted.GetProperty("status").GetInt32(), "problem status");
        Expect.That(problem.Title == wanted.GetProperty("title").GetString(), problem.Title);
        if (wanted.TryGetProperty("detail", out var detail))
        {
            Expect.That(problem.Detail == detail.GetString(), problem.Detail ?? "null");
        }
    }

    private static async Task ExpectProblem(
        RestApp host,
        string method,
        string target,
        string? principal,
        int status,
        string title,
        string? detail = null,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null
    )
    {
        var answer = await RestHttp
            .SendAsync(host.Client, method, target, principal, headers, body)
            .ConfigureAwait(false);
        Expect.That(answer.Status == status, target + " status " + answer.Status);
        Expect.That(
            answer.Header("Content-Type") == "application/problem+json",
            answer.Header("Content-Type")
        );
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == title, problem.Title);
        if (detail is not null)
        {
            Expect.That(problem.Detail == detail, problem.Detail ?? "null");
        }
    }

    // The answers are those to the requests of the rest.json scenario, one per httpResponse step.
    private static void ExpectScenarioAbsentHeaders(string id, params RestAnswer[] answers)
    {
        using var document = ReadScenarios();
        var expected = Steps(document, id)
            .Where(static step => step.TryGetProperty("httpResponse", out _))
            .Select(static step => step.GetProperty("httpResponse"))
            .ToArray();
        Expect.That(expected.Length == answers.Length, id + " responses: " + expected.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            ExpectAbsentHeaders(expected[i], answers[i]);
        }
    }

    // A response must carry none of the headers its step names in absentHeaders, in any case.
    private static void ExpectAbsentHeaders(JsonElement expected, RestAnswer answer)
    {
        if (!expected.TryGetProperty("absentHeaders", out var names))
        {
            return;
        }

        foreach (var name in names.EnumerateArray())
        {
            var header = name.GetString()!;
            Expect.That(answer.Header(header) is null, header + ": " + answer.Header(header));
        }
    }

    [Test]
    public async Task RestAnonymousHub_RestJson()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var ok = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/lounge/hello",
                principal: null,
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(ok.Status == 200, "hello status " + ok.Status);
        Expect.That(BytesEqual.Of(ok.Body, Wires.JsonString("hello")), "hello body");

        var denied = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/lounge/members",
                principal: null,
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(denied.Status == 401, "members status " + denied.Status);
        Expect.That(
            denied.Header("WWW-Authenticate") == "Bearer",
            "WWW-Authenticate: " + denied.Header("WWW-Authenticate")
        );
    }

    [Test]
    public async Task RestAnonymousHubServerStream_RestJson()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/lounge/feed",
                principal: null,
                new Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                    ["accept"] = "application/vnd.opentransport.json-frames",
                },
                Encoding.UTF8.GetBytes("{}")
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "feed status " + answer.Status);
        var frames = ReadFrames(answer.Body);
        Expect.That(
            frames.Count == 2
                && frames[0].Type == FrameType.Message
                && frames[1].Type == FrameType.End,
            "frames: " + frames.Count
        );
    }

    [Test]
    public async Task RestAnonymousHubRefusedToken_RestJson()
    {
        await using var host = await RestApp.StartAsync().ConfigureAwait(false);
        var denied = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/lounge/hello",
                principal: "refused",
                new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(denied.Status == 401, "refused token status " + denied.Status);
        Expect.That(
            denied.Header("WWW-Authenticate") == "Bearer",
            "WWW-Authenticate: " + denied.Header("WWW-Authenticate")
        );
    }

    private static List<SessionFrame> ReadFrames(byte[] body)
    {
        var frames = new List<SessionFrame>();
        var remaining = body.AsSpan();
        while (remaining.Length > 0)
        {
            var reason = FrameCodec.TryRead(
                remaining,
                SessionTransportKind.WebSocket,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(reason == FrameReason.None && frame is not null, reason.ToString());
            frames.Add(frame!);
            remaining = remaining[consumed..];
        }

        return frames;
    }
}
