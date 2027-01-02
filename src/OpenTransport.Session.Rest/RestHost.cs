// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// The REST host of one service: what its routes are mapped with, and the authenticated calls they are serving.
/// A call that carried a token ends when the token's expiry plus <see cref="ExpiryGrace"/> has passed, or when
/// <see cref="RevokeBySubjectAsync"/> revokes its subject (OT-SES-824). A request without an
/// <c>Authorization</c> header is anonymous: nothing ends it and it is never counted.
/// </summary>
public sealed class RestHost : IAsyncDisposable, IOpenTransportRevocationTarget
{
    private readonly HashSet<RestCall> _calls = [];

    // The calls whose token is being validated, oldest first, and the subjects revoked since the oldest of them
    // arrived, each once with its last revocation: one record for all of them. Both under the lock on _calls.
    private readonly LinkedList<RestCall> _validating = [];
    private readonly Dictionary<(string Subject, string Issuer), long> _revoked = [];
    private long _revocations;
    private IDisposable? _revocationAttachment;
    private SubjectRevoker? _attachedRevoker;
    private long _recoveryGeneration;
    private Task? _disposal;

    private RestHost(
        RestHostOptions options,
        TimeSpan maximumCredentialLifetime,
        TimeSpan expiryGrace,
        TimeSpan terminalWriteDeadline,
        TimeSpan credentialValidationDeadline
    )
    {
        Options = options;
        MaximumCredentialLifetime = maximumCredentialLifetime;
        ExpiryGrace = expiryGrace;
        TerminalWriteDeadline = terminalWriteDeadline;
        CredentialValidationDeadline = credentialValidationDeadline;
    }

    /// <summary>
    /// The cap of OT-SES-224 on a token's lifetime from the moment the server accepted it. A token without an expiry
    /// gets this lifetime.
    /// </summary>
    public TimeSpan MaximumCredentialLifetime { get; }

    /// <summary>The grace of OT-SES-225 after the credential's expiry.</summary>
    public TimeSpan ExpiryGrace { get; }

    /// <summary>
    /// The deadline of OT-SES-824 for the end of an ended call, counted from the decision to end it. It includes the
    /// wait for the handler and for the writes.
    /// </summary>
    public TimeSpan TerminalWriteDeadline { get; }

    /// <summary>
    /// The longest the validation of a request's credential may take, counted from the call of the validator
    /// (OT-SES-835). Past it, or when the validator throws, the request is answered 500 <c>internal-error</c>, the
    /// validator's token is cancelled and a result that arrives later is discarded. The 500 is aborted when it is not
    /// taken within <see cref="TerminalWriteDeadline"/>. A revocation names a subject, so it applies once the
    /// validator has returned that subject: the answer is then 401.
    /// </summary>
    public TimeSpan CredentialValidationDeadline { get; }

