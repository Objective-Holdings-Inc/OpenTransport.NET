using System;
using System.Collections.Generic;
using System.Net;

namespace OpenTransport.Session;

/// <summary>
/// Transport-neutral facts of one accepted call. Authored handlers take this instead of the stream-bound
/// <see cref="OperationCall"/> so one method can run on WebTransport, WebSocket and REST (OT-SES-831).
/// </summary>
public sealed class CallContext
{
    /// <summary>Builds the context of one accepted call.</summary>
    /// <param name="operationKey">The catalog key of the operation.</param>
    /// <param name="principal">The principal at <c>OPEN</c> time, or <see langword="null"/> on an anonymous call.</param>
    /// <param name="transport">The transport this call is running on.</param>
    /// <param name="codec">The session codec.</param>
    public CallContext(
        string operationKey,
        SessionPrincipal? principal,
        CallTransportKind transport,
        SessionCodecKind codec
    )
        : this(operationKey, principal, transport, codec, remoteAddress: null) { }

    /// <summary>Builds the context of one accepted call including the caller's remote IP address.</summary>
    /// <param name="operationKey">The catalog key of the operation.</param>
    /// <param name="principal">The principal at <c>OPEN</c> time, or <see langword="null"/> on an anonymous call.</param>
    /// <param name="transport">The transport this call is running on.</param>
    /// <param name="codec">The session codec.</param>
    /// <param name="remoteAddress">The caller's remote IP address, or <see langword="null"/> when unavailable.</param>
    public CallContext(
        string operationKey,
        SessionPrincipal? principal,
        CallTransportKind transport,
        SessionCodecKind codec,
        IPAddress? remoteAddress
    )
    {
        ArgumentNullException.ThrowIfNull(operationKey);
        OperationKey = operationKey;
        Principal = principal;
        Transport = transport;
        Codec = codec;
        RemoteAddress = NormalizeRemoteAddress(remoteAddress);
    }

    /// <summary>The catalog key of the operation.</summary>
    public string OperationKey { get; }

    /// <summary>
    /// The principal at <c>OPEN</c> time. <see langword="null"/> only for an anonymous call
    /// (OT-SES-226, OT-SES-316).
    /// </summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>
    /// Additional claims reported by the credential validator beyond subject, issuer, roles and <c>iat</c>
    /// (for example org ids or security groups). Empty on anonymous calls or when the validator supplied none.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Claims =>
        Principal?.Claims ?? SessionPrincipal.EmptyClaims;

    /// <summary>The transport this call is running on.</summary>
    public CallTransportKind Transport { get; }

    /// <summary>The session codec.</summary>
    public SessionCodecKind Codec { get; }

    /// <summary>
    /// The caller's remote IP address, or <see langword="null"/> when unavailable (for example an in-memory transport).
    /// IPv4-mapped IPv6 addresses (such as <c>::ffff:192.0.2.1</c>) are normalized to IPv4 so buckets do not split across
    /// dual-stack sockets. This is the direct transport peer address (or the forwarded client IP on HTTP/REST/WebSocket
    /// when the host enables ASP.NET Core forwarded-headers middleware; QUIC/WebTransport has no HTTP forwarded-header
    /// layer and always reports the QUIC peer). Session transports capture the address once at session establishment for
    /// the life of the session; REST reads it per request.
    /// </summary>
    public IPAddress? RemoteAddress { get; }

    /// <summary>
    /// Normalizes IPv4-mapped IPv6 addresses to IPv4 so rate-limit keys and handlers observe one canonical form.
    /// </summary>
    internal static IPAddress? NormalizeRemoteAddress(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    /// <summary>Maps a session transport onto <see cref="CallTransportKind"/> (REST is never a session transport).</summary>
    /// <param name="transport">The session transport.</param>
    /// <returns>The matching call transport.</returns>
    public static CallTransportKind FromSession(SessionTransportKind transport) =>
        transport switch
        {
            SessionTransportKind.WebSocket => CallTransportKind.WebSocket,
            SessionTransportKind.WebTransport => CallTransportKind.WebTransport,
            _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null),
        };
}
