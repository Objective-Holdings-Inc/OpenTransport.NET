using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>Opaque tokens matching the session fixture plus the REST bearer-limit principals.</summary>
internal sealed class RestValidator : ICredentialValidator
{
    internal const string Issuer = "https://issuer.example";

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

        if (token.Length == SessionLimits.TokenUtf8Bytes)
        {
            return new ValueTask<CredentialValidation>(
                Member("s1", ["member"], now, now.AddSeconds(300))
            );
        }

        return new ValueTask<CredentialValidation>(
            token switch
            {
                "member" => Member("s1", ["member"], now, now.AddSeconds(300)),
                "delegated" => Member(
                    "s1",
                    ["member"],
                    now,
                    now.AddSeconds(300),
                    new Dictionary<string, IReadOnlyList<string>> { ["groups"] = ["org:alpha"] }
                ),
                "admin" => Member("s2", ["admin"], now, now.AddSeconds(300)),
                "outsider" => Member("s3", [], now, now.AddSeconds(300)),
                "member-no-expiry" => Member("s1", ["member"], now, null),
                _ => CredentialValidation.Refused,
            }
        );
    }

    private static CredentialValidation Member(
        string subject,
        string[] roles,
        DateTimeOffset issuedAt,
        DateTimeOffset? expiry,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? claims = null
    ) =>
        CredentialValidation.Accept(
            new SessionPrincipal(subject, Issuer, roles, issuedAt, claims),
            expiry
        );
}
