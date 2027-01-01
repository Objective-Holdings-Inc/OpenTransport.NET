// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// ASP.NET Core authorization metadata on an OpenTransport WebSocket route is refused at startup
/// (design section 1, OT-SES-803), including when an anonymous inner group sits under an authorizing
/// outer group.
/// </summary>
internal sealed class RequireAuthorizationRefusalTests
{
    private const string RefusalSnippet =
        "OpenTransport endpoints enforce authentication and authorization inside the OT-SES-803 pipeline";

    [Test]
    public async Task RequireAuthorizationOnAGroupHoldingTheRouteIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(endpoints =>
                endpoints.MapGroup("/group").RequireAuthorization()
            )
            .ConfigureAwait(false);

    [Test]
    public async Task AnonymousInnerGroupUnderAuthorizingOuterGroupIsRefusedAtStartup() =>
        await ExpectStartupRefusalAsync(endpoints =>
                endpoints
                    .MapGroup("/outer")
                    .RequireAuthorization()
                    .MapGroup("/inner")
                    .AllowAnonymous()
            )
            .ConfigureAwait(false);

    [Test]
    public async Task RequireAuthorizationOnANonOpenTransportRouteStillStarts()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportCors();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/plain", () => "ok").RequireAuthorization();
        await using var host = app.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4
        );

        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ExpectStartupRefusalAsync(
        Func<IEndpointRouteBuilder, IEndpointRouteBuilder> routeOn
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
        );
        builder.Services.AddOpenTransportCors();
        var app = builder.Build();
        app.UseWebSockets();
        var endpoints = routeOn(app);
        await using var host = endpoints.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4
        );

        InvalidOperationException? refused = null;
        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            refused = ex;
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }

        Expect.That(
            refused is not null,
            "an OpenTransport WebSocket route with ASP.NET Core authorization metadata must be refused at startup"
        );
        Expect.That(
            refused!.Message.Contains(RefusalSnippet, StringComparison.Ordinal),
            "the refusal must name the OT-SES-803 pipeline (not a false AllowAnonymous claim for WebSocket)"
        );
    }
}