    /// <summary>Starts the REST host of one service.</summary>
    /// <param name="options">
    /// The origins, validator, clock and limits of the service. Its <see cref="RestHostOptions.TimeProvider"/> also
    /// times the expiry and the terminal write deadline of a call.
    /// </param>
    /// <param name="maximumCredentialLifetime">
    /// <see cref="MaximumCredentialLifetime"/>: at least 30 seconds and at most 24 hours, default one hour.
    /// </param>
    /// <param name="expiryGrace"><see cref="ExpiryGrace"/>: from zero to thirty seconds, default five.</param>
    /// <param name="terminalWriteDeadline">
    /// <see cref="TerminalWriteDeadline"/>: greater than zero and at most thirty seconds, default five.
    /// </param>
    /// <param name="credentialValidationDeadline">
    /// <see cref="CredentialValidationDeadline"/>: greater than zero and at most thirty seconds, default ten.
    /// </param>
    /// <returns>The host to map the service's routes with.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A time is outside its range.</exception>
    public static RestHost Start(
        RestHostOptions options,
        TimeSpan? maximumCredentialLifetime = null,
        TimeSpan? expiryGrace = null,
        TimeSpan? terminalWriteDeadline = null,
        TimeSpan? credentialValidationDeadline = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        var lifetime =
            maximumCredentialLifetime
            ?? TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeHours);
        var grace = expiryGrace ?? TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds);
        var deadline =
            terminalWriteDeadline
            ?? TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        var validationDeadline =
            credentialValidationDeadline
            ?? TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineSeconds);
        CredentialBounds.CheckMaximumCredentialLifetime(
            lifetime,
            nameof(maximumCredentialLifetime)
        );
        CredentialBounds.CheckExpiryGrace(grace, nameof(expiryGrace));
        CredentialBounds.CheckTerminalWriteDeadline(deadline, nameof(terminalWriteDeadline));
        CredentialBounds.CheckCredentialValidationDeadline(
            validationDeadline,
            nameof(credentialValidationDeadline)
        );
        return new RestHost(options, lifetime, grace, deadline, validationDeadline);
    }

    internal RestHostOptions Options { get; }

    /// <summary>Tests run code between the two steps that end a call. Production leaves it null.</summary>
    internal Action<RestCall>? BetweenEndSteps { get; set; }

    /// <summary>The revocations kept for the calls whose token is still being validated.</summary>
    internal int PendingRevocations
    {
        get
        {
            lock (_calls)
            {
                return _revoked.Count;
            }
        }
    }

    /// <summary>Authenticated calls still referenced because they have not finished.</summary>
    internal int TrackedCalls
    {
        get
        {
            lock (_calls)
            {
                return _calls.Count;
            }
        }
    }

    /// <summary>
    /// Counts the authenticated calls on this host whose principal matches <paramref name="subject"/> and
    /// <paramref name="issuer"/> (ordinal, OT-SES-252). Host-local only. Anonymous calls never match. Calls that are
    /// ending or finished, and calls whose token is still being validated, are excluded.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <returns>The number of matching active calls.</returns>
    public int CountBySubject(string subject, string issuer)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        var count = 0;
        lock (_calls)
        {
            foreach (var call in _calls)
            {
                if (call.MatchesActiveSubject(subject, issuer))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Ends every authenticated call on this host whose principal matches <paramref name="subject"/> and
    /// <paramref name="issuer"/> (OT-SES-824): a call without a status is answered 401 <c>unauthenticated</c>, a
    /// server stream ends with that <c>PROBLEM</c>, and the handler is cancelled. Host-local only; anonymous calls
    /// never match. Record the revocation in the credential validator store before calling this method so new
    /// requests are refused; a call whose token is being validated during this call is refused if its principal
    /// matches. All matching calls are marked before this method awaits anything. It does not wait for their
    /// handlers or responses, so a handler may call it for its own subject.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <param name="cancellationToken">Cancels the wait for the handlers' cancellation; marked calls still end.</param>
    /// <returns>The number of matching active calls marked ending.</returns>
    /// <remarks>
    /// Every call is marked whatever happens. A failure of a callback that a handler registered on its cancellation
    /// token is rethrown, several as an <see cref="AggregateException"/>; one that comes after
    /// <paramref name="cancellationToken"/> stopped the wait is logged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> or <paramref name="issuer"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    /// <exception cref="AggregateException">Cancellation callbacks threw.</exception>
    public ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        List<(RestCall Call, Task Cancellation)>? ended = null;
        lock (_calls)
        {
            if (_validating.Count > 0)
            {
                _revoked[(subject, issuer)] = ++_revocations;
            }

            foreach (var call in _calls)
            {
                if (call.TryRevoke(subject, issuer) is { } cancellation)
                {
                    ended ??= [];
                    ended.Add((call, cancellation));
                }
            }
        }

        return ended is null ? ValueTask.FromResult(0) : AwaitAsync(ended, cancellationToken);

        static async ValueTask<int> AwaitAsync(
            List<(RestCall Call, Task Cancellation)> ended,
            CancellationToken token
        )
        {
            var waits = new Task<Exception?>[ended.Count];
            for (var i = 0; i < waits.Length; i++)
            {
                waits[i] = ended[i].Call.WaitForCancellationAsync(ended[i].Cancellation, token);
            }

            SubjectRevocation.ThrowIfAny(await Task.WhenAll(waits).ConfigureAwait(false), token);
            return ended.Count;
        }
    }

    /// <inheritdoc />
    public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Interlocked.Increment(ref _recoveryGeneration);
        lock (_calls)
        {
            foreach (var call in _calls)
            {
                if (call.TryGetAuthenticatedSubject(out var subject, out var issuer))
                {
                    destination.Add((subject, issuer));
                }
            }
        }
    }

    internal void AttachSubjectRevoker(SubjectRevoker revoker)
    {
        ArgumentNullException.ThrowIfNull(revoker);
        lock (_calls)
        {
            if (_disposal is not null)
            {
                return;
            }

            if (_revocationAttachment is not null)
            {
                if (!ReferenceEquals(Volatile.Read(ref _attachedRevoker), revoker))
                {
                    throw new InvalidOperationException(
                        "This host is already attached to a different SubjectRevoker."
                    );
                }

                return;
            }
        }

        var genBefore = Volatile.Read(ref _recoveryGeneration);
        var created = revoker.Attach(this);
        try
        {
            lock (_calls)
            {
                if (_disposal is not null)
                {
                    return;
                }

                if (_revocationAttachment is null)
                {
                    _revocationAttachment = created;
                    Volatile.Write(ref _attachedRevoker, revoker);
                    created = null;
                }
                else if (!ReferenceEquals(Volatile.Read(ref _attachedRevoker), revoker))
                {
                    throw new InvalidOperationException(
                        "This host is already attached to a different SubjectRevoker."
                    );
                }
            }
        }
        finally
        {
            created?.Dispose();
        }

        if (Volatile.Read(ref _recoveryGeneration) != genBefore)
        {
            revoker.RequestRecovery();
        }
    }

    /// <summary>Captures the host recovery generation before credential validation (#251 B3).</summary>
    internal long CaptureRecoveryGeneration() => Volatile.Read(ref _recoveryGeneration);

    /// <summary>
    /// Schedules R7 recovery when validation committed after a collect pass that missed this call.
    /// </summary>
    internal void NotifyAuthRaceIfNeeded(long generationAtValidateStart)
    {
        if (Volatile.Read(ref _recoveryGeneration) == generationAtValidateStart)
        {
            return;
        }

        Volatile.Read(ref _attachedRevoker)?.RequestRecovery();
    }

    /// <summary>Whether <see cref="DisposeAsync"/> has been called: the host takes no new call.</summary>
    internal bool IsDisposed
    {
        get
        {
            lock (_calls)
            {
                return _disposal is not null;
            }
        }
    }

    /// <summary>
    /// Ends every authenticated call of this host, and takes no new call: a request that arrives afterwards, anonymous
    /// or not, is answered 503 <c>unavailable</c> once its credential has been judged. A tracked call without a status
    /// is answered 503 <c>unavailable</c>, a server stream ends with that <c>PROBLEM</c>, a response already being
    /// written may complete, the end bounded by <see cref="TerminalWriteDeadline"/>; one whose token expired or was revoked is
    /// answered 401 as ever. The deadline can apply twice: a handler that has not returned by it is abandoned, and the
    /// 503 then has one further deadline to be taken (OT-SES-824). Anonymous calls already running are not tracked and
    /// go on.
    /// </summary>
    /// <returns>
    /// A task that completes when the ended calls are answered. It does not wait for a handler that ignores its
    /// cancellation.
    /// </returns>
    public ValueTask DisposeAsync()
    {
        Task disposal;
        IDisposable? attachment;
        lock (_calls)
        {
            attachment = _revocationAttachment;
            _revocationAttachment = null;
            Volatile.Write(ref _attachedRevoker, null);
            if (_disposal is null)
            {
                var answered = new List<Task>(_calls.Count);
                foreach (var call in _calls)
                {
                    call.EndForDisposal();
                    answered.Add(call.Answered);
                }

                _disposal = Task.WhenAll(answered);
            }

            disposal = _disposal;
        }

        attachment?.Dispose();
        return new ValueTask(disposal);
    }

    internal void Track(RestCall call)
    {
        lock (_calls)
        {
            call.RevocationsAtArrival = _revocations;
            call.Validating = _validating.AddLast(call);
            _calls.Add(call);
        }
    }

    /// <summary>
    /// Commits the validated credential of <paramref name="call"/>, unless its subject was revoked since it arrived.
    /// </summary>
    internal bool TryAccept(RestCall call, SessionPrincipal principal, DateTimeOffset expiry)
    {
        lock (_calls)
        {
            var revoked =
                _revoked.TryGetValue((principal.Subject, principal.Issuer), out var last)
                && last > call.RevocationsAtArrival;
            EndValidationLocked(call);
            if (revoked)
            {
                call.EndRevoked();
                return false;
            }

            return call.TryAccept(principal, expiry);
        }
    }

    internal void Forget(RestCall call)
    {
        lock (_calls)
        {
            EndValidationLocked(call);
            _calls.Remove(call);
        }
    }

    // Drops the revocations that no call still being validated had arrived before.
    private void EndValidationLocked(RestCall call)
    {
        if (call.Validating is not { } node)
        {
            return;
        }

        var wasOldest = node == _validating.First;
        _validating.Remove(node);
        call.Validating = null;
        if (_validating.First is not { } oldest)
        {
            _revoked.Clear();
        }
        else if (wasOldest)
        {
            foreach (var (subject, last) in _revoked)
            {
                if (last <= oldest.Value.RevocationsAtArrival)
                {
                    _revoked.Remove(subject);
                }
            }
        }
    }
}
