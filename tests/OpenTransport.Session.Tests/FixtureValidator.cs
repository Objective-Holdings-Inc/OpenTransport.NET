// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Opaque tokens the session tests use. The library never parses them. Lifetimes follow
/// <c>conformance/scenarios/README.md</c>: a name is issued at the validator's <c>now</c> unless the table says
/// otherwise, so <c>member-renewed</c> always has 300 s remaining at the moment of a refresh.
/// </summary>
internal sealed class FixtureValidator : ICredentialValidator
{
    internal const string ISSUER = "https://issuer.example";
    private readonly object _gate = new();
    private readonly Dictionary<string, CredentialValidation> _cached = new(StringComparer.Ordinal);
    private DateTimeOffset? _firstIat;

    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        if (token is "refused" or "anonymous")
        {
            return new ValueTask<CredentialValidation>(CredentialValidation.Refused);
        }

        lock (_gate)
        {
            return new ValueTask<CredentialValidation>(Issue(token, now));
        }
    }

    private CredentialValidation Issue(string token, DateTimeOffset now) =>
        token switch
        {
            "member" => Cached(
                token,
                () => Member("s1", ISSUER, ["member"], now, now.AddSeconds(300))
            ),
            "member-renewed" => Member("s1", ISSUER, ["member"], now, now.AddSeconds(300)),
            "member-replay" => Cached(
                token,
                () => Member("s1", ISSUER, ["member"], now, now.AddSeconds(300))
            ),
            "member-stale" => Member("s1", ISSUER, ["member"], now, now.AddSeconds(60)),
            "member-expired" => Member(
                "s1",
                ISSUER,
                ["member"],
                now.AddSeconds(-310),
                now.AddSeconds(-10)
            ),
            "member-expired-in-tolerance" => Member(
                "s1",
                ISSUER,
                ["member"],
                now.AddSeconds(-420),
                now.AddSeconds(-120)
            ),
            "member-zero-lifetime" => Member("s1", ISSUER, ["member"], now, now),
            "member-no-expiry" => Member("s1", ISSUER, ["member"], now, null),
            "admin" => Member("s2", ISSUER, ["admin"], now, now.AddSeconds(300)),
            "member-other-issuer" => Member(
                "s1",
                "https://other.example",
                ["member"],
                now,
                now.AddSeconds(300)
            ),
            "member-promoted" => Member(
                "s1",
                ISSUER,
                ["member", "admin"],
                now,
                now.AddSeconds(300)
            ),
            "member-demoted" => Member("s1", ISSUER, [], now, now.AddSeconds(300)),
            "outsider" => Member("s3", ISSUER, [], now, now.AddSeconds(300)),
            "member-old-iat" => Member(
                "s1",
                ISSUER,
                ["member"],
                (_firstIat ?? now).AddSeconds(-10),
                now.AddSeconds(600)
            ),
            _ => CredentialValidation.Refused,
        };

    private CredentialValidation Cached(string token, Func<CredentialValidation> mint)
    {
        if (_cached.TryGetValue(token, out var existing))
        {
            return existing;
        }

        var minted = mint();
        _cached[token] = minted;
        return minted;
    }

    private CredentialValidation Member(
        string subject,
        string issuer,
        string[] roles,
        DateTimeOffset issuedAt,
        DateTimeOffset? expiry
    )
    {
        if (_firstIat is null && subject == "s1")
        {
            _firstIat = issuedAt;
        }

        return CredentialValidation.Accept(
            new SessionPrincipal(subject, issuer, roles, issuedAt),
            expiry
        );
    }
}
