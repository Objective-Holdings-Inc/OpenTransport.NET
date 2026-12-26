using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Microsoft.AspNetCore.Builder;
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

    private TimeSpan? _requestTimeout;
    private IReadOnlyDictionary<string, RestOperationOptions> _operationOptions =
        ReadOnlyDictionary<string, RestOperationOptions>.Empty;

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
    /// Optional per-call rate limiter invoked after authentication and authorization, before body reading and
    /// handler execution. When set explicitly, this limiter takes precedence over any DI registration. When
    /// <see langword="null"/>, <see cref="RestEndpointRuntime"/> falls back to an
    /// <see cref="IOpenTransportRateLimiter"/> registered in <c>HttpContext.RequestServices</c>, or performs no
    /// per-call rate limiting when none is registered.
    /// </summary>
    public IOpenTransportRateLimiter? RateLimiter { get; init; }

    /// <summary>
    /// Optional host-wide default request timeout applied to mapped REST operations unless
    /// overridden by <see cref="OperationOptions"/>. Accepts <see langword="null"/>,
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or a finite value in
    /// <c>(TimeSpan.Zero, RestOperationOptions.MaxRequestTimeout]</c>. Both finite and infinite
    /// values disable ASP.NET Core's <c>RequestTimeouts</c> middleware so
    /// <see cref="RestEndpointRuntime"/> enforces the timeout cooperatively via
    /// <see cref="CancellationToken"/> and emits OT-SES-401 <c>503 unavailable</c> problems rather
    /// than a bare middleware 504 (handlers that ignore <see cref="CancellationToken"/> are not
    /// forcibly aborted).
    /// </summary>
    public TimeSpan? RequestTimeout
    {
        get => _requestTimeout;
        init
        {
            RestOperationOptions.ValidateRequestTimeout(value, nameof(value));
            _requestTimeout = value;
        }
    }

    /// <summary>
    /// Per-operation overrides keyed by operation descriptor key (the composed path without a
    /// leading slash). Entries are validated and defensively copied with ordinal key comparison.
    /// </summary>
    public IReadOnlyDictionary<string, RestOperationOptions> OperationOptions
    {
        get => _operationOptions;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 0)
            {
                _operationOptions = ReadOnlyDictionary<string, RestOperationOptions>.Empty;
                return;
            }

            var copy = new Dictionary<string, RestOperationOptions>(
                value.Count,
                StringComparer.Ordinal
            );
            foreach (var entry in value)
            {
                if (string.IsNullOrEmpty(entry.Key))
                {
                    throw new ArgumentException(
                        "An operation options key must not be null or empty.",
                        nameof(value)
                    );
                }

                if (entry.Key[0] == '/')
                {
                    throw new ArgumentException(
                        "An operation options key must not start with '/'.",
                        nameof(value)
                    );
                }

                if (entry.Value is null)
                {
                    throw new ArgumentException(
                        "An operation options value must not be null.",
                        nameof(value)
                    );
                }

                if (entry.Value.MessageLimit is { } opMessageLimit && opMessageLimit > MessageLimit)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value),
                        opMessageLimit,
                        "An operation MessageLimit must not exceed the host MessageLimit."
                    );
                }

                if (!copy.TryAdd(entry.Key, entry.Value))
                {
                    throw new ArgumentException(
                        "Operation options keys must be unique under ordinal comparison.",
                        nameof(value)
                    );
                }
            }

            _operationOptions = new ReadOnlyDictionary<string, RestOperationOptions>(copy);
        }
    }

    /// <summary>
    /// Optional host-wide ASP.NET Core endpoint convention callback invoked for every mapped REST
    /// operation before any per-operation <see cref="RestOperationOptions.ConfigureEndpoint"/>.
    /// Applies only to mapped REST operation routes (not 405 <c>not-allowed</c> or 404 fallback
    /// routes) and must not attach ASP.NET Core <c>RequireAuthorization</c> /
    /// <c>IAuthorizeData</c> metadata.
    /// </summary>
    public Action<RestOperation, IEndpointConventionBuilder>? ConfigureEndpoint { get; init; }

    internal bool TryGetOperationOptions(
        string operationKey,
        [NotNullWhen(true)] out RestOperationOptions? operationOptions
    ) => _operationOptions.TryGetValue(operationKey, out operationOptions);

    internal int GetMessageLimit(string operationKey) =>
        TryGetOperationOptions(operationKey, out var op) && op.MessageLimit is { } limit
            ? limit
            : MessageLimit;

    internal long GetClientStreamLimit(string operationKey) =>
        TryGetOperationOptions(operationKey, out var op) && op.ClientStreamLimit is { } limit
            ? limit
            : ClientStreamLimit;

    internal TimeSpan? GetRequestTimeout(string operationKey) =>
        TryGetOperationOptions(operationKey, out var op) && op.RequestTimeout is { } timeout
            ? timeout
            : RequestTimeout;
}
