// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// The design's proof step: with <c>app.UseCors()</c> in the pipeline, ASP.NET's CORS middleware must step aside for
/// OpenTransport REST routes, so every preflight is answered by OpenTransport (OT-SES-832, OT-SES-800 and OT-SES-811).
/// Without the step-aside a refused origin gets 204 from the middleware instead of 403.
/// </summary>
internal sealed class UseCorsStepAsideTests
{
    private const string AllowedOrigin = "https://app.example";
    private const string RefusedOrigin = "https://evil.example";
    private const string Path = "/v1/public/welcome";

    [Test]
    public async Task WithUseCors_AllowedPreflightIsAnsweredOnceByOpenTransport()
    {
        await using var host = await StartAsync().ConfigureAwait(false);
        using var preflight = CreatePreflight("GET", Path, AllowedOrigin);
        using var response = await host.Client.SendAsync(preflight).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.NoContent,
            $"allowed preflight status {(int)response.StatusCode}"
        );
        Expect.That(
            AccessControlAllowOriginCount(response) == 1,
            "exactly one Access-Control-Allow-Origin header must be sent"
        );
        Expect.That(
            SingleHeader(response, "Access-Control-Allow-Origin") == AllowedOrigin,
            "the allowed preflight must echo the exact origin"
        );
    }

    [Test]
    public async Task WithUseCors_RefusedPreflightIsForbiddenNotAnsweredByTheMiddleware()
    {
        await using var host = await StartAsync().ConfigureAwait(false);
        using var preflight = CreatePreflight("GET", Path, RefusedOrigin);
        using var response = await host.Client.SendAsync(preflight).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"a refused preflight must be 403 from OpenTransport, got {(int)response.StatusCode}"
        );
        Expect.That(
            AccessControlAllowOriginCount(response) == 0,
            "a refused preflight must carry no Access-Control-Allow-Origin header"
        );
    }

    [Test]
    public async Task WithUseCors_UnknownPathAndWrongMethodAreStillOpenTransportAnswers()
    {
        await using var host = await StartAsync().ConfigureAwait(false);

        using (var unknown = CreatePreflight("GET", "/v1/unknown", AllowedOrigin))
        using (var response = await host.Client.SendAsync(unknown).ConfigureAwait(false))
        {
            Expect.That(
                response.StatusCode == HttpStatusCode.NotFound,
                $"an unknown path must be 404 from OpenTransport, got {(int)response.StatusCode}"
            );
        }

        using (var wrongMethod = CreatePreflight("PUT", Path, AllowedOrigin))
        using (var response = await host.Client.SendAsync(wrongMethod).ConfigureAwait(false))
        {
            Expect.That(
                response.StatusCode == HttpStatusCode.MethodNotAllowed,
                $"a method the route does not offer must be 405 from OpenTransport, got {(int)response.StatusCode}"
            );
        }
    }

    [Test]
    public async Task WithUseCors_ActualRequestWithRefusedOriginIsForbiddenWithOneSetOfHeaders()
    {
        await using var host = await StartAsync().ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", RefusedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"a refused actual request must be 403, got {(int)response.StatusCode}"
        );
        Expect.That(
            AccessControlAllowOriginCount(response) == 0,
            "a refused actual request must carry no Access-Control-Allow-Origin header"
        );
    }

    private static HttpRequestMessage CreatePreflight(string method, string path, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", method);
        return request;
    }

    private static int AccessControlAllowOriginCount(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
            ? values.Count()
            : 0;

    private static string? SingleHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.SingleOrDefault() : null;

    private static async Task<StepAsideHost> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins(AllowedOrigin))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.UseCors();
        var restHost = RestHost.Start(new RestHostOptions(new RestValidator()));
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/public/welcome",
                new OperationDescriptor(
                    "v1/public/welcome",
                    CallShape.Unary,
                    parameters: [],
                    roles: null,
                    problems: []
                ),
                (invocation, _) =>
                {
                    invocation.CompleteUnary(System.Text.Encoding.UTF8.GetBytes("{}"));
                    return ValueTask.CompletedTask;
                }
            ),
            restHost
        );
        // The 404 for an unknown path is OpenTransport's when the opt-in fallback is mapped (its endpoint carries the marker).
        app.MapOpenTransportRestFallback();
        await app.StartAsync().ConfigureAwait(false);
        return new StepAsideHost(app, restHost, app.GetTestClient());
    }

    // S4: a preflight that matches no OpenTransport endpoint is the middleware's to answer, so a Map branch keeps its 204.
    [Test]
    public async Task WithUseCors_AMapBranchPreflightIsAnsweredByTheMiddlewareNotTheBranch()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins(AllowedOrigin))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.UseCors();
        app.Map(
            "/branch",
            branch =>
                branch.Run(context =>
                {
                    context.Response.StatusCode = 418;
                    return Task.CompletedTask;
                })
        );
        await using (app)
        {
            await app.StartAsync().ConfigureAwait(false);
            using var client = app.GetTestClient();
            using var preflight = CreatePreflight("GET", "/branch/x", AllowedOrigin);
            using var response = await client.SendAsync(preflight).ConfigureAwait(false);

            Expect.That(
                response.StatusCode == HttpStatusCode.NoContent,
                $"the middleware must answer the allowed preflight, got {(int)response.StatusCode}"
            );
        }
    }

    // S4: UseCors() before an explicit UseRouting() still answers an ordinary route's allowed preflight with 204.
    [Test]
    public async Task WithUseCorsBeforeUseRouting_AnOrdinaryRoutesPreflightIsAnsweredByTheMiddleware()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins(AllowedOrigin))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.UseCors();
        app.UseRouting();
        app.MapGet("/plain", () => "ok");
        await using (app)
        {
            await app.StartAsync().ConfigureAwait(false);
            using var client = app.GetTestClient();
            using var preflight = CreatePreflight("GET", "/plain", AllowedOrigin);
            using var response = await client.SendAsync(preflight).ConfigureAwait(false);

            Expect.That(
                response.StatusCode == HttpStatusCode.NoContent,
                $"the middleware must answer the allowed preflight, got {(int)response.StatusCode}"
            );
        }
    }

    private sealed class StepAsideHost(WebApplication app, RestHost restHost, HttpClient client)
        : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await restHost.DisposeAsync().ConfigureAwait(false);
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
