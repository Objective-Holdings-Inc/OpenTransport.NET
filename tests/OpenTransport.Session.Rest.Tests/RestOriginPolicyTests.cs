using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestOriginPolicyTests
{
    [Test]
    public void RestHostOptions_RefusesBothAllowedOriginsAndOriginPolicy()
    {
        var validator = new RestValidator();
        var policy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]);
        Expect.Throws<ArgumentException>(() =>
            _ = new RestHostOptions(["https://app.example"], validator) { OriginPolicy = policy }
        );
    }

    [Test]
    public async Task WildcardOriginPolicy_EchoesExactOriginAndRefusesLookAlikes()
    {
        var options = new RestHostOptions([], new RestValidator())
        {
            OriginPolicy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]),
        };
        await using var host = await StartHostAsync(options).ConfigureAwait(false);

        const string allowedOrigin = "https://tenant.example.com";
        var ok = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/ping",
                principal: "member",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = allowedOrigin,
                    ["Accept"] = "application/json",
                }
            )
            .ConfigureAwait(false);
        Expect.That(ok.Status == 200, $"allowed get status {ok.Status}");
        Expect.That(
            ok.Header("Access-Control-Allow-Origin") == allowedOrigin,
            $"ACAO was '{ok.Header("Access-Control-Allow-Origin")}'"
        );
        Expect.That(
            ok.Header("Access-Control-Allow-Origin") != "*",
            "ACAO must never be '*'"
        );
        Expect.That(ok.Header("Vary") == "Origin", $"Vary was '{ok.Header("Vary")}'");

        var preflightOk = await RestHttp
            .SendAsync(
                host.Client,
                "OPTIONS",
                "/v1/ping",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = allowedOrigin,
                    ["Access-Control-Request-Method"] = "GET",
                }
            )
            .ConfigureAwait(false);
        Expect.That(preflightOk.Status == 204, $"preflight ok {preflightOk.Status}");
        Expect.That(
            preflightOk.Header("Access-Control-Allow-Origin") == allowedOrigin,
            $"preflight ACAO was '{preflightOk.Header("Access-Control-Allow-Origin")}'"
        );
        Expect.That(preflightOk.Header("Vary") == "Origin", "preflight Vary");

        string[] refused =
        [
            "https://example.com",
            "https://evil-example.com",
            "https://example.com.evil.com",
            "http://tenant.example.com",
            "https://tenant.example.com:8443",
            "null",
        ];
        foreach (var badOrigin in refused)
        {
            var denied = await RestHttp
                .SendAsync(
                    host.Client,
                    "GET",
                    "/v1/ping",
                    principal: "member",
                    headers: new Dictionary<string, string>
                    {
                        ["Origin"] = badOrigin,
                        ["Accept"] = "application/json",
                    }
                )
                .ConfigureAwait(false);
            Expect.That(denied.Status == 403, $"get '{badOrigin}' status {denied.Status}");
            Expect.That(
                denied.Header("Access-Control-Allow-Origin") is null,
                $"get '{badOrigin}' must not emit ACAO"
            );

            var preflightDenied = await RestHttp
                .SendAsync(
                    host.Client,
                    "OPTIONS",
                    "/v1/ping",
                    headers: new Dictionary<string, string>
                    {
                        ["Origin"] = badOrigin,
                        ["Access-Control-Request-Method"] = "GET",
                    }
                )
                .ConfigureAwait(false);
            Expect.That(
                preflightDenied.Status == 403,
                $"preflight '{badOrigin}' status {preflightDenied.Status}"
            );
            Expect.That(
                preflightDenied.Header("Access-Control-Allow-Origin") is null,
                $"preflight '{badOrigin}' must not emit ACAO"
            );
        }

        // Duplicate Origin headers are refused with 403 and no ACAO.
        var duplicateContext = await host
            .Server.SendAsync(ctx =>
            {
                ctx.Request.Method = "GET";
                ctx.Request.Path = "/v1/ping";
                ctx.Request.Headers.Accept = "application/json";
                ctx.Request.Headers.Authorization = "Bearer member";
                ctx.Request.Headers.Origin = new StringValues([
                    "https://a.example.com",
                    "https://b.example.com",
                ]);
            })
            .ConfigureAwait(false);
        Expect.That(duplicateContext.Response.StatusCode == 403, "duplicate origin 403");
        Expect.That(
            duplicateContext.Response.Headers.AccessControlAllowOrigin.Count == 0,
            "duplicate origin must not emit ACAO"
        );
    }

    [Test]
    public async Task DevelopmentOriginPolicy_EchoesExactLocalhostOriginAndRefusesNull()
    {
        var options = new RestHostOptions([], new RestValidator())
        {
            OriginPolicy = AllowedOriginPolicy.AllowAnyHttpOriginForDevelopment(),
        };
        await using var host = await StartHostAsync(options).ConfigureAwait(false);

        const string devOrigin = "http://localhost:51423";
        var ok = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/ping",
                principal: "member",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = devOrigin,
                    ["Accept"] = "application/json",
                }
            )
            .ConfigureAwait(false);
        Expect.That(ok.Status == 200, $"dev get {ok.Status}");
        Expect.That(ok.Header("Access-Control-Allow-Origin") == devOrigin, "dev exact ACAO");

        var nullOrigin = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/ping",
                principal: "member",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = "null",
                    ["Accept"] = "application/json",
                }
            )
            .ConfigureAwait(false);
        Expect.That(nullOrigin.Status == 403, $"dev null {nullOrigin.Status}");
    }

    [Test]
    public async Task ThrowingPredicate_FailsClosedWith403AndVaryOrigin()
    {
        var options = new RestHostOptions([], new RestValidator())
        {
            OriginPolicy = AllowedOriginPolicy.FromPredicate(_ =>
                throw new InvalidOperationException("predicate-boom")
            ),
        };
        await using var host = await StartHostAsync(options).ConfigureAwait(false);

        var denied = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/ping",
                principal: "member",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = "https://app.example.com",
                    ["Accept"] = "application/json",
                }
            )
            .ConfigureAwait(false);
        Expect.That(denied.Status == 403, $"throwing predicate get {denied.Status}");
        Expect.That(denied.Header("Vary") == "Origin", "throwing predicate Vary");

        var preflight = await RestHttp
            .SendAsync(
                host.Client,
                "OPTIONS",
                "/v1/ping",
                headers: new Dictionary<string, string>
                {
                    ["Origin"] = "https://app.example.com",
                    ["Access-Control-Request-Method"] = "GET",
                }
            )
            .ConfigureAwait(false);
        Expect.That(preflight.Status == 403, $"throwing predicate preflight {preflight.Status}");
        Expect.That(preflight.Header("Vary") == "Origin", "throwing preflight Vary");
    }

    private static async Task<HostFixture> StartHostAsync(RestHostOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/ping",
                new OperationDescriptor("v1/ping", CallShape.Unary, [], ["member"], problems: []),
                static (invocation, _) =>
                {
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                    return ValueTask.CompletedTask;
                }
            ),
            options
        );
        await app.StartAsync().ConfigureAwait(false);
        return new HostFixture(app, app.GetTestClient(), app.GetTestServer());
    }

    private sealed class HostFixture(WebApplication app, HttpClient client, TestServer server)
        : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        internal TestServer Server { get; } = server;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
