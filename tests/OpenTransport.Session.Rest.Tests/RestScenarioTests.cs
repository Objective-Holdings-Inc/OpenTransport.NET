using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestScenarioTests
{
    [Test]
    public async Task RestUnaryGet()
    {
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
        await ExpectProblem(host, "GET", "/v1/items/nothing", "member", 404, "unknown-operation")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RestQueryRefused()
    {
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
    }

    [Test]
    public async Task RestCorsOnActualRequest()
    {
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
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

    private static async Task ExpectProblem(
        RestHost host,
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
