using System;
using System.Collections.Generic;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class AllowedOriginPolicyTests
{
    private const string MOUNT = "desk/.well-known/desk";
    private static readonly string[] MSGPACK = [ProtocolTokens.MessagePack];

    [Test]
    public void FromPatterns_AcceptsExactAndWildcardSubdomains_AndRefusesLookAlikes()
    {
        var policy = AllowedOriginPolicy.FromPatterns([
            "https://exact.example.org",
            "https://*.example.com",
            "http://*.dev.example.net:5173",
        ]);

        Expect.That(policy.IsAllowed("https://exact.example.org"), "exact origin");
        Expect.That(policy.IsAllowed("https://app.example.com"), "single-label subdomain");
        Expect.That(policy.IsAllowed("https://a.b.example.com"), "multi-label subdomain");
        Expect.That(policy.IsAllowed("http://sub.dev.example.net:5173"), "wildcard with port");
        Expect.That(policy.IsAllowed("https://xn--mnchen-3ya.example.com"), "punycode subdomain");

        string[] refused =
        [
            "",
            "null",
            "*",
            "https://example.com",
            "https://evil-example.com",
            "https://notexample.com",
            "https://example.com.evil.com",
            "https://.example.com",
            "https://a..example.com",
            "https://-a.example.com",
            "https://a-.example.com",
            "https://app.example.com.",
            "http://app.example.com",
            "https://app.example.com:8443",
            "https://app.example.com:443",
            "http://sub.dev.example.net",
            "http://sub.dev.example.net:5174",
            "https://sub.dev.example.net:5173",
            "https://sub.dev.example.net:05173",
            "https://app.example.com:0",
            "https://app.example.com:65536",
            "HTTPS://app.example.com",
            "https://APP.example.com",
            "https://user@app.example.com",
            "https://user:pass@app.example.com",
            "https://app.example.com/",
            "https://app.example.com/path",
            "https://app.example.com?q=1",
            "https://app.example.com#frag",
            "https://app.example.com\\evil.com",
            "https://app.example.com ",
            " https://app.example.com",
            "https://app.example.com\r\nx: y",
            "https://app.example.com\0",
            "https://\uff41pp.example.com",
            "https://exact.example.org:443",
            "http://exact.example.org",
            "http://2130706433",
            "http://127.1:3000",
            "http://0127.0.0.1:3000",
            "http://[::1%25eth0]:3000",
            "http://[0:0:0:0:0:0:0:1]:3000",
            "http://evil.123",
            "http://0x7f000001:3000",
            "ftp://app.example.com",
            "ws://app.example.com",
        ];
        foreach (var origin in refused)
        {
            Expect.That(!policy.IsAllowed(origin), $"should refuse '{origin}'");
        }
    }

    [Test]
    public void FromPatterns_RejectsInvalidPatterns()
    {
        Expect.Throws<ArgumentNullException>(() => _ = AllowedOriginPolicy.FromPatterns(null!));

        string?[] bad =
        [
            null,
            "",
            "*",
            "https://*",
            "https://*.com",
            "https://*.localhost",
            "https://*.*",
            "https://*.127.0.0.1",
            "https://*.[::1]:3000",
            "https://foo*.example.com",
            "https://a.*.example.com",
            "https://*.example.com:443",
            "http://*.example.com:80",
            "https://*.example.com/",
            "https://example.com/",
            "https://example.com/path",
            "https://example.com:443",
            "HTTPS://example.com",
            "ftp://*.example.com",
            "null",
        ];
        foreach (var pattern in bad)
        {
            Expect.Throws<ArgumentException>(() =>
                _ = AllowedOriginPolicy.FromPatterns([pattern!])
            );
        }
    }

    [Test]
    public void FromPatterns_AcceptsCanonicalIpAddressesOnlyAsExact()
    {
        var policy = AllowedOriginPolicy.FromPatterns([
            "http://127.0.0.1:5173",
            "http://[::1]:5173",
        ]);
        Expect.That(policy.IsAllowed("http://127.0.0.1:5173"), "canonical IPv4");
        Expect.That(policy.IsAllowed("http://[::1]:5173"), "canonical IPv6");
        Expect.That(!policy.IsAllowed("http://127.0.0.1:5174"), "different IPv4 port");
        Expect.That(!policy.IsAllowed("http://[0:0:0:0:0:0:0:1]:5173"), "expanded IPv6");
    }

    [Test]
    public void FromPredicate_ShortCircuitsOnNullAndMalformedOrigins()
    {
        Expect.Throws<ArgumentNullException>(() => _ = AllowedOriginPolicy.FromPredicate(null!));

        var seen = new List<string>();
        var policy = AllowedOriginPolicy.FromPredicate(origin =>
        {
            seen.Add(origin);
            return origin.StartsWith("http://localhost:", StringComparison.Ordinal);
        });

        Expect.That(policy.IsAllowed("http://localhost:51234"), "predicate allows localhost port");
        Expect.That(!policy.IsAllowed("https://app.example.com"), "predicate denies other host");
        Expect.That(!policy.IsAllowed("null"), "null refused before predicate");
        Expect.That(!policy.IsAllowed("*"), "star refused before predicate");
        Expect.That(!policy.IsAllowed("http://localhost:51234/"), "trailing slash refused");
        Expect.That(!policy.IsAllowed("http://localhost:51234\r\n"), "CRLF refused");
        Expect.That(!policy.IsAllowed("ftp://localhost:51234"), "non-http scheme refused");
        Expect.That(seen.Count == 2, $"predicate called {seen.Count} times, expected 2");
    }

    [Test]
    public void AllowAnyHttpOriginForDevelopment_AllowsCanonicalHttpAndRefusesMalformed()
    {
        var policy = AllowedOriginPolicy.AllowAnyHttpOriginForDevelopment();
        Expect.That(policy.IsAllowed("http://localhost:51234"), "http localhost dynamic port");
        Expect.That(policy.IsAllowed("https://localhost:7123"), "https localhost dynamic port");
        Expect.That(policy.IsAllowed("http://127.0.0.1:4200"), "http ipv4 dynamic port");
        Expect.That(policy.IsAllowed("http://[::1]:4200"), "http ipv6 dynamic port");
        Expect.That(policy.IsAllowed("https://sub.example.com"), "https domain");
        Expect.That(!policy.IsAllowed("null"), "null refused in dev mode");
        Expect.That(!policy.IsAllowed("*"), "star refused in dev mode");
        Expect.That(!policy.IsAllowed("file:///index.html"), "file scheme refused");
        Expect.That(!policy.IsAllowed("ws://localhost:51234"), "ws scheme refused");
        Expect.That(!policy.IsAllowed("http://localhost:51234/path"), "path refused");
        Expect.That(!policy.IsAllowed("http://localhost:51234\r\nx: 1"), "CRLF refused");
    }

    [Test]
    public void SessionConnectAccept_WithOriginPolicy_ChecksWebTransportAndWebSocket()
    {
        var policy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]);

        var wtOk = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                "https://app.example.com",
                false
            ),
            MOUNT,
            policy
        );
        Expect.That(wtOk.Status == 200, $"wt ok {wtOk.Status}");

        var wsOk = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebSocket,
                "/" + MOUNT + "-ws",
                MSGPACK,
                "https://app.example.com",
                false
            ),
            MOUNT,
            policy
        );
        Expect.That(wsOk.Status == 101, $"ws ok {wsOk.Status}");

        var wtBad = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                "https://evil-example.com",
                false
            ),
            MOUNT,
            policy
        );
        Expect.That(wtBad.Status == 403, $"wt bad {wtBad.Status}");

        var wsMissing = SessionConnect.Accept(
            new SessionConnectRequest(
                SessionTransportKind.WebSocket,
                "/" + MOUNT + "-ws",
                MSGPACK,
                null,
                false
            ),
            MOUNT,
            policy
        );
        Expect.That(wsMissing.Status == 101, $"ws missing origin {wsMissing.Status}");
    }

    [Test]
    public void SessionOptions_WithRateLimiter_PreservesOriginPolicy()
    {
        var policy = AllowedOriginPolicy.FromPatterns(["https://*.example.com"]);
        var original = new SessionOptions { OriginPolicy = policy };
        var updated = original.WithRateLimiter(null);
        Expect.That(ReferenceEquals(updated.OriginPolicy, policy), "OriginPolicy preserved");
    }
}
