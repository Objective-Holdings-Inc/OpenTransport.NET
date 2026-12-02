using System;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>The server options of spec/session.md section 4.5 (informative) and section 12.</summary>
public sealed class SessionOptions
{
    /// <summary>The clock the handshake, expiry and refresh rate limits use. Tests inject a controllable provider.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The cap of OT-SES-224, default one hour. A token without an expiry gets this lifetime from accept.</summary>
    public TimeSpan MaximumCredentialLifetime { get; init; } =
        TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours);

    /// <summary>
    /// The grace of OT-SES-225 after the credential's expiry, default five seconds, at most thirty. A value above the
    /// ceiling throws; the library does not cap it silently.
    /// </summary>
    public TimeSpan ExpiryGrace { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds);

    /// <summary>The handshake wait of OT-SES-222, default ten seconds.</summary>
    public TimeSpan HandshakeTimeout { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds);

    /// <summary>
    /// Seconds a stream reset may wait for the local abort to finish disposing the transport stream.
    /// The specification does not set this. The abort itself is immediate (OT-SES-500); this only bounds
    /// the dispose that follows it. Default <see cref="DefaultStreamResetDisposeSeconds"/>.
    /// </summary>
    public const int DefaultStreamResetDisposeSeconds = 5;

    /// <summary>
    /// How long disposal of an aborted stream may wait. Zero or less throws. The library does not pick a
    /// specification limit: none exists.
    /// </summary>
    public TimeSpan StreamResetDisposeTimeout { get; init; } =
        TimeSpan.FromSeconds(DefaultStreamResetDisposeSeconds);

    /// <summary>After <c>DRAIN</c>, how long open streams may run before the session closes <c>going-away</c>.</summary>
    public TimeSpan DrainDeadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The re-judge deadline of OT-SES-259, default five seconds, greater than zero and at most thirty.
    /// A value outside that range throws; the library does not cap it silently. When the deadline passes,
    /// the server resets the stream <c>internal-error</c> and writes no <c>PROBLEM</c>.
    /// </summary>
    public TimeSpan RejudgeDeadline { get; init; } =
        TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds);

    /// <summary>Check 5 of OT-SES-252. Default: a newer <c>iat</c> when both credentials have one.</summary>
    public IRefreshPolicy RefreshPolicy { get; init; } = DefaultRefreshPolicy.Instance;

    /// <summary>
    /// When <see langword="true"/>, a null <c>AUTHENTICATE</c> token is accepted as anonymous (OT-SES-226). Format 1.0
    /// of the catalog marks no operation anonymous; this slice defaults to false and refuses a null token as a bad token.
    /// </summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>Raised after an accepted <c>REFRESH</c> (informative <c>onCredentialRefreshed</c>).</summary>
    public Action<SessionPrincipal>? OnCredentialRefreshed { get; init; }

    /// <summary>
    /// When set, the server waits for this task after it has judged <c>AUTHENTICATE</c> and before it writes
    /// <c>AUTHENTICATED</c>. Tests use it for OT-SES-223 (a stream that arrives before readiness).
    /// </summary>
    public Task? HoldAuthentication { get; init; }

    /// <summary>Throws when a value is outside the specification's ceiling.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The grace is negative or above 30 s, the re-judge deadline is not greater than zero and at most 30 s,
    /// a lifetime is not positive, or the stream-reset dispose bound is not positive.
    /// </exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(RefreshPolicy);
        if (
            ExpiryGrace < TimeSpan.Zero
            || ExpiryGrace > TimeSpan.FromSeconds(SessionLimits.ExpiryGraceCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(ExpiryGrace),
                ExpiryGrace,
                "expiryGrace is at most 30 seconds (OT-SES-225)."
            );
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            MaximumCredentialLifetime,
            TimeSpan.Zero
        );
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(HandshakeTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            StreamResetDisposeTimeout,
            TimeSpan.Zero
        );
        if (
            RejudgeDeadline <= TimeSpan.Zero
            || RejudgeDeadline > TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(RejudgeDeadline),
                RejudgeDeadline,
                "rejudgeDeadline is greater than zero and at most 30 seconds (OT-SES-259)."
            );
        }

        if (DrainDeadline < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DrainDeadline));
        }
    }
}

/// <summary>The client options of OT-SES-258 and appendix A.</summary>
public sealed class SessionClientOptions
{
    /// <summary>The clock the refresh schedule uses.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Whether the client sends <c>REFRESH</c> by itself. Default true (appendix A <c>enableAutoRefresh</c>).</summary>
    public bool EnableAutoRefresh { get; init; } = true;

    /// <summary>The margin of OT-SES-258, default five minutes.</summary>
    public TimeSpan RefreshBeforeExpiration { get; init; } =
        TimeSpan.FromMinutes(SessionLimits.RefreshBeforeExpirationMinutes);

    /// <summary>The catalog version the client writes in <c>HELLO</c>.</summary>
    public required string CatalogVersion { get; init; }
}
