// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>
/// The client refresh schedule of OT-SES-258:
/// <c>max(L / 2, min(0.8 L, L - refreshBeforeExpiration))</c>.
/// </summary>
public static class RefreshSchedule
{
    /// <summary>
    /// The longest lifetime the schedule works with, in microseconds: about 7,300 years. A client of this library
    /// refuses a longer <c>expiresIn</c> (<c>protocol-violation</c>), so a server of this library never sends one
    /// (<see cref="SessionOptions.MaximumCredentialLifetime"/>).
    /// </summary>
    internal const long MaximumLifetimeMicroseconds = long.MaxValue / 40;

    /// <summary>The delay from the moment the client read a lifetime <paramref name="lifetime"/>.</summary>
    /// <param name="lifetime">The <c>expiresIn</c> of <c>AUTHENTICATED</c> or <c>REFRESHED</c>.</param>
    /// <param name="refreshBeforeExpiration">The margin; default five minutes.</param>
    /// <returns>The delay until the client should send <c>REFRESH</c>.</returns>
    public static TimeSpan Delay(TimeSpan lifetime, TimeSpan refreshBeforeExpiration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        if (lifetime.Ticks > long.MaxValue / 4)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        var half = TimeSpan.FromTicks(lifetime.Ticks / 2);
        long eightyTicks;
        checked
        {
            eightyTicks = lifetime.Ticks * 4 / 5;
        }

        var eighty = TimeSpan.FromTicks(eightyTicks);
        var margin = lifetime - refreshBeforeExpiration;
        var inner = eighty < margin ? eighty : margin;
        return half > inner ? half : inner;
    }

    /// <summary>
    /// Converts <paramref name="microseconds"/> into a lifetime the schedule can multiply.
    /// Zero, a negative count, and a count above <see cref="MaximumLifetimeMicroseconds"/> are refused
    /// (OT-SES-111, OT-SES-258).
    /// </summary>
    /// <param name="microseconds">The <c>expiresIn</c> of <c>AUTHENTICATED</c> or <c>REFRESHED</c>.</param>
    /// <param name="lifetime">The lifetime when this returns <see langword="true"/>.</param>
    /// <returns><see langword="false"/> when the count must be a <c>protocol-violation</c>.</returns>
    internal static bool TryLifetime(long microseconds, out TimeSpan lifetime)
    {
        if (microseconds <= 0 || microseconds > MaximumLifetimeMicroseconds)
        {
            lifetime = default;
            return false;
        }

        lifetime = TimeSpan.FromTicks(microseconds * TimeSpan.TicksPerMicrosecond);
        return true;
    }

    /// <summary>The backoff after a refused refresh other than <c>subject-changed</c>: 5, 10, 20, 40, then 60 s.</summary>
    /// <param name="refusalCount">The number of refusals since the last success, starting at 1.</param>
    /// <returns>The delay before the next attempt.</returns>
    public static TimeSpan Backoff(int refusalCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refusalCount);
        return refusalCount switch
        {
            1 => TimeSpan.FromSeconds(5),
            2 => TimeSpan.FromSeconds(10),
            3 => TimeSpan.FromSeconds(20),
            4 => TimeSpan.FromSeconds(40),
            _ => TimeSpan.FromSeconds(60),
        };
    }
}
