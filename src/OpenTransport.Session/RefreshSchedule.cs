using System;

namespace OpenTransport.Session;

/// <summary>
/// The client refresh schedule of OT-SES-258:
/// <c>max(L / 2, min(0.8 L, L - refreshBeforeExpiration))</c>.
/// </summary>
public static class RefreshSchedule
{
    /// <summary>The delay from the moment the client read a lifetime <paramref name="lifetime"/>.</summary>
    /// <param name="lifetime">The <c>expiresIn</c> of <c>AUTHENTICATED</c> or <c>REFRESHED</c>.</param>
    /// <param name="refreshBeforeExpiration">The margin; default five minutes.</param>
    /// <returns>The delay until the client should send <c>REFRESH</c>.</returns>
    public static TimeSpan Delay(TimeSpan lifetime, TimeSpan refreshBeforeExpiration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        var half = TimeSpan.FromTicks(lifetime.Ticks / 2);
        var eighty = TimeSpan.FromTicks(lifetime.Ticks * 4 / 5);
        var margin = lifetime - refreshBeforeExpiration;
        var inner = eighty < margin ? eighty : margin;
        return half > inner ? half : inner;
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
