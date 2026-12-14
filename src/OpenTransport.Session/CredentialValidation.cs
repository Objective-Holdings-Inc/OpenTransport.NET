// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The outcome of <see cref="ICredentialValidator.ValidateAsync"/>. The library never parses the token; expiry is
/// the token's own <c>exp</c> (or introspection), not stretched by clock tolerance (OT-SES-224).
/// </summary>
public sealed class CredentialValidation
{
    /// <summary>Builds a refused validation.</summary>
    public static CredentialValidation Refused { get; } = new(false, null, null);

    /// <summary>Builds an accepted validation.</summary>
    /// <param name="principal">The principal.</param>
    /// <param name="expiry">The token's expiry; <see langword="null"/> means the server cap supplies one.</param>
    /// <returns>The outcome.</returns>
    public static CredentialValidation Accept(SessionPrincipal principal, DateTimeOffset? expiry)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return new CredentialValidation(true, principal, expiry);
    }

    private CredentialValidation(bool accepted, SessionPrincipal? principal, DateTimeOffset? expiry)
    {
        Accepted = accepted;
        Principal = principal;
        Expiry = expiry;
    }

    /// <summary>Whether the token is a valid session token.</summary>
    public bool Accepted { get; }

    /// <summary>The principal when <see cref="Accepted"/> is <see langword="true"/>.</summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>The token's expiry; <see langword="null"/> is capped to the maximum credential lifetime.</summary>
    public DateTimeOffset? Expiry { get; }
}

/// <summary>A server-side credential validator. The library never parses tokens itself.</summary>
public interface ICredentialValidator
{
    /// <summary>
    /// Validates a bearer token. The server never calls it for the null token of an anonymous session: that session
    /// has no principal (OT-SES-226, <see cref="SessionOptions.AllowAnonymous"/>).
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="now">The validator's clock; tolerance may apply to <c>nbf</c> and <c>iat</c> only (OT-SES-224).</param>
    /// <param name="cancellationToken">Cancels the validation.</param>
    /// <returns>The outcome.</returns>
    ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    );
}
