namespace OpenTransport.Session;

/// <summary>The <c>Authenticated</c> protocol object: remaining lifetime in microseconds (OT-SES-221, OT-SES-224).</summary>
public sealed class Authenticated
{
    /// <summary>Builds an authenticated.</summary>
    /// <param name="expiresInMicroseconds">The remaining lifetime; MUST be greater than zero (OT-SES-111).</param>
    public Authenticated(long expiresInMicroseconds) =>
        ExpiresInMicroseconds = expiresInMicroseconds;

    /// <summary>The remaining lifetime, a duration of microseconds.</summary>
    public long ExpiresInMicroseconds { get; }
}
