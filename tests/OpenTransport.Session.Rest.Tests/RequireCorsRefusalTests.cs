// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// A CORS policy of its own on an OpenTransport route (RequireCors, DisableCors, on a route or a group) is refused at
/// startup, because OpenTransport answers every origin from the one list (design section 1, OT-SES-832). Checked through
/// a real WebApplication, where the endpoints exist.
/// </summary>
internal sealed class RequireCorsRefusalTests
{
    private const string Path = "v1/public/welcome";

    [Test]
    public async Task RequireCorsByPolicyNameOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) => MapWelcome(endpoints, host).RequireCors("apps")
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireCorsWithABuilderOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints, host)
                        .RequireCors(policy => policy.WithOrigins("https://other.example"))
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireCorsWithAPolicyOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints, host)
                        .WithMetadata(
                            new CorsPolicyMetadata(
                                new CorsPolicyBuilder().WithOrigins("https://other.example").Build()
                            )
                        )
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireCorsOnAGroupOfRoutesIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints.MapGroup("/group").RequireCors("apps"), host)
            )
            .ConfigureAwait(false);

    [Test]
    public async Task DisableCorsOnARouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(
                (endpoints, host) =>
                    MapWelcome(endpoints, host).WithMetadata(new DisableCorsAttribute())
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireCorsOnANonOpenTransportRouteStillStarts()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddPolicy("apps", policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        app.MapGet("/plain", () => "ok").RequireCors("apps");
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
        Func<IEndpointRouteBuilder, RestHost, IEndpointConventionBuilder> map
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddPolicy("apps", policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportRest();
        var app = builder.Build();
        var restHost = RestHost.Start(new RestHostOptions(new RestValidator()));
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
            "an OpenTransport route with a CORS policy of its own must be refused at startup"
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
}
