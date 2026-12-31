// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

// Design section 5, on the one shared source that REST, WebSocket and WebTransport all call. The transports only wire
// it, so these rows are the canonical-form rules for every transport.
internal sealed class OriginSectionFiveTests
{
    private static OriginCase Case(params string[] origins)
    {
        var options = new CorsOptions();
        options.AddDefaultPolicy(policy => policy.WithOrigins(origins));
        return new OriginCase(new DefaultCorsPolicyProvider(Options.Create(options)));
    }

    [Test]
    [Arguments("", false)]
    [Arguments("null", false)]
    [Arguments("https://APP.example", false)]
    [Arguments("https://app.example:443", false)]
    [Arguments("https://app.example/", false)]
    [Arguments("http://app.example", false)]
    [Arguments("https://bücher.example", false)]
    [Arguments("https://xn--bcher-kva.example", true)]
    [Arguments("capacitor://localhost", false)]
    [Arguments("https://app.example", true)]
    [Arguments("https://server.example", true)]
    public async Task ListedCanonicalOriginsAreAllowedAndEveryOtherRefused(
        string origin,
        bool expected
    )
    {
        var testCase = Case("https://app.example", "https://xn--bcher-kva.example");
        var allowed = await testCase
            .Source.IsOriginAllowedAsync(
                origin,
                "https://server.example",
                testCase.Context(),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(allowed == expected, $"'{origin}': expected {expected}, got {allowed}");
    }

    [Test]
    public async Task AStaticSchemeOtherThanHttpIsAllowedOnlyWhenListed()
    {
        var testCase = Case("capacitor://localhost");
        var allowed = await testCase
            .Source.IsOriginAllowedAsync(
                "capacitor://localhost",
                "https://server.example",
                testCase.Context(),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(allowed, "a listed capacitor origin must be allowed");
    }

    [Test]
    public async Task AllowAnyOriginAdmitsEveryCanonicalOrigin()
    {
        var options = new CorsOptions();
        options.AddDefaultPolicy(policy => policy.AllowAnyOrigin());
        var testCase = new OriginCase(new DefaultCorsPolicyProvider(Options.Create(options)));
        var allowed = await testCase
            .Source.IsOriginAllowedAsync(
                "https://anything.example",
                "https://server.example",
                testCase.Context(),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var upper = await testCase
            .Source.IsOriginAllowedAsync(
                "https://ANYTHING.example",
                "https://server.example",
                testCase.Context(),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(allowed, "AllowAnyOrigin admits a canonical origin");
        Expect.That(!upper, "AllowAnyOrigin does not make a non-canonical request canonical");
    }
}
