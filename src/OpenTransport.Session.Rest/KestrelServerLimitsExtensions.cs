using System;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Kestrel limits that admit a Bearer token of <see cref="SessionLimits.TokenUtf8Bytes"/> plus one
/// extra byte so an 8,193-byte token is judged 401 by OT-SES-830 rather than 431 by the server.
/// </summary>
public static class KestrelServerLimitsExtensions
{
    /// <summary>
    /// The Authorization field of a token one byte over the cap: <c>Authorization: Bearer </c>,
    /// 8,193 token bytes, and CRLF.
    /// </summary>
    public const int AuthorizationFieldBytes = 15 + 7 + SessionLimits.TokenUtf8Bytes + 1 + 2;

    /// <summary>
    /// Raises header and buffer floors so a Bearer token of 8,193 bytes is delivered to the
    /// application (OT-SES-830), and caps the body at one byte over the MESSAGE ceiling so a
    /// Content-Length of <see cref="SessionLimits.MessagePayload"/> + 1 reaches OT-SES-950 as
    /// 413 <c>payload-too-large</c> instead of Kestrel's default 30 MiB hold.
    /// </summary>
    /// <param name="limits">The Kestrel limits of the host.</param>
    /// <returns><paramref name="limits"/>.</returns>
    public static KestrelServerLimits ConfigureOpenTransportKestrelLimits(
        this KestrelServerLimits limits
    )
    {
        ArgumentNullException.ThrowIfNull(limits);
        var floor = Math.Max(
            limits.MaxRequestHeadersTotalSize,
            32 * 1024 + AuthorizationFieldBytes
        );
        if (limits.MaxRequestHeadersTotalSize < floor)
        {
            limits.MaxRequestHeadersTotalSize = floor;
        }

        if (limits.MaxRequestBufferSize is null || limits.MaxRequestBufferSize < floor)
        {
            limits.MaxRequestBufferSize = floor;
        }

        // One byte over the MESSAGE ceiling so ReadBodyAsync still emits payload-too-large.
        limits.MaxRequestBodySize = SessionLimits.MessagePayload + 1;
        return limits;
    }
}
