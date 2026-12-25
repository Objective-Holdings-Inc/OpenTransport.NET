using System;
using System.Collections.Generic;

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
    {
        ArgumentNullException.ThrowIfNull(operationKey);
        OperationKey = operationKey;
        Principal = principal;
        Transport = transport;
        Codec = codec;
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
