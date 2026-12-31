// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.AspNetCore.Tests;

/// <summary>
/// The malformed origins of the origin table (design section 5), through the shared source the REST, WebSocket and
/// WebTransport checks all call. A policy that allows every origin must not let a malformed one through.
/// </summary>
internal sealed class OriginTableTests
{
    private static readonly string[] MalformedHttpOrigins =
    [
        "HTTP://example.com",
        "HTTPS://example.com",
        "https://APP.example.com",
        "https://app.EXAMPLE.com",
        "http://example.com:80",
        "https://example.com:443",
        "https://example.com/",
        "https://example.com/path",
        "https://example.com?query=1",
        "https://example.com#frag",
        "https://user@example.com",
        "https://user:pass@example.com",
        "https://evil.com\\@example.com",
        "https://example.com ",
        " https://example.com",
        "https://example.com\r\nX-Injected: 1",
        "https://example.com\n",
        "https://example.com\0",
        "https://m\u00fcnchen.example",
        "https://\uff45xample.com",
        "https://.example.com",
        "https://a..example.com",
        "https://-a.example.com",
        "https://a-.example.com",
        "https://example.com.",
        "https://example.com:",
        "https://example.com:0",
        "https://example.com:08443",
        "https://example.com:65536",
        "https://127.000.0.1",
        "https://127.1",
        "https://2130706433",
        "https://0x7f.0.0.1",
        "https://0x",
        "https://a.0x",
        "https://999.999.999.999",
        "https://[0:0:0:0:0:0:0:1]",
        "https://[::0001]",
        "https://[2001:DB8::1]",
        "https://[::ffff:127.0.0.1]",
        "https://[::127.0.0.1]",
        "https://[fe80::5efe:192.0.2.1]",
        "https://[2001:0:0:1:2::1]",
        "https://[2001:db8::1:1:1:1:1]",
        "https://[::1%25eth0]",
        "https://[fe80::1%eth0]",
        "https://*.example.com",
        "http:evil.com",
        "https:evil.com",
        "https://evil .com",
        "https://evil\t.com",
        "https://evil\x01.com",
        "*",
    ];

    private static readonly string[] MalformedOtherOrigins =
    [
        "",
        " ",
        "null",
        "*",
        "localhost:3000",
        "ftp://example.com",
        "ws://example.com",
        "wss://example.com",
    ];

    [Test]
    public async Task EveryMalformedHttpOriginIsRefusedEvenByAnAllowAllPolicy()
    {
        var testCase = Source(allowAll: true);
        foreach (var origin in MalformedHttpOrigins)
        {
            var allowed = await testCase
                .Source.IsOriginAllowedAsync(
                    origin,
                    null,
                    testCase.Context(),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            Expect.That(!allowed, $"a malformed origin must be refused: '{origin}'");
        }
    }

    [Test]
    public async Task EveryMalformedOtherOriginIsRefusedWhenNothingIsListed()
    {
        var testCase = Source(allowAll: false);
        foreach (var origin in MalformedOtherOrigins)
        {
            var allowed = await testCase
                .Source.IsOriginAllowedAsync(
                    origin,
                    null,
                    testCase.Context(),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            Expect.That(!allowed, $"a malformed origin must be refused: '{origin}'");
        }
    }

    [Test]
    public async Task EveryMalformedOtherOriginIsRefusedEvenByAnAllowAllPolicy()
    {
        var testCase = Source(allowAll: true);
        foreach (
            var origin in new[]
            {
                "null",
                "http//evil.com",
                "foo,bar",
                "localhost:3000",
                "ftp://example.com",
            }
        )
        {
            var allowed = await testCase
                .Source.IsOriginAllowedAsync(
                    origin,
                    null,
                    testCase.Context(),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            Expect.That(
                !allowed,
                $"a non-http origin must be refused under AllowAnyOrigin: '{origin}'"
            );
        }
    }

    private static OriginCase Source(bool allowAll) => new(new FixedPolicyProvider(allowAll));

    private sealed class FixedPolicyProvider(bool allowAll) : ICorsPolicyProvider
    {
        public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
        {
            var builder = new CorsPolicyBuilder();
            if (allowAll)
            {
                builder.AllowAnyOrigin();
            }

            return Task.FromResult<CorsPolicy?>(builder.Build());
        }
    }
}
