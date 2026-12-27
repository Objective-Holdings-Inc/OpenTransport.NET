using System;
using System.Collections.Generic;
using System.Net;

namespace OpenTransport.Session;

/// <summary>
/// Post-authentication session metadata supplied to async session scope factories and
/// <see cref="IOpenTransportSessionScopeInitializer"/> when creating or refreshing a session DI scope.
/// </summary>
public sealed class SessionScopeContext
{
    /// <summary>Builds the scope context for one session.</summary>
    /// <param name="principal">
    /// The authenticated principal, or <see langword="null"/> for an anonymous session (OT-SES-226).
    /// </param>
    /// <param name="transport">The session transport.</param>
    /// <param name="codec">The negotiated session codec.</param>
    /// <param name="remoteAddress">The caller's remote IP address, or <see langword="null"/> when unavailable.</param>
    public SessionScopeContext(
        SessionPrincipal? principal,
        SessionTransportKind transport,
        SessionCodecKind codec,
        IPAddress? remoteAddress = null
    )
    {
        Principal = principal;
        Transport = transport;
        Codec = codec;
        RemoteAddress = CallContext.NormalizeRemoteAddress(remoteAddress);
    }

    /// <summary>
    /// The authenticated principal, or <see langword="null"/> for an anonymous session (OT-SES-226).
    /// </summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>
    /// Additional claims reported by the credential validator beyond subject, issuer, roles, and <c>iat</c>.
    /// Empty for anonymous sessions or when the validator supplied none.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Claims =>
        Principal?.Claims ?? SessionPrincipal.EmptyClaims;

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport { get; }

    /// <summary>The negotiated session codec.</summary>
    public SessionCodecKind Codec { get; }

    /// <summary>
    /// The caller's remote IP address, or <see langword="null"/> when unavailable. IPv4-mapped IPv6
    /// addresses are normalized to IPv4.
    /// </summary>
    public IPAddress? RemoteAddress { get; }
}
