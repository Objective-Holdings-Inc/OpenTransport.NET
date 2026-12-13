// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// PLACEHOLDER. The library never parses a token (OT-SES-224). This type accepts one test spelling and
/// returns the principal and the expiry the adopter's real validator would return. It does not check a
/// signature. Replace it. Do not log <c>token</c>.
/// </summary>
/// <remarks>
/// The spelling is <c>ot-test1|subject|issuer|role,role|iatMillis|expMillis|signed</c>. The last field is the
/// literal <c>signed</c>, which stands in for a signature so a reader can see the seam. A real validator
/// checks the signature, the issuer, and the audience, and it may apply clock tolerance to <c>iat</c> and
/// <c>nbf</c> only. It must not stretch <c>exp</c>. The library does not put a deadline around
/// <see cref="ValidateAsync"/> today (OpenTransport.NET issue 30).
/// </remarks>
internal sealed class PlaceholderCredentialValidator : ICredentialValidator
{
    /// <summary>The issuer the sample tokens use.</summary>
    public const string Issuer = "https://issuer.example";

    /// <summary>The subject the sample tokens use.</summary>
    public const string Subject = "notes-user";

    /// <inheritdoc />
    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        if (
            !TryRead(
                token,
                out var subject,
                out var issuer,
                out var roles,
                out var issuedAt,
                out var expires
            )
        )
        {
            return new ValueTask<CredentialValidation>(CredentialValidation.Refused);
        }

        // exp is the token's own expiry. Tolerance does not move it (OT-SES-224).
        if (expires <= now)
        {
            return new ValueTask<CredentialValidation>(CredentialValidation.Refused);
        }

        var principal = new SessionPrincipal(subject, issuer, roles, issuedAt);
        return new ValueTask<CredentialValidation>(CredentialValidation.Accept(principal, expires));
    }

    /// <summary>Builds one placeholder token. <paramref name="roles"/> entries must not contain a comma or a bar.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="issuer">The issuer.</param>
    /// <param name="roles">The roles.</param>
    /// <param name="issuedAt">The <c>iat</c>.</param>
    /// <param name="expires">The <c>exp</c>.</param>
    /// <returns>The token text.</returns>
    public static string Mint(
        string subject,
        string issuer,
        IReadOnlyList<string> roles,
        DateTimeOffset issuedAt,
        DateTimeOffset expires
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        ArgumentNullException.ThrowIfNull(roles);
        if (
            subject.Contains('|', StringComparison.Ordinal)
            || issuer.Contains('|', StringComparison.Ordinal)
        )
        {
            throw new ArgumentException("A placeholder field cannot contain '|'.");
        }

        var roleText = string.Join(',', roles);
        if (roleText.Contains('|', StringComparison.Ordinal))
        {
            throw new ArgumentException("A placeholder role cannot contain '|'.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"ot-test1|{subject}|{issuer}|{roleText}|{issuedAt.ToUnixTimeMilliseconds()}|{expires.ToUnixTimeMilliseconds()}|signed"
        );
    }

    private static bool TryRead(
        string? token,
        out string subject,
        out string issuer,
        out string[] roles,
        out DateTimeOffset issuedAt,
        out DateTimeOffset expires
    )
    {
        subject = "";
        issuer = "";
        roles = [];
        issuedAt = default;
        expires = default;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var parts = token.Split('|');
        if (
            parts.Length != 7
            || parts[0] != "ot-test1"
            || parts[6] != "signed"
            || parts[1].Length == 0
            || parts[2].Length == 0
        )
        {
            return false;
        }

        if (
            !long.TryParse(
                parts[4],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var iatMillis
            )
            || !long.TryParse(
                parts[5],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var expMillis
            )
        )
        {
            return false;
        }

        subject = parts[1];
        issuer = parts[2];
        roles = parts[3].Length == 0 ? [] : parts[3].Split(',');
        issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(iatMillis);
        expires = DateTimeOffset.FromUnixTimeMilliseconds(expMillis);
        return true;
    }
}
