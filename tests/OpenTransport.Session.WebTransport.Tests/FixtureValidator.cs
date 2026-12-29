// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Opaque tokens for the loopback tests. A name is issued at the validator's <c>now</c> unless the arm says
/// otherwise, so <c>member-renewed</c> always has 300 s remaining at the moment of a refresh.
/// </summary>
internal sealed class FixtureValidator : ICredentialValidator
{
    internal const string Issuer = "https://issuer.example";
    internal const string OtherIssuer = "https://other.issuer.example";
    private readonly object _gate = new();
    private readonly Dictionary<string, CredentialValidation> _cached = new(StringComparer.Ordinal);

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
                () => Member("s1", Issuer, ["member"], now, now.AddSeconds(300))
            ),
            "member-renewed" => Member("s1", Issuer, ["member"], now, now.AddSeconds(300)),
            "member-stale" => Member("s1", Issuer, ["member"], now, now.AddSeconds(60)),
            "admin" => Member("s2", Issuer, ["admin"], now, now.AddSeconds(300)),
            "member-promoted" => Member(
                "s1",
                Issuer,
                ["member", "admin"],
                now,
                now.AddSeconds(300)
            ),
            "member-demoted" => Member("s1", Issuer, [], now, now.AddSeconds(300)),
            "member-other-issuer" => Member(
                "s1",
                OtherIssuer,
                ["member"],
                now,
                now.AddSeconds(300)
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

    private static CredentialValidation Member(
        string subject,
        string issuer,
        string[] roles,
        DateTimeOffset issuedAt,
        DateTimeOffset? expiry
    ) =>
        CredentialValidation.Accept(new SessionPrincipal(subject, issuer, roles, issuedAt), expiry);
}
