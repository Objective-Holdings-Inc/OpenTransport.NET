// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Host facts shared by every REST route of one service: the credential validator, limits, and
/// optional drain. No serialization configuration.
/// </summary>
public sealed class RestHostOptions
{
    /// <summary>Default total byte limit for a framed REST client-stream request body: 64 MiB.</summary>
    public const long DefaultClientStreamLimit = 64L * 1024 * 1024;

    private TimeSpan? _requestTimeout;
    private ReadOnlyDictionary<string, RestOperationOptions> _operationOptions = ReadOnlyDictionary<
        string,
        RestOperationOptions
    >.Empty;
    private readonly string? _corsPolicyName;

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

    private readonly TimeSpan _rateLimitTimeout = TimeSpan.FromMilliseconds(
        SessionLimits.RateLimitTimeoutMilliseconds
    );

    /// <summary>
    /// Optional per-call rate limiter invoked after authentication, authorization, and drain, before body reading and
    /// handler execution (OT-SES-803 step 9, OT-SES-317). When set explicitly, this limiter takes precedence over any
    /// DI registration. When <see langword="null"/>, <see cref="RestEndpointRuntime"/> falls back to an
    /// <see cref="IOpenTransportRateLimiter"/> registered in <c>HttpContext.RequestServices</c>, or performs no
    /// per-call rate limiting when none is registered.
    /// </summary>
    public IOpenTransportRateLimiter? RateLimiter { get; init; }

    /// <summary>
    /// Duration the server waits for an optional per-call rate-limit check on <see cref="TimeProvider"/> before
    /// signalling cancellation and treating the check as timed out (OT-SES-317, OT-SES-803 step 9, point P140).
    /// Default 20 ms; <see cref="TimeSpan.Zero"/> disables the timeout; no upper bound. Values below zero throw
    /// <see cref="ArgumentOutOfRangeException"/> at construction.
    /// </summary>
    public TimeSpan RateLimitTimeout
    {
        get => _rateLimitTimeout;
        init
        {
            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(RateLimitTimeout),
                    value,
                    "rateLimitTimeout must be zero or greater (OT-SES-317)."
                );
            }

            _rateLimitTimeout = value;
        }
    }

    /// <summary>
    /// Governs what happens when the optional per-call rate-limit check times out or throws (OT-SES-317, OT-SES-803
    /// step 9, point P140). Default <see langword="false"/> (fail-open: lets the call through). When
    /// <see langword="true"/>, answers 500 <c>internal-error</c> with <c>detail</c> null and does not invoke the
    /// handler.
    /// </summary>
    public bool FailureModeDeny { get; init; }

    /// <summary>
    /// Optional transport-neutral mapper invoked on unhandled handler exceptions. When set explicitly, this mapper
    /// takes precedence over any DI registration. When <see langword="null"/>, <see cref="RestEndpointRuntime"/>
    /// falls back to an <see cref="IOpenTransportExceptionMapper"/> registered in <c>HttpContext.RequestServices</c>,
    /// or answers 500 <c>internal-error</c> when none is registered.
    /// </summary>
    public IOpenTransportExceptionMapper? ExceptionMapper { get; init; }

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

    /// <summary>
    /// Optional host-wide default request timeout for <see cref="CallShape.Unary"/> operations
    /// only (OT-SES-826). <see cref="CallShape.ServerStream"/>, <see cref="CallShape.ClientStream"/>,
    /// <see cref="CallShape.FileDownload"/>, and <see cref="CallShape.FileUpload"/> ignore this
    /// value unless they set <see cref="RestOperationOptions.RequestTimeout"/> in
    /// <see cref="OperationOptions"/>. Accepts <see langword="null"/>,
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or a finite value in
    /// <c>(TimeSpan.Zero, 4,294,967,294 ms]</c> (<c>uint.MaxValue - 1</c> ms). When an effective timeout is
    /// set (host-wide unary default or a per-operation value, including
    /// <see cref="Timeout.InfiniteTimeSpan"/>), ASP.NET Core's <c>RequestTimeouts</c> middleware is
    /// disabled so <see cref="RestEndpointRuntime"/> enforces the timeout cooperatively via
    /// <see cref="CancellationToken"/> and emits OT-SES-401 <c>503 unavailable</c> (OT-SES-825)
    /// rather than a bare middleware 504. Handlers that ignore <see cref="CancellationToken"/> are
    /// not forcibly aborted, but a unary result completed after expiry is answered 503, and a
    /// response write still pending at expiry aborts the connection. A <c>503 unavailable</c>
    /// PROBLEM written after expiry gets <see cref="RestHost.TerminalWriteDeadline"/> to be taken
    /// before the same abort (OT-SES-825, matching OT-SES-824).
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
    /// <remarks>
    /// Use one <see cref="RestHostOptions"/> instance per generated service when configuring
    /// this, since each <c>Map{Service}Rest</c> validates keys against its own service.
    /// <c>MapOpenTransportRest</c> ignores keys that do
    /// not match its single operation; prefer
    /// <c>MapOpenTransportRestOperations</c>, which
    /// validates every key at mapping time, or the generated <c>{Service}Rest.OperationKeys</c>.
    /// </remarks>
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
    /// <c>IAuthorizeData</c> or <c>RequireCors</c> / <c>ICorsMetadata</c> metadata; that guard
    /// is enforced by the OpenTransport CORS startup check after all conventions run (including <c>MapGroup</c>).
    /// </summary>
    public Action<RestOperation, IEndpointConventionBuilder>? ConfigureEndpoint { get; init; }

    internal RestHostOptions WithCorsPolicyName(string policyName) =>
        new(Validator, TimeProvider, IsDraining, MessageLimit, Authorizer, ClientStreamLimit)
        {
            RateLimiter = RateLimiter,
            RateLimitTimeout = RateLimitTimeout,
            FailureModeDeny = FailureModeDeny,
            ExceptionMapper = ExceptionMapper,
            CorsPolicyName = policyName,
            RequestTimeout = RequestTimeout,
            OperationOptions = OperationOptions,
            ConfigureEndpoint = ConfigureEndpoint,
        };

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

    /// <summary>
    /// Resolves the effective OpenTransport request timeout for one operation (OT-SES-826).
    /// A non-null per-operation <see cref="RestOperationOptions.RequestTimeout"/> always wins
    /// (including <see cref="Timeout.InfiniteTimeSpan"/>). Otherwise only
    /// <see cref="CallShape.Unary"/> inherits <see cref="RequestTimeout"/>; streaming and file
    /// shapes return <see langword="null"/>.
    /// </summary>
    internal TimeSpan? GetRequestTimeout(string operationKey, CallShape shape)
    {
        if (TryGetOperationOptions(operationKey, out var op) && op.RequestTimeout is { } timeout)
        {
            return timeout;
        }

        return shape == CallShape.Unary ? RequestTimeout : null;
    }
}
