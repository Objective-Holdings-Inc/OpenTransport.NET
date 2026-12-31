using System;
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

    /// <summary>Builds the options of one REST host.</summary>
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
        ICredentialValidator validator,
        TimeProvider? timeProvider = null,
        Func<bool>? isDraining = null,
        int messageLimit = SessionLimits.MessagePayload,
        IOpenTransportAuthorizer? authorizer = null,
        long clientStreamLimit = DefaultClientStreamLimit
    )
    {
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(messageLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(messageLimit, SessionLimits.MessagePayload);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clientStreamLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(clientStreamLimit, long.MaxValue - 1);
        Validator = validator;
        TimeProvider = timeProvider ?? TimeProvider.System;
        IsDraining = isDraining;
        MessageLimit = messageLimit;
        Authorizer = authorizer ?? DefaultOpenTransportAuthorizer.Instance;
        ClientStreamLimit = clientStreamLimit;
    }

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
    /// Optional per-call rate limiter invoked after authentication and authorization, before body reading and
    /// handler execution. When set explicitly, this limiter takes precedence over any DI registration. When
    /// <see langword="null"/>, <see cref="RestEndpointRuntime"/> falls back to an
    /// <see cref="IOpenTransportRateLimiter"/> registered in <c>HttpContext.RequestServices</c>, or performs no
    /// per-call rate limiting when none is registered.
    /// </summary>
    public IOpenTransportRateLimiter? RateLimiter { get; init; }

    /// <summary>
    /// Optional transport-neutral mapper invoked on unhandled handler exceptions. When set explicitly, this mapper
    /// takes precedence over any DI registration. When <see langword="null"/>, <see cref="RestEndpointRuntime"/>
    /// falls back to an <see cref="IOpenTransportExceptionMapper"/> registered in <c>HttpContext.RequestServices</c>,
    /// or answers 500 <c>internal-error</c> when none is registered.
    /// </summary>
    public IOpenTransportExceptionMapper? ExceptionMapper { get; init; }

    private readonly string? _corsPolicyName;

    /// <summary>
    /// Optional named ASP.NET Core CORS policy for this REST host. When <see langword="null"/>, the default policy is
    /// used. When non-null and no custom <c>ICorsPolicyProvider</c> is registered, an unknown policy name fails fast at
    /// startup.
    /// </summary>
    public string? CorsPolicyName
    {
        get => _corsPolicyName;
        init
        {
            if (value is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(value);
            }

            _corsPolicyName = value;
        }
    }

    internal RestHostOptions WithCorsPolicyName(string policyName) =>
        new(Validator, TimeProvider, IsDraining, MessageLimit, Authorizer, ClientStreamLimit)
        {
            RateLimiter = RateLimiter,
            ExceptionMapper = ExceptionMapper,
            CorsPolicyName = policyName,
        };
}
