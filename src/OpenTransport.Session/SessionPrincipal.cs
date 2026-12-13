// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>
/// The principal a credential validator reports. The library never parses a token (OT-SES-224); subject and issuer
/// come from the validator.
/// </summary>
public sealed class SessionPrincipal
{
    /// <summary>Builds a principal.</summary>
    /// <param name="subject">The subject (<c>sub</c> of a JWT, or the validator's subject).</param>
    /// <param name="issuer">The issuer (<c>iss</c> of a JWT, or the validator's issuer).</param>
    /// <param name="roles">The roles the role gate of OT-SES-312 uses.</param>
    /// <param name="issuedAt">The <c>iat</c> when the token has one; otherwise <see langword="null"/>.</param>
    public SessionPrincipal(
        string subject,
        string issuer,
        IReadOnlyList<string> roles,
        DateTimeOffset? issuedAt
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(roles);
        Subject = subject;
        Issuer = issuer;
        var copied = new string[roles.Count];
        for (var i = 0; i < copied.Length; i++)
        {
            copied[i] = roles[i];
        }

        Roles = Array.AsReadOnly(copied);
        IssuedAt = issuedAt;
    }

    /// <summary>The subject.</summary>
    public string Subject { get; }

    /// <summary>The issuer.</summary>
    public string Issuer { get; }

    /// <summary>The roles.</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>The <c>iat</c> when the token has one.</summary>
    public DateTimeOffset? IssuedAt { get; }

    /// <summary>Whether this principal is the same subject as <paramref name="other"/> (OT-SES-252 check 3).</summary>
    /// <param name="other">The other principal.</param>
    /// <returns><see langword="true"/> when subject and issuer are equal.</returns>
    public bool SameSubject(SessionPrincipal other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Subject, other.Subject, StringComparison.Ordinal)
            && string.Equals(Issuer, other.Issuer, StringComparison.Ordinal);
    }

    /// <summary>Whether this principal holds any of <paramref name="roles"/>; an empty list is no gate (OT-SES-312).</summary>
    /// <param name="roles">The effective roles of the operation.</param>
    /// <returns><see langword="true"/> when the gate passes.</returns>
    public bool HoldsAny(IReadOnlyList<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Count == 0)
        {
            return true;
        }

        foreach (var role in roles)
        {
            foreach (var held in Roles)
            {
                if (string.Equals(role, held, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
