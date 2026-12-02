using System;

namespace OpenTransport.Session;

/// <summary>The <c>Refresh</c> protocol object: a new bearer token of the session's subject (OT-SES-250).</summary>
public sealed class Refresh
{
    /// <summary>Builds a refresh.</summary>
    /// <param name="token">The bearer token; 1 to 8,192 UTF-8 bytes (OT-SES-111).</param>
    public Refresh(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        Token = token;
    }

    /// <summary>The bearer token.</summary>
    public string Token { get; }
}
