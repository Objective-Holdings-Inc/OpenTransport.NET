using System;
using System.Collections.Generic;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Host facts shared by every REST route of one service: origins, the credential validator, and
/// optional drain. No serialization configuration.
/// </summary>
public sealed class RestHostOptions
{
    /// <summary>Default total byte limit for a framed REST client-stream request body: 64 MiB.</summary>
    public const long DefaultClientStreamLimit = 64L * 1024 * 1024;

    private AllowedOriginPolicy? _originPolicy;

    /// <summary>Builds the options of one REST host.</summary>
    /// <param name="allowedOrigins">The origins of OT-SES-012; a request without <c>Origin</c> is not refused for it.</param>
    /// <param name="validator">The same validator <see cref="SessionServer"/> uses.</param>
    /// <param name="timeProvider">The clock the validator sees; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="isDraining">When this returns <see langword="true"/>, step 8 answers 503 <c>unavailable</c>.</param>
    /// <param name="messageLimit">The MESSAGE payload limit; at most <see cref="SessionLimits.MessagePayload"/>.</param>
    /// <param name="authorizer">
    /// The per-call authorizer; <see cref="DefaultOpenTransportAuthorizer.Instance"/> when omitted.
    /// </param>
    /// <param name="clientStreamLimit">
    /// The total byte limit of a framed REST client-stream request body; defaults to
    /// <see cref="DefaultClientStreamLimit"/>. Must be positive and at most <see cref="long.MaxValue"/> - 1.
    /// </param>
    public RestHostOptions(
        IReadOnlyList<string> allowedOrigins,
        ICredentialValidator validator,
        TimeProvider? timeProvider = null,
        Func<bool>? isDraining = null,
        int messageLimit = SessionLimits.MessagePayload,
        IOpenTransportAuthorizer? authorizer = null,
        long clientStreamLimit = DefaultClientStreamLimit
    )
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(messageLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(messageLimit, SessionLimits.MessagePayload);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clientStreamLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(clientStreamLimit, long.MaxValue - 1);
        var copied = new string[allowedOrigins.Count];
        for (var i = 0; i < copied.Length; i++)
        {
            var origin =
                allowedOrigins[i]
                ?? throw new ArgumentException(
                    "An allowed origin must not be null.",
                    nameof(allowedOrigins)
                );
            // OT-SES-832 never emits Access-Control-Allow-Origin: *; refuse a list entry that would.
            if (origin.Length == 0 || string.Equals(origin, "*", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "An allowed origin must not be empty or '*'.",
                    nameof(allowedOrigins)
                );
            }

            copied[i] = origin;
        }

        AllowedOrigins = Array.AsReadOnly(copied);
        Validator = validator;
        TimeProvider = timeProvider ?? TimeProvider.System;
        IsDraining = isDraining;
        MessageLimit = messageLimit;
        Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance;
        ClientStreamLimit = clientStreamLimit;
    }

    /// <summary>The origins a browser may use (OT-SES-012, OT-SES-832).</summary>
    public IReadOnlyList<string> AllowedOrigins { get; }

    /// <summary>The credential validator (OT-SES-830).</summary>
    public ICredentialValidator Validator { get; }

    /// <summary>The clock the validator sees.</summary>
    public TimeProvider TimeProvider { get; }

    /// <summary>When this returns <see langword="true"/>, the host is draining (503 <c>unavailable</c>).</summary>
    public Func<bool>? IsDraining { get; }

    /// <summary>The MESSAGE payload limit.</summary>
    public int MessageLimit { get; }

    /// <summary>The per-call authorizer (defaults to <see cref="DefaultOpenTransportAuthorizer.Instance"/>).</summary>
    public IOpenTransportAuthorizer Authorizer { get; }

    /// <summary>The total byte limit for a framed REST client-stream request body.</summary>
    public long ClientStreamLimit { get; }

    /// <summary>
    /// Optional browser origin policy (OT-SES-012, OT-SES-832). When set, <see cref="AllowedOrigins"/> must be
    /// empty and this policy governs <c>Origin</c> checks for REST requests and CORS preflights.
    /// </summary>
    public AllowedOriginPolicy? OriginPolicy
    {
        get => _originPolicy;
        init
        {
            if (value is not null && AllowedOrigins.Count > 0)
            {
                throw new ArgumentException(
                    "Specify either allowedOrigins or OriginPolicy, not both.",
                    nameof(value)
                );
            }

            _originPolicy = value;
        }
    }

    /// <summary>
    /// Optional per-call rate limiter invoked after authentication and authorization, before body reading and
    /// handler execution. When set explicitly, this limiter takes precedence over any DI registration. When
    /// <see langword="null"/>, <see cref="RestEndpointRuntime"/> falls back to an
    /// <see cref="IOpenTransportRateLimiter"/> registered in <c>HttpContext.RequestServices</c>, or performs no
    /// per-call rate limiting when none is registered.
    /// </summary>
    public IOpenTransportRateLimiter? RateLimiter { get; init; }

    internal bool IsOriginAllowed(string origin)
    {
        if (_originPolicy is not null)
        {
            return _originPolicy.IsAllowed(origin);
        }

        foreach (var candidate in AllowedOrigins)
        {
            if (string.Equals(candidate, origin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
