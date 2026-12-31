// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

/// <summary>The registration rules of <c>AddOpenTransportCors</c> (design section 2).</summary>
internal sealed class CorsRegistrationTests
{
    [Test]
    public void TwoConfigureFunctionsAreRefused()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors(NoOrigins);
        var threw = false;
        try
        {
            services.AddOpenTransportCors(NoOrigins);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "a second configure function must be refused");
    }

    [Test]
    public void PlainRegistrationAfterAConfiguredOneIsAccepted()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors(NoOrigins);
        _ = services.AddOpenTransportCors();
        Expect.That(
            services.Count(d => d.ServiceType == typeof(IOpenTransportOriginPolicy)) == 1,
            "one origin policy registration"
        );
    }

    [Test]
    public async Task ConfiguredListAndStaticDefaultPolicyAreAStartupError()
    {
        var services = new ServiceCollection();
        services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins("https://static.example")));
        services.AddOpenTransportCors(NoOrigins);
        var check = services
            .BuildServiceProvider()
            .GetServices<IHostedService>()
            .OfType<OpenTransportCorsStartupCheck>()
            .Single();

        var threw = false;
        try
        {
            await check.StartAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            "the database list and a static default policy must not both be configured"
        );
    }

    // S6: an application provider registered by type is accepted, and its answers for other requests are its own.
    [Test]
    public async Task AnAppProviderRegisteredByTypeIsAcceptedAndAskedForOtherRequests()
    {
        var services = new ServiceCollection();
        services.AddTransient<ICorsPolicyProvider, AppProvider>();
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<ICorsPolicyProvider>();

        var policy = await provider.GetPolicyAsync(
            new DefaultHttpContext { RequestServices = scope.ServiceProvider },
            null
        );

        Expect.That(
            policy is not null && policy.Origins.Contains(AppOrigin),
            "the application's own provider must answer for a request that is not OpenTransport's"
        );
    }

    // S6: a scoped provider made by a factory sees the services of each request, not one captured at startup.
    [Test]
    public async Task AScopedAppProviderIsResolvedInEachRequestsScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopeMarker>();
        services.AddScoped<ICorsPolicyProvider>(sp => new ScopedAppProvider(
            sp.GetRequiredService<ScopeMarker>()
        ));
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();

        var first = await OriginForScopeAsync(root);
        var second = await OriginForScopeAsync(root);

        Expect.That(
            first is not null && second is not null && first != second,
            $"each request's scope must give its own provider: '{first}' and '{second}'"
        );
    }

    // S6: a provider registered after AddOpenTransportCors would be ignored for origin checks, so startup refuses it.
    [Test]
    public async Task AProviderRegisteredAfterOpenTransportCorsIsRefusedAtStartup()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors();
        services.AddSingleton<ICorsPolicyProvider, AppProvider>();
        var check = services
            .BuildServiceProvider()
            .GetServices<IHostedService>()
            .OfType<OpenTransportCorsStartupCheck>()
            .Single();

        var threw = false;
        try
        {
            await check.StartAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "a provider registered after AddOpenTransportCors must be refused");
    }

    // Ruling 1: named policies have independent caches and duplicate names are refused.
    [Test]
    public async Task NamedPoliciesKeepIndependentCachesAndRefuseDuplicates()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors(
            "svc-a",
            (_, policy, _) =>
            {
                policy.WithOrigins("https://a.example");
                return ValueTask.CompletedTask;
            }
        );
        services.AddOpenTransportCors(
            "svc-b",
            (_, policy, _) =>
            {
                policy.WithOrigins("https://b.example");
                return ValueTask.CompletedTask;
            }
        );

        var duplicateThrew = false;
        try
        {
            services.AddOpenTransportCors("svc-a", NoOrigins);
        }
        catch (InvalidOperationException)
        {
            duplicateThrew = true;
        }

        Expect.That(duplicateThrew, "duplicate named configurePolicy must be refused");

        await using var root = services.BuildServiceProvider();
        var policyA = root.GetOpenTransportOriginPolicy("svc-a")!;
        var policyB = root.GetOpenTransportOriginPolicy("svc-b")!;

        Expect.That(
            await policyA.IsAllowedAsync(
                new SessionConnectRequest(
                    SessionTransportKind.WebTransport,
                    "/a",
                    [],
                    "https://a.example",
                    false
                ),
                CancellationToken.None
            ),
            "svc-a allows https://a.example"
        );
        Expect.That(
            !await policyA.IsAllowedAsync(
                new SessionConnectRequest(
                    SessionTransportKind.WebTransport,
                    "/a",
                    [],
                    "https://b.example",
                    false
                ),
                CancellationToken.None
            ),
            "svc-a refuses https://b.example"
        );
        Expect.That(
            await policyB.IsAllowedAsync(
                new SessionConnectRequest(
                    SessionTransportKind.WebTransport,
                    "/b",
                    [],
                    "https://b.example",
                    false
                ),
                CancellationToken.None
            ),
            "svc-b allows https://b.example"
        );
    }

    // Ruling 1: configuring a named policy alongside a static AddCors policy of the same name fails at startup.
    [Test]
    public async Task ConfiguredNamedPolicyAndStaticNamedPolicyAreAStartupError()
    {
        var services = new ServiceCollection();
        services.AddCors(o => o.AddPolicy("svc-a", p => p.WithOrigins("https://static.example")));
        services.AddOpenTransportCors("svc-a", NoOrigins);
        await using var root = services.BuildServiceProvider();
        var check = root.GetServices<IHostedService>()
            .OfType<OpenTransportCorsStartupCheck>()
            .Single();

        var threw = false;
        try
        {
            await check.StartAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "configured named policy + static named policy must fail at startup");
    }

    // Ruling 1: unknown non-null corsPolicyName fails fast at startup without a custom ICorsPolicyProvider,
    // and succeeds when a custom ICorsPolicyProvider IS registered.
    [Test]
    public async Task UnknownBoundPolicyNameFailsWithoutCustomProviderAndPassesWithOne()
    {
        var withoutCustom = new ServiceCollection();
        withoutCustom.BindOpenTransportCorsPolicy("svc", "missing-policy");
        await using (var root = withoutCustom.BuildServiceProvider())
        {
            var check = root.GetServices<IHostedService>()
                .OfType<OpenTransportCorsStartupCheck>()
                .Single();
            var threw = false;
            try
            {
                await check.StartAsync(CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            Expect.That(
                threw,
                "unknown bound corsPolicyName must fail fast without a custom ICorsPolicyProvider"
            );
        }

        var withCustom = new ServiceCollection();
        withCustom.AddSingleton<ICorsPolicyProvider, AppProvider>();
        withCustom.BindOpenTransportCorsPolicy("svc", "dynamic-policy");
        await using (var root = withCustom.BuildServiceProvider())
        {
            var check = root.GetServices<IHostedService>()
                .OfType<OpenTransportCorsStartupCheck>()
                .Single();
            await check.StartAsync(CancellationToken.None);
        }
    }

    // Ruling 1: binding the same service to two different policy names is refused.
    [Test]
    public void BindingSameServiceToDifferentPolicyNamesIsRefused()
    {
        var services = new ServiceCollection();
        services.BindOpenTransportCorsPolicy("svc", "policy-a");
        var threw = false;
        try
        {
            services.BindOpenTransportCorsPolicy("svc", "policy-b");
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "rebinding one service to a different policy name must be refused");
    }

    // S1: a failed GetOpenTransportOriginPolicy(sp, "typo") must not poison subsequent valid lookups or startup checks.
    [Test]
    public async Task FailedGetOpenTransportOriginPolicyDoesNotPoisonSubsequentLookups()
    {
        var services = new ServiceCollection();
        services.AddCors(o => o.AddPolicy("valid", p => p.WithOrigins("https://valid.example")));
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();

        var threw = false;
        try
        {
            _ = root.GetOpenTransportOriginPolicy("typo");
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "typo lookup must throw InvalidOperationException");
        var valid = root.GetOpenTransportOriginPolicy("valid");
        Expect.That(valid is not null, "valid lookup must still succeed after a typo lookup");

        var check = root.GetServices<IHostedService>()
            .OfType<OpenTransportCorsStartupCheck>()
            .Single();
        await check.StartedAsync(CancellationToken.None);
    }

    // S2: whitespace/empty policyName must be rejected by GetOpenTransportOriginPolicy.
    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public async Task GetOpenTransportOriginPolicyRejectsBlankPolicyName(string blank)
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors();
        await using var root = services.BuildServiceProvider();

        var threw = false;
        try
        {
            _ = root.GetOpenTransportOriginPolicy(blank);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(threw, $"blank policyName '{blank}' must throw ArgumentException");
    }

    // S4: a named policy matching CorsOptions.DefaultPolicyName conflicts with AddOpenTransportCors(configurePolicy).
    [Test]
    public async Task NamedPolicyMatchingDefaultPolicyNameConflictsWithDefaultConfigurePolicy()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportCors(NoOrigins);
        services.AddOpenTransportCors("__DefaultCorsPolicy", NoOrigins);
        await using var root = services.BuildServiceProvider();
        var check = root.GetServices<IHostedService>()
            .OfType<OpenTransportCorsStartupCheck>()
            .Single();

        var threw = false;
        try
        {
            await check.StartAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            "a named policy matching DefaultPolicyName must conflict with default configurePolicy"
        );
    }

    // N3: GetOpenTransportOriginPolicy(sp, "svc") throws when AddOpenTransportCors() was not registered.
    [Test]
    public async Task GetOpenTransportOriginPolicyWithNameThrowsWhenCorsNotRegistered()
    {
        await using var root = new ServiceCollection().BuildServiceProvider();
        var threw = false;
        try
        {
            _ = root.GetOpenTransportOriginPolicy("svc");
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(threw, "named policy lookup without AddOpenTransportCors must fail fast");
    }

    private static async Task<string?> OriginForScopeAsync(IServiceProvider root)
    {
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<ICorsPolicyProvider>();
        var policy = await provider.GetPolicyAsync(
            new DefaultHttpContext { RequestServices = scope.ServiceProvider },
            null
        );
        return policy?.Origins.SingleOrDefault();
    }

    private const string AppOrigin = "https://custom.example";

    private static ValueTask NoOrigins(
        IServiceProvider services,
        CorsPolicyBuilder policy,
        CancellationToken cancellationToken
    )
    {
        _ = services;
        _ = policy;
        _ = cancellationToken;
        return ValueTask.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Created by the service container.")]
    internal sealed class AppProvider : ICorsPolicyProvider
    {
        public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) =>
            Task.FromResult<CorsPolicy?>(new CorsPolicyBuilder().WithOrigins(AppOrigin).Build());
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Created by the service container.")]
    internal sealed class ScopeMarker
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");
    }

    internal sealed class ScopedAppProvider(ScopeMarker marker) : ICorsPolicyProvider
    {
        public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) =>
            Task.FromResult<CorsPolicy?>(
                new CorsPolicyBuilder().WithOrigins($"https://scope-{marker.Id}.example").Build()
            );
    }
}
