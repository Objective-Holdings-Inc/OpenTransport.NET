using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Structured metadata of one incoming call passed to <see cref="IOpenTransportRateLimiter"/> after authentication
/// and authorization, before the operation handler runs.
/// </summary>
public sealed class CallRateLimitContext
{
    /// <summary>Builds the rate-limit context for one call.</summary>
    /// <param name="operation">The catalog descriptor of the operation.</param>
    /// <param name="principal">The authenticated principal, or <see langword="null"/> on an anonymous call.</param>
    /// <param name="remoteAddress">
    /// The remote IP address of the caller, or <see langword="null"/> when unavailable (for example an in-memory transport).
    /// IPv4-mapped IPv6 addresses are normalized to IPv4.
    /// </param>
    /// <param name="transport">The transport the call arrived on.</param>
    /// <param name="codec">The codec of the call.</param>
    public CallRateLimitContext(
        OperationDescriptor operation,
        SessionPrincipal? principal,
        IPAddress? remoteAddress,
        CallTransportKind transport,
        SessionCodecKind codec
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        Operation = operation;
        Principal = principal;
        RemoteAddress = CallContext.NormalizeRemoteAddress(remoteAddress);
        Transport = transport;
        Codec = codec;
    }

    /// <summary>The catalog descriptor of the operation.</summary>
    public OperationDescriptor Operation { get; }

    /// <summary>The catalog key of the operation (<see cref="OperationDescriptor.Key"/>).</summary>
    public string OperationKey => Operation.Key;

    /// <summary>The authenticated principal, or <see langword="null"/> on an anonymous call.</summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>
    /// The remote IP address of the caller, or <see langword="null"/> when unavailable (for example an in-memory transport).
    /// IPv4-mapped IPv6 addresses (such as <c>::ffff:192.0.2.1</c>) are normalized to IPv4 so rate-limit buckets do not
    /// split across dual-stack sockets. On HTTP/REST/WebSocket this is the direct peer address unless the host configures
    /// ASP.NET Core forwarded-headers middleware; on QUIC/WebTransport it is the QUIC peer address. Session transports
    /// capture the address once at session establishment; REST reads it per request.
    /// </summary>
    public IPAddress? RemoteAddress { get; }

    /// <summary>The transport the call arrived on.</summary>
    public CallTransportKind Transport { get; }

    /// <summary>The codec of the call.</summary>
    public SessionCodecKind Codec { get; }
}

/// <summary>
/// Per-call rate-limit hook invoked on WebTransport, WebSocket, and REST calls after authentication, role
/// authorization, drain, operation cap, and duplicate client-channel check (OT-SES-313), before body reading and
/// handler execution (OT-SES-317, OT-SES-803 step 9).
/// </summary>
/// <remarks>
/// <para>
/// Configuration precedence: an explicit <see cref="SessionOptions.RateLimiter"/> (or REST
/// <c>RestHostOptions.RateLimiter</c>) always wins. When left <see langword="null"/>, REST, WebSocket, and generated
/// <c>Start*WebTransport</c> hosts fall back to an <see cref="IOpenTransportRateLimiter"/> registered in DI; direct
/// non-DI <c>WebTransportSessionHost.ListenAsync</c>/<c>Start</c> and <see cref="SessionServer"/> require
/// <see cref="SessionOptions.RateLimiter"/> to be set explicitly. When no limiter is configured, no per-call rate limit
/// runs (refresh-only default, zero allocation).
/// </para>
/// <para>
/// Implementations must be non-blocking and honor <c>cancellationToken</c>, which cancels on
/// <see cref="SessionOptions.RateLimitTimeout"/> (default 20 ms; 0 disables it), stream peer reset, request abort,
/// or session end where OT-SES-266 does not start the call. A check that blocks its thread is outside the timeout
/// bound. On timeout or hook exception, the server lets the call through when
/// <see cref="SessionOptions.FailureModeDeny"/> is <see langword="false"/> (default) or answers 500
/// <c>internal-error</c> when <see langword="true"/>.
/// </para>
/// </remarks>
public interface IOpenTransportRateLimiter
{
    /// <summary>Judges whether one call may proceed.</summary>
    /// <param name="context">Structured metadata of the call (operation, principal, caller address, transport, codec).</param>
    /// <param name="cancellationToken">Cancels when the session closes, the request aborts, or the peer resets the stream.</param>
    /// <returns>
    /// <see langword="true"/> to allow the call; <see langword="false"/> to refuse with 429 <c>too-many-calls</c>
    /// (<see cref="ProblemCodes.TooManyCalls"/>) without invoking the handler.
    /// </returns>
    ValueTask<bool> AllowAsync(CallRateLimitContext context, CancellationToken cancellationToken);
}
