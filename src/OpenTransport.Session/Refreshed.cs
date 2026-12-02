namespace OpenTransport.Session;

/// <summary>The <c>Refreshed</c> protocol object: the new remaining lifetime in microseconds (OT-SES-253).</summary>
public sealed class Refreshed
{
    /// <summary>Builds a refreshed.</summary>
    /// <param name="expiresInMicroseconds">The remaining lifetime; MUST be greater than zero (OT-SES-111).</param>
    public Refreshed(long expiresInMicroseconds) => ExpiresInMicroseconds = expiresInMicroseconds;

    /// <summary>The remaining lifetime, a duration of microseconds.</summary>
    public long ExpiresInMicroseconds { get; }
}
