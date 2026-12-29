// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A host whose fallback authorization policy needs an authenticated user (docs/adoption.md, "The WebSocket
/// route and authorization"). The credential of a session is in <c>AUTHENTICATE</c> (OT-SES-013), so the
/// upgrade carries none and the policy must let the route through.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AuthorizationPolicyTests
{
    [Test]
    public async Task OtSes013_FallbackPolicyRefusesTheUpgradeOfAnUnmarkedRoute()
    {
        await using var loop = await Loopback
            .StartAsync(configure: RequireAuthenticatedUser)
            .ConfigureAwait(false);
        var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
        Expect.That(status == 401, $"the policy answered {status}, not 401");
    }

    [Test]
    public async Task OtSes013_AnonymousRouteLetsTheUpgradeThroughAndAuthenticateAuthenticates()
    {
        await using var loop = await Loopback
            .StartAsync(
                configure: RequireAuthenticatedUser,
                routeOn: app => app.MapGroup(string.Empty).AllowAnonymous()
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.Principal is not null,
            "AUTHENTICATE did not set the principal"
        );
    }

    private static void RequireAuthenticatedUser(WebApplicationBuilder builder)
    {
        builder
            .Services.AddAuthentication("deny")
            .AddScheme<AuthenticationSchemeOptions, DenyHandler>("deny", null);
        builder
            .Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(
                new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build()
            );
    }

    /// <summary>The application's own scheme: no request header or cookie names a user.</summary>
    [SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "The authentication service creates the handler."
    )]
    private sealed class DenyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }
}
