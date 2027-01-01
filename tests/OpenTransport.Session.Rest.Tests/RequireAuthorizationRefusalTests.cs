// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// ASP.NET Core authorization metadata on an OpenTransport route is refused at startup (design section 1,
/// OT-SES-803). Checked through a real <see cref="WebApplication"/>, where the endpoints exist after all
/// conventions (including <c>MapGroup</c>) have run.
/// </summary>
internal sealed class RequireAuthorizationRefusalTests
{
    private const string Path = "v1/public/welcome";

    [Test]
    public async Task RequireAuthorizationOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) => MapWelcome(endpoints, host).RequireAuthorization()
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireAuthorizationOnAGroupOfRoutesIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints.MapGroup("/group").RequireAuthorization(), host)
            )
            .ConfigureAwait(false);

    [Test]
    public async Task AuthorizationPolicyMetadataOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints, host)
                        .WithMetadata(
                            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()
                        )
            )
            .ConfigureAwait(false);

    [Test]
    public async Task AuthorizationRequirementDataOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints, host).WithMetadata(new SampleRequirementData())
            )
            .ConfigureAwait(false);

    [Test]
    public async Task ConfigureEndpointRequireAuthorizationIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) => MapWelcome(endpoints, host),
                options: new RestHostOptions(new RestValidator())
                {
                    ConfigureEndpoint = static (_, b) => b.RequireAuthorization(),
                }
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireAuthorizationOnANonOpenTransportRouteStillStarts()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.MapGet("/plain", () => "ok").RequireAuthorization();
        var restHost = RestHost.Start(new RestHostOptions(new RestValidator()));
        MapWelcome(app, restHost);

        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        finally
        {
            await restHost.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ExpectStartupRefusalAsync(
        Func<IEndpointRouteBuilder, RestHost, IEndpointConventionBuilder> map,
        RestHostOptions? options = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(optionsCors =>
            optionsCors.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        var restHost = RestHost.Start(options ?? new RestHostOptions(new RestValidator()));
        map(app, restHost);

        var refused = false;
        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            refused = true;
        }
        finally
        {
            await restHost.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }

        Expect.That(
            refused,
            "an OpenTransport route with ASP.NET Core authorization metadata must be refused at startup"
        );
    }

    private static IEndpointConventionBuilder MapWelcome(
        IEndpointRouteBuilder endpoints,
        RestHost host
    ) =>
        endpoints.MapOpenTransportRest(
            new RestOperation(
                "GET",
                Path,
                new OperationDescriptor(
                    Path,
                    CallShape.Unary,
                    parameters: [],
                    roles: null,
                    problems: []
                ),
                (invocation, _) =>
                {
                    invocation.CompleteUnary(Encoding.UTF8.GetBytes("{}"));
                    return ValueTask.CompletedTask;
                }
            ),
            host
        );

    private sealed class SampleRequirementData : IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() =>
            [new SampleRequirement()];
    }

    private sealed class SampleRequirement : IAuthorizationRequirement;
}
