// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace OpenTransport.Session;

/// <summary>
/// The principal a credential validator reports. The library never parses a token (OT-SES-224); subject, issuer,
/// roles, <c>iat</c> and any other claims come from the validator.
/// </summary>
public sealed class SessionPrincipal
{
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> EmptyClaims =
        new ReadOnlyDictionary<string, IReadOnlyList<string>>(
            new Dictionary<string, IReadOnlyList<string>>(0, StringComparer.Ordinal)
        );

    /// <summary>Builds a principal.</summary>
    /// <param name="subject">The subject (<c>sub</c> of a JWT, or the validator's subject).</param>
    /// <param name="issuer">The issuer (<c>iss</c> of a JWT, or the validator's issuer).</param>
    /// <param name="roles">The roles the role gate of OT-SES-312 uses.</param>
    /// <param name="issuedAt">The <c>iat</c> when the token has one; otherwise <see langword="null"/>.</param>
    /// <param name="claims">
    /// Optional additional claims reported by the validator (for example org ids or security groups), keyed
    /// ordinally. Defensively copied; omitted or empty maps to an empty read-only dictionary.
    /// </param>
    public SessionPrincipal(
        string subject,
        string issuer,
        IReadOnlyList<string> roles,
        DateTimeOffset? issuedAt,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? claims = null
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
        Claims = CopyClaims(claims);
    }

    /// <summary>The subject.</summary>
    public string Subject { get; }

    /// <summary>The issuer.</summary>
    public string Issuer { get; }

    /// <summary>The roles.</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>The <c>iat</c> when the token has one.</summary>
    public DateTimeOffset? IssuedAt { get; }

    /// <summary>
    /// Additional claims reported by the credential validator beyond subject, issuer, roles and <c>iat</c>, keyed
    /// ordinally. Never <see langword="null"/>; empty when the validator supplied none.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Claims { get; }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> CopyClaims(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? claims
    )
    {
        if (claims is null || claims.Count == 0)
        {
            return EmptyClaims;
        }

        var copied = new Dictionary<string, IReadOnlyList<string>>(
            claims.Count,
            StringComparer.Ordinal
        );
        foreach (var entry in claims)
        {
            ArgumentException.ThrowIfNullOrEmpty(entry.Key, nameof(claims));
            if (entry.Value is null)
            {
                throw new ArgumentException("A claim value list must not be null.", nameof(claims));
            }

            var values = new string[entry.Value.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] =
                    entry.Value[i]
                    ?? throw new ArgumentException(
                        "A claim value must not be null.",
                        nameof(claims)
                    );
            }

            copied.Add(entry.Key, Array.AsReadOnly(values));
        }

        return new ReadOnlyDictionary<string, IReadOnlyList<string>>(copied);
    }

    /// <summary>Whether this principal is the same subject as <paramref name="other"/> (OT-SES-252 check 3).</summary>
    /// <param name="other">The other principal.</param>
    /// <returns><see langword="true"/> when subject and issuer are equal.</returns>
    public bool SameSubject(SessionPrincipal other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return MatchesSubject(other.Subject, other.Issuer);
    }

    /// <summary>Whether this principal matches <paramref name="subject"/> and <paramref name="issuer"/> (ordinal, OT-SES-252 check 3).</summary>
    internal bool MatchesSubject(string subject, string issuer) =>
        string.Equals(Subject, subject, StringComparison.Ordinal)
        && string.Equals(Issuer, issuer, StringComparison.Ordinal);

    /// <summary>Whether this principal holds any of <paramref name="roles"/>; an empty list denies all callers (OT-SES-312).</summary>
    /// <param name="roles">The effective non-null roles of the operation.</param>
    /// <returns><see langword="true"/> when the principal holds at least one listed role.</returns>
    public bool HoldsAny(IReadOnlyList<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Count == 0)
        {
            return false;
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
