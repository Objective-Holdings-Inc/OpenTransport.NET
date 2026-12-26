using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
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

    private readonly HashSet<RestActiveCall> _activeCalls = [];
    private TimeSpan _maximumCredentialLifetime = TimeSpan.FromHours(
        SessionLimits.MaximumCredentialLifetimeHours
    );
    private TimeSpan _expiryGrace = TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds);
    private TimeSpan _terminalWriteDeadline = TimeSpan.FromSeconds(
        SessionLimits.TerminalWriteDeadlineSeconds
    );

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
    /// The cap of OT-SES-224, default one hour. A token without an expiry gets this lifetime from accept. It is at
    /// least 30 seconds and at most 24 hours; a value outside that range throws, as the library does not cap it
    /// silently.
    /// </summary>
    public TimeSpan MaximumCredentialLifetime
    {
        get => _maximumCredentialLifetime;
        init
        {
            if (
                value < TimeSpan.FromSeconds(SessionLimits.MaximumCredentialLifetimeFloorSeconds)
                || value > TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeCeilingHours)
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "maximumCredentialLifetime is at least 30 seconds and at most 24 hours (OT-SES-224)."
                );
            }

            _maximumCredentialLifetime = value;
        }
    }

    /// <summary>
    /// The grace of OT-SES-225 after the credential's expiry, default five seconds, at most thirty. A value outside
    /// that range throws; the library does not cap it silently.
    /// </summary>
    public TimeSpan ExpiryGrace
    {
        get => _expiryGrace;
        init
        {
            if (
                value < TimeSpan.Zero
                || value > TimeSpan.FromSeconds(SessionLimits.ExpiryGraceCeilingSeconds)
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "expiryGrace is at least zero and at most 30 seconds (OT-SES-225)."
                );
            }

            _expiryGrace = value;
        }
    }

    /// <summary>
    /// The terminal write deadline of OT-SES-944, default five seconds, greater than zero and at most thirty. A value
    /// outside that range throws; the library does not cap it silently. Bounds auth-termination <c>401</c> responses
    /// and terminal <c>PROBLEM</c> frames on REST server streams; stalling past it aborts the HTTP connection.
    /// </summary>
    public TimeSpan TerminalWriteDeadline
    {
        get => _terminalWriteDeadline;
        init
        {
            if (
                value <= TimeSpan.Zero
                || value > TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineCeilingSeconds)
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "terminalWriteDeadline is greater than zero and at most 30 seconds (OT-SES-944)."
                );
            }

            _terminalWriteDeadline = value;
        }
    }

    /// <summary>
    /// Counts active authenticated REST calls on this host whose principal matches <paramref name="subject"/> and
    /// <paramref name="issuer"/> (ordinal, OT-SES-252). Host-local only. Anonymous calls and calls still inside
    /// credential validation are excluded, as are calls already expired, revoked, or completed.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <returns>The number of matching active authenticated REST calls on this host.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> or <paramref name="issuer"/> is <see langword="null"/>.</exception>
    public int CountBySubject(string subject, string issuer)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        var count = 0;
        lock (_activeCalls)
        {
            foreach (var call in _activeCalls)
            {
                if (call.MatchesActiveSubjectLocked(subject, issuer))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Cancels every active authenticated REST call on this host whose principal matches <paramref name="subject"/>
    /// and <paramref name="issuer"/> (OT-SES-225). Host-local only; anonymous calls never match (OT-SES-226). Record
    /// the revocation in the credential validator store before calling this method so new requests are refused; calls
    /// still inside credential validation that overlap this call fail closed with <c>401 unauthenticated</c> before
    /// reaching steps 5 to 9 if their principal matches. All matching calls are marked revoked before any cancellation
    /// runs, then cancelled concurrently; a failing cancellation callback does not skip other targets (failures are
    /// thrown after all targets are awaited). Already-revoked, expired, or completed calls are skipped, so repeated
    /// calls are idempotent.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <param name="cancellationToken">Observed when aggregating cancellation exceptions from callbacks.</param>
    /// <returns>The number of matching active authenticated REST calls marked revoked.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> or <paramref name="issuer"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled and every failing cancellation failed with cancellation.</exception>
    /// <exception cref="AggregateException">More than one cancellation failed, and not all failures were due to cancellation of <paramref name="cancellationToken"/>.</exception>
    public ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        List<RestActiveCall>? targets = null;
        List<ITimer>? timersToDispose = null;
        lock (_activeCalls)
        {
            foreach (var call in _activeCalls)
            {
                if (call.TryMarkRevokedOrPendingLocked(subject, issuer, out var timer))
                {
                    targets ??= [];
                    targets.Add(call);
                    if (timer is not null)
                    {
                        timersToDispose ??= [];
                        timersToDispose.Add(timer);
                    }
                }
            }

            if (targets is not null)
            {
                foreach (var target in targets)
                {
                    _activeCalls.Remove(target);
                }
            }
        }

        if (timersToDispose is not null)
        {
            foreach (var timer in timersToDispose)
            {
                timer.Dispose();
            }
        }

        if (targets is null)
        {
            return new ValueTask<int>(0);
        }

        return RevokeTargetsAsync(targets, cancellationToken);
    }

    internal RestActiveCall TrackPending()
    {
        var call = new RestActiveCall(this, _activeCalls);
        lock (_activeCalls)
        {
            _activeCalls.Add(call);
        }

        return call;
    }

    internal void RemoveCallLocked(RestActiveCall call) => _activeCalls.Remove(call);

    private static async ValueTask<int> RevokeTargetsAsync(
        List<RestActiveCall> targets,
        CancellationToken cancellationToken
    )
    {
        var tasks = new Task<Exception?>[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            tasks[i] = RevokeOneAsync(targets[i]);
        }

        var errors = await Task.WhenAll(tasks).ConfigureAwait(false);
        SubjectRevocation.ThrowIfAny(
            errors,
            cancellationToken,
            "Revoking matching REST calls was canceled."
        );
        return targets.Count;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every target must be attempted and awaited before any failure is propagated to the caller."
    )]
    private static async Task<Exception?> RevokeOneAsync(RestActiveCall call)
    {
        try
        {
            await call.CancelAuthAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
