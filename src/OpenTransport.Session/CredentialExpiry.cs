// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The credential cap of OT-SES-224 and the relative <c>expiresIn</c> on the wire.</summary>
public static class CredentialExpiry
{
    /// <summary>
    /// The session expiry: the token's expiry, else the cap from <paramref name="acceptedAt"/>, never later than the cap.
    /// A validator's clock tolerance MUST NOT stretch this (OT-SES-224). A cap that reaches past the last instant a
    /// <see cref="DateTimeOffset"/> holds is that instant.
    /// </summary>
    /// <param name="acceptedAt">The moment the server accepted the token.</param>
    /// <param name="tokenExpiry">The token's own expiry, or <see langword="null"/> when it has none.</param>
    /// <param name="maximumLifetime">The server's maximum credential lifetime.</param>
    /// <returns>The capped expiry.</returns>
    public static DateTimeOffset Cap(
        DateTimeOffset acceptedAt,
        DateTimeOffset? tokenExpiry,
        TimeSpan maximumLifetime
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumLifetime, TimeSpan.Zero);
        var cap =
            maximumLifetime >= DateTimeOffset.MaxValue - acceptedAt
                ? DateTimeOffset.MaxValue
                : acceptedAt + maximumLifetime;
        if (tokenExpiry is not { } expiry)
        {
            return cap;
        }

        return expiry < cap ? expiry : cap;
    }

    /// <summary>
    /// Whether <paramref name="expiry"/> is at least one microsecond later than <paramref name="now"/>, so a lifetime
    /// on the wire is greater than zero (OT-SES-111, OT-SES-224).
    /// </summary>
    /// <param name="expiry">The capped expiry.</param>
    /// <param name="now">The moment of the judgment.</param>
    /// <returns><see langword="true"/> when the token may be accepted.</returns>
    public static bool IsLaterThan(DateTimeOffset expiry, DateTimeOffset now) =>
        (expiry - now).Ticks >= TimeSpan.TicksPerMicrosecond;

    /// <summary>The relative lifetime in microseconds (OT-SES-111, OT-SES-224).</summary>
    /// <param name="expiry">The capped expiry.</param>
    /// <param name="now">The moment the server writes the frame.</param>
    /// <returns>The count of microseconds, greater than zero when <see cref="IsLaterThan"/> holds.</returns>
    public static long ExpiresInMicroseconds(DateTimeOffset expiry, DateTimeOffset now)
    {
        var ticks = (expiry - now).Ticks;
        if (ticks <= 0)
        {
            return 0;
        }

        return ticks / 10;
    }
}
