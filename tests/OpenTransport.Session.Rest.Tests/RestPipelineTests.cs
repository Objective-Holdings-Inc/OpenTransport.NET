using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestPipelineTests
{
    [Test]
    public async Task HubIsScopedPerRequest()
    {
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
        var first = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/scope", "member")
            .ConfigureAwait(false);
        var second = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/scope", "member")
            .ConfigureAwait(false);
        Expect.That(first.Status == 200, "first " + first.Status);
        Expect.That(second.Status == 200, "second " + second.Status);
        Expect.That(host.Tracking.ScopeInstances == 2, "two hubs");
        Expect.That(host.Tracking.LastScopeHits == 1, "hits reset");
        Expect.That(!BytesEqual.Of(first.Body, second.Body), "different scoped instances");
    }

    [Test]
    public async Task DrainingIs503Unavailable()
    {
        await using var host = await RestHost
            .StartAsync(draining: () => true)
            .ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId.ToString("D"), "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 503, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unavailable", problem.Title);
        Expect.That(host.Tracking.Gets == 0, "handler reached");
    }

    [Test]
    public async Task FallbackIsOptInSoHealthzLives()
    {
        await using var host = await RestHost.StartAsync(fallback: false).ConfigureAwait(false);
        var health = await RestHttp.SendAsync(host.Client, "GET", "/healthz").ConfigureAwait(false);
        Expect.That(health.Status == 200, "healthz " + health.Status);
        var unknown = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/nothing", "member")
            .ConfigureAwait(false);
        Expect.That(unknown.Status == 404, "host 404 without OT fallback " + unknown.Status);
        Expect.That(
            unknown.Header("Content-Type") != "application/problem+json",
            unknown.Header("Content-Type")
        );
    }

    [Test]
    public async Task AllowAnonymousBeatsAFallbackAuthorizationPolicy()
    {
        await using var host = await RestHost
            .StartAsync(configure: services =>
            {
                services.AddAuthorization(options =>
                {
                    options.FallbackPolicy = new AuthorizationPolicyBuilder()
                        .RequireAuthenticatedUser()
                        .Build();
                });
            })
            .ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/public/welcome",
                headers: new Dictionary<string, string> { ["accept"] = "application/json" }
            )
            .ConfigureAwait(false);
        Expect.That(answer.Status == 200, "status " + answer.Status);
    }

    [Test]
    public async Task PathCaseIsJudgedOnTheRawTarget()
    {
        await using var host = await RestHost.StartAsync().ConfigureAwait(false);
        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/V1/items/get/" + Wires.ItemId.ToString("D"), "member")
            .ConfigureAwait(false);
        Expect.That(answer.Status == 404, "case mismatch " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unknown-operation", problem.Title);
    }
}
