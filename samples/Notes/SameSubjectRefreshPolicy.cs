// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// Check 5 of OT-SES-252. The session already refused a different subject and issuer before it calls
/// <see cref="Accept"/> (check 3, <see cref="SessionPrincipal.SameSubject"/>). This hook repeats that
/// check and requires a newer <c>iat</c> when both credentials have one, which is also what
/// <see cref="DefaultRefreshPolicy"/> does for the <c>iat</c>. A false answer is 403 <c>forbidden</c>
/// and the session keeps its current credential (OT-SES-255).
/// </summary>
internal sealed class SameSubjectRefreshPolicy : IRefreshPolicy
{
    /// <inheritdoc />
    public bool Accept(SessionPrincipal previous, SessionPrincipal incoming)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(incoming);
        if (!previous.SameSubject(incoming))
        {
            return false;
        }

        if (previous.IssuedAt is { } previousIat && incoming.IssuedAt is { } nextIat)
        {
            return nextIat > previousIat;
        }

        return true;
    }
}
