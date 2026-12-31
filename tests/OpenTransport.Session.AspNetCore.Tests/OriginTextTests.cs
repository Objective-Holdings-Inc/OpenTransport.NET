// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

/// <summary>The origin form compared, and the server's own origin (design section 5 and question 3).</summary>
internal sealed class OriginTextTests
{
    [Test]
    public void NormalizeKeepsSchemeHostAndNonDefaultPortOnly()
    {
        Expect.That(
            OriginText.TryNormalize("https://App.Example:443/login?x=1", out var a)
                && a == "https://app.example",
            a
        );
        Expect.That(
            OriginText.TryNormalize("http://app.example:8080/", out var b)
                && b == "http://app.example:8080",
            b
        );
    }

    [Test]
    public void NormalizeConvertsInternationalNamesToTheAsciiForm()
    {
        Expect.That(
            OriginText.TryNormalize("https://bücher.example", out var origin),
            "must convert"
        );
        Expect.That(origin == "https://xn--bcher-kva.example", origin);
    }

    [Test]
    public void NormalizeRefusesWhatIsNotAnHttpOrigin()
    {
        foreach (
            var value in new[]
            {
                "null",
                "",
                "*",
                "ftp://files.example",
                "capacitor://localhost",
                "https://user@app.example",
                "not a url",
            }
        )
        {
            Expect.That(!OriginText.TryNormalize(value, out _), $"'{value}' must not normalize");
        }
    }

    [Test]
    public void OwnOriginOverPlainHttpFollowsAllowedHosts()
    {
        var unrestrictedNonLocal = PlainHttp(new HostString("app.example"), null);
        Expect.That(
            RequestOrigin.OwnOrigin(unrestrictedNonLocal) is null,
            "with no AllowedHosts, plain http non-localhost is refused"
        );

        var wildcardNonLocal = PlainHttp(new HostString("app.example"), ["*"]);
        Expect.That(
            RequestOrigin.OwnOrigin(wildcardNonLocal) is null,
            "with wildcard AllowedHosts, plain http non-localhost is refused"
        );

        var unrestrictedLocal = PlainHttp(new HostString("LOCALHOST", 5080), null);
        Expect.That(
            RequestOrigin.OwnOrigin(unrestrictedLocal) == "http://localhost:5080",
            "with no AllowedHosts, plain http localhost (any case, any port) is trusted"
        );

        var outside = PlainHttp(new HostString("app.example"), ["localhost"]);
        Expect.That(
            RequestOrigin.OwnOrigin(outside) is null,
            "a Host outside AllowedHosts is not trusted over plain http"
        );

        var localhostExcluded = PlainHttp(new HostString("localhost", 5080), ["app.example"]);
        Expect.That(
            RequestOrigin.OwnOrigin(localhostExcluded) is null,
            "localhost is not trusted over plain http once AllowedHosts names real hosts without localhost"
        );

        var explicitHost = PlainHttp(new HostString("app.example", 8080), ["app.example"]);
        Expect.That(
            RequestOrigin.OwnOrigin(explicitHost) == "http://app.example:8080",
            "a Host explicitly named in AllowedHosts is the own origin"
        );

        var loopback = PlainHttp(new HostString("localhost", 5080), ["localhost"]);
        Expect.That(
            RequestOrigin.OwnOrigin(loopback) == "http://localhost:5080",
            "a Host inside AllowedHosts is the own origin"
        );
    }

    [Test]
    public void OwnOriginOverHttpsUsesTheHostHeader()
    {
        var secure = new DefaultHttpContext();
        secure.Request.Scheme = "https";
        secure.Request.Host = new HostString("app.example");
        Expect.That(
            RequestOrigin.OwnOrigin(secure) == "https://app.example",
            "https uses the Host header without AllowedHosts"
        );
    }

    [Test]
    public void NormalizeRefusesPortZeroAndHostsThatBrowsersNeverSend()
    {
        foreach (
            var value in new[]
            {
                "https://app.example:0",
                "https://app.example.",
                "https://-a.example",
                "https://a-.example",
                "https://a..example",
                "https://app.0x",
                "https://999.999.999.999",
            }
        )
        {
            Expect.That(!OriginText.TryNormalize(value, out _), $"'{value}' must not normalize");
        }
    }

    // N5: the own origin of an IPv6 host is written as browsers write it, so the browser's Origin matches it.
    [Test]
    public void OwnOriginOfAnIpv6HostIsWrittenAsBrowsersWriteIt()
    {
        var secure = new DefaultHttpContext();
        secure.Request.Scheme = "https";
        secure.Request.Host = new HostString("[::ffff:127.0.0.1]", 8443);
        Expect.That(
            RequestOrigin.OwnOrigin(secure) == "https://[::ffff:7f00:1]:8443",
            $"own origin {RequestOrigin.OwnOrigin(secure)}"
        );
        Expect.That(
            OriginText.TryNormalize("https://[2001:db8:0:0:0:0:0:1]", out var compressed)
                && compressed == "https://[2001:db8::1]",
            compressed
        );
    }

    private static DefaultHttpContext PlainHttp(HostString host, string[]? allowedHosts)
    {
        var services = new ServiceCollection();
        if (allowedHosts is not null)
        {
            services.Configure<HostFilteringOptions>(options =>
                options.AllowedHosts = allowedHosts
            );
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Scheme = "http";
        context.Request.Host = host;
        return context;
    }
}
