// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>
/// Check 5 of OT-SES-252: the server's refresh policy. The default accepts only a newer <c>iat</c> when both
/// credentials have one.
/// </summary>
public interface IRefreshPolicy
{
    /// <summary>Whether the new principal may replace the previous one.</summary>
    /// <param name="previous">The session's current principal.</param>
    /// <param name="incoming">The principal of the new token.</param>
    /// <returns><see langword="true"/> to accept; otherwise the server answers 403 <c>forbidden</c>.</returns>
    bool Accept(SessionPrincipal previous, SessionPrincipal incoming);
}

/// <summary>The default policy of OT-SES-252 check 5: a newer <c>iat</c> when both have one.</summary>
public sealed class DefaultRefreshPolicy : IRefreshPolicy
{
    /// <summary>The single instance.</summary>
    public static DefaultRefreshPolicy Instance { get; } = new();

    private DefaultRefreshPolicy() { }

    /// <inheritdoc />
    public bool Accept(SessionPrincipal previous, SessionPrincipal incoming)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(incoming);
        if (previous.IssuedAt is { } previousIat && incoming.IssuedAt is { } nextIat)
        {
            return nextIat > previousIat;
        }

        return true;
    }
}
