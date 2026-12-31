// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session.AspNetCore;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// The REST origin decision through the one CORS registration (OT-SES-012, OT-SES-832): the static ASP.NET policy,
/// the configured list, and the refusals that must carry no Access-Control-* header.
/// </summary>
internal sealed class RestCorsOriginTests
{
    private const string AllowedOrigin = "https://app.example";
    private const string RefusedOrigin = "https://evil.example";
    private const string Path = "/v1/public/welcome";

    [Test]
    public async Task StaticPolicyEchoesTheAllowedOriginOnAnActualRequest()
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(AllowedOrigin)))
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
        Expect.That(
            Header(response, "Access-Control-Allow-Origin") == AllowedOrigin,
            "the exact origin must be echoed"
        );
    }

    [Test]
    public async Task StaticPolicyRefusesAnOtherOriginWithoutCorsHeaders()
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(AllowedOrigin)))
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", RefusedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"status {(int)response.StatusCode}"
        );
        Expect.That(
            Header(response, "Access-Control-Allow-Origin") is null,
            "a refusal carries no CORS header"
        );
    }

    // Design section 5 over real CORS: a listed origin is answered 200 with the exact origin echoed; anything else is 403.
    // The empty-Origin row is not here: the in-memory client sends no header for an empty value, so the server sees no
    // Origin. The empty case over a real socket is the WebSocket table (Kestrel), and at the source it is OriginSectionFiveTests.
    [Test]
    [Arguments(null, 200)]
    [Arguments("null", 403)]
    [Arguments("https://APP.example", 403)]
    [Arguments("https://app.example:443", 403)]
    [Arguments("capacitor://localhost", 403)]
    [Arguments("https://app.example", 200)]
    public async Task Section5Table_OverTheOneListOnRest(string? origin, int expected)
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(AllowedOrigin)))
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);
        Expect.That(
            (int)response.StatusCode == expected,
            $"origin '{origin ?? "(none)"}': expected {expected}, got {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task SeveralOriginHeadersAreRefusedOnRest()
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(AllowedOrigin)))
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"status {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task ThrowingPolicyIsRefusedWith403OnRest()
    {
        await using var host = await StartAsync(services =>
                services.AddSingleton<ICorsPolicyProvider>(new ThrowingPolicyProvider())
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"status {(int)response.StatusCode}"
        );
    }

    private sealed class ThrowingPolicyProvider : ICorsPolicyProvider
    {
        public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) =>
            throw new InvalidOperationException("policy-boom");
    }

    [Test]
    public async Task AllowAnyOriginEchoesTheCallersOriginAndNeverSendsStar()
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin()))
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
        Expect.That(
            Header(response, "Access-Control-Allow-Origin") == AllowedOrigin,
            "the caller's origin is echoed, never *"
        );
    }

    [Test]
    public async Task RequestWithNoOriginIsNotRefused()
    {
        await using var host = await StartAsync(services =>
                services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(AllowedOrigin)))
            )
            .ConfigureAwait(false);
        using var response = await host
            .Client.GetAsync(new Uri(Path, UriKind.Relative))
            .ConfigureAwait(false);

        Expect.That(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
    }

    [Test]
    public async Task ConfiguredListAllowsItsOriginAndRefusesAnOther()
    {
        await using var host = await StartAsync(services =>
                services.AddOpenTransportCors(
                    (_, policy, _) =>
                    {
                        policy.WithOrigins(AllowedOrigin);
                        return ValueTask.CompletedTask;
                    }
                )
            )
            .ConfigureAwait(false);

        using (var allowed = new HttpRequestMessage(HttpMethod.Options, Path))
        {
            allowed.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
            allowed.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using var response = await host.Client.SendAsync(allowed).ConfigureAwait(false);
            Expect.That(
                response.StatusCode == HttpStatusCode.NoContent,
                $"allowed preflight {(int)response.StatusCode}"
            );
        }

        using (var refused = new HttpRequestMessage(HttpMethod.Options, Path))
        {
            refused.Headers.TryAddWithoutValidation("Origin", RefusedOrigin);
            refused.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            using var response = await host.Client.SendAsync(refused).ConfigureAwait(false);
            Expect.That(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"refused preflight {(int)response.StatusCode}"
            );
        }
    }

    [Test]
    public async Task ConfigureFunctionResolvesAScopedServiceAndItsScopeIsDisposed()
    {
        using var probe = new ScopeProbe();
        await using var host = await StartAsync(services =>
            {
                services.AddScoped(_ => probe);
                services.AddOpenTransportCors(
                    (sp, policy, _) =>
                    {
                        sp.GetRequiredService<ScopeProbe>().Used = true;
                        policy.WithOrigins(AllowedOrigin);
                        return ValueTask.CompletedTask;
                    }
                );
            })
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
        Expect.That(probe.Used, "the configure function must resolve the scoped service");
        Expect.That(probe.Disposed, "the scope of the configure function must be disposed");
    }

    [Test]
    public async Task WithoutAnyCorsConfigurationABrowserOriginIsRefused()
    {
        await using var host = await StartAsync(_ => { }).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"status {(int)response.StatusCode}"
        );
    }

    // S5: a cancellation that is not the client's (an HttpClient timeout inside the policy) refuses the request with 403.
    [Test]
    public async Task ACancellationThatIsNotTheClientsIsRefusedWith403()
    {
        await using var host = await StartAsync(services =>
                services.AddSingleton<ICorsPolicyProvider>(new TimingOutProvider())
            )
            .ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var response = await host.Client.SendAsync(request).ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"status {(int)response.StatusCode}"
        );
    }

    // S4 & B2: under AllowAnyOrigin(), REST must still refuse '*', internal whitespace, control characters,
    // schemeless http:/https:, and non-http origins like 'null', 'http//evil.com', 'foo,bar', 'localhost:3000', 'ftp://example.com'.
    [Test]
    [Arguments("*")]
    [Arguments("http:evil.com")]
    [Arguments("https:evil.com")]
    [Arguments("https://evil .com")]
    [Arguments("https://evil\x01.com")]
    [Arguments("null")]
    [Arguments("http//evil.com")]
    [Arguments("foo,bar")]
    [Arguments("localhost:3000")]
    [Arguments("ftp://example.com")]
    public async Task AllowAnyOriginStillRefusesMalformedOriginsOnRest(string badOrigin)
    {
        await using var host = await StartAsync(services =>
        {
            services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin()));
            services.AddOpenTransportCors();
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/public/welcome");
        request.Headers.TryAddWithoutValidation("Origin", badOrigin);
        using var response = await host.Client.SendAsync(request);

        Expect.That(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"origin '{badOrigin}' must be refused with 403, got {(int)response.StatusCode}"
        );
        Expect.That(
            Header(response, "Access-Control-Allow-Origin") is null,
            $"origin '{badOrigin}' must not receive Access-Control-Allow-Origin"
        );
    }

    // Ruling 2: plain http own-origin is trusted ONLY for localhost (any case, any port) when AllowedHosts is unset or "*".
    [Test]
    [Arguments("localhost", "http://localhost:8080", 8080, true)]
    [Arguments("LOCALHOST", "http://localhost:5000", 5000, true)]
    [Arguments("app.example", "http://app.example:8080", 8080, false)]
    [Arguments("127.0.0.1", "http://127.0.0.1:8080", 8080, false)]
    public async Task PlainHttpOwnOriginTrustsOnlyLocalhostByDefault(
        string hostName,
        string origin,
        int port,
        bool expectedAllowed
    )
    {
        await using var host = await StartAsync(services =>
        {
            services.AddCors();
            services.AddOpenTransportCors();
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/public/welcome");
        request.Headers.Host = $"{hostName}:{port}";
        request.Headers.TryAddWithoutValidation("Origin", origin);
        using var response = await host.Client.SendAsync(request);

        var expectedStatus = expectedAllowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        Expect.That(
            response.StatusCode == expectedStatus,
            $"http host '{hostName}:{port}' expected {(int)expectedStatus}, got {(int)response.StatusCode}"
        );
    }

    // Ruling 1: two REST services in one host can bind independent named CORS policies.
    [Test]
    public async Task TwoRestServicesUseTheirOwnNamedCorsPolicies()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenTransportCors(
            "svc-a",
            (_, p, _) =>
            {
                p.WithOrigins("https://a.example");
                return ValueTask.CompletedTask;
            }
        );
        builder.Services.AddOpenTransportCors(
            "svc-b",
            (_, p, _) =>
            {
                p.WithOrigins("https://b.example");
                return ValueTask.CompletedTask;
            }
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.UseCors();
        await using var hostA = RestHost.Start(
            new RestHostOptions(new RestValidator()) { CorsPolicyName = "svc-a" }
        );
        await using var hostB = RestHost.Start(
            new RestHostOptions(new RestValidator()) { CorsPolicyName = "svc-b" }
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/a/hello",
                new OperationDescriptor(
                    "v1/a/hello",
                    CallShape.Unary,
                    parameters: [],
                    roles: null,
                    problems: []
                ),
                (inv, _) =>
                {
                    inv.CompleteUnary(System.Text.Encoding.UTF8.GetBytes("{}"));
                    return ValueTask.CompletedTask;
                }
            ),
            hostA
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/b/hello",
                new OperationDescriptor(
                    "v1/b/hello",
                    CallShape.Unary,
                    parameters: [],
                    roles: null,
                    problems: []
                ),
                (inv, _) =>
                {
                    inv.CompleteUnary(System.Text.Encoding.UTF8.GetBytes("{}"));
                    return ValueTask.CompletedTask;
                }
            ),
            hostB
        );
        await app.StartAsync();
        await using (app)
        {
            using var client = app.GetTestClient();
            using var aOk = new HttpRequestMessage(HttpMethod.Get, "/v1/a/hello");
            aOk.Headers.TryAddWithoutValidation("Origin", "https://a.example");
            using var aOkRes = await client.SendAsync(aOk);
            Expect.That(aOkRes.StatusCode == HttpStatusCode.OK, "svc-a allows https://a.example");

            using var aDeny = new HttpRequestMessage(HttpMethod.Get, "/v1/a/hello");
            aDeny.Headers.TryAddWithoutValidation("Origin", "https://b.example");
            using var aDenyRes = await client.SendAsync(aDeny);
            Expect.That(
                aDenyRes.StatusCode == HttpStatusCode.Forbidden,
                "svc-a refuses https://b.example"
            );

            using var bOk = new HttpRequestMessage(HttpMethod.Get, "/v1/b/hello");
            bOk.Headers.TryAddWithoutValidation("Origin", "https://b.example");
            using var bOkRes = await client.SendAsync(bOk);
            Expect.That(bOkRes.StatusCode == HttpStatusCode.OK, "svc-b allows https://b.example");
        }
    }

    // S5: wildcard subdomain policy echoes the caller's validated origin on REST.
    [Test]
    public async Task WildcardSubdomainEchoesValidatedOriginOnRest()
    {
        await using var host = await StartAsync(services =>
        {
            services.AddCors(o =>
                o.AddDefaultPolicy(p =>
                    p.WithOrigins("https://*.example.com")
                        .SetIsOriginAllowedToAllowWildcardSubdomains()
                )
            );
            services.AddOpenTransportCors();
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/public/welcome");
        request.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
        using var response = await host.Client.SendAsync(request);

        Expect.That(response.StatusCode == HttpStatusCode.OK, "wildcard subdomain allowed");
        Expect.That(
            Header(response, "Access-Control-Allow-Origin") == "https://app.example.com",
            "must echo caller's validated origin"
        );
    }

    // B3: MapOpenTransportRest with a bound service CORS policy isolates REST routes when RestHostOptions.CorsPolicyName
    // is null, and throws InvalidOperationException when RestHostOptions.CorsPolicyName conflicts with the bound name.
    [Test]
    public async Task BoundCorsPolicyIsolatesRestRoutesAndRefusesMismatch()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(o =>
        {
            o.AddDefaultPolicy(p => p.WithOrigins("https://public.example"));
            o.AddPolicy("billing", p => p.WithOrigins("https://billing.example"));
        });
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.UseCors();
        await using var hostWithoutExplicit = RestHost.Start(
            new RestHostOptions(new RestValidator())
        );
        await using var hostWithMismatch = RestHost.Start(
            new RestHostOptions(new RestValidator()) { CorsPolicyName = "other" }
        );
        var op = new RestOperation(
            "GET",
            "v1/billing/hello",
            new OperationDescriptor(
                "v1/billing/hello",
                CallShape.Unary,
                parameters: [],
                roles: null,
                problems: []
            ),
            (inv, _) =>
            {
                inv.CompleteUnary(System.Text.Encoding.UTF8.GetBytes("{}"));
                return ValueTask.CompletedTask;
            }
        );

        var mismatchThrew = false;
        try
        {
            app.MapOpenTransportRest(op, hostWithMismatch, "billing");
        }
        catch (InvalidOperationException)
        {
            mismatchThrew = true;
        }

        Expect.That(mismatchThrew, "conflicting RestHostOptions.CorsPolicyName must throw");

        app.MapOpenTransportRest(op, hostWithoutExplicit, "billing");
        await app.StartAsync();
        await using (app)
        {
            using var client = app.GetTestClient();
            using var okReq = new HttpRequestMessage(HttpMethod.Get, "/v1/billing/hello");
            okReq.Headers.TryAddWithoutValidation("Origin", "https://billing.example");
            using var okRes = await client.SendAsync(okReq);
            Expect.That(
                okRes.StatusCode == HttpStatusCode.OK,
                "bound policy allows billing origin"
            );

            using var denyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/billing/hello");
            denyReq.Headers.TryAddWithoutValidation("Origin", "https://public.example");
            using var denyRes = await client.SendAsync(denyReq);
            Expect.That(
                denyRes.StatusCode == HttpStatusCode.Forbidden,
                "bound policy must not fall back to default policy"
            );
        }
    }

    // S2: blank RestHostOptions.CorsPolicyName is rejected.
    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public void RestHostOptionsRejectsBlankCorsPolicyName(string blank)
    {
        var threw = false;
        try
        {
            _ = new RestHostOptions(new RestValidator()) { CorsPolicyName = blank };
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            $"blank RestHostOptions.CorsPolicyName '{blank}' must throw ArgumentException"
        );
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.SingleOrDefault() : null;

    private static async Task<OriginHost> StartAsync(Action<IServiceCollection> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        configure(builder.Services);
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
        await app.StartAsync().ConfigureAwait(false);
        return new OriginHost(app, restHost, app.GetTestClient());
    }

    private sealed class TimingOutProvider : ICorsPolicyProvider
    {
        public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) =>
            throw new OperationCanceledException("the HttpClient of the policy timed out");
    }

    private sealed class ScopeProbe : IDisposable
    {
        public bool Used { get; set; }

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class OriginHost(WebApplication app, RestHost restHost, HttpClient client)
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
