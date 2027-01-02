// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>What a write of a response puts on the wire.</summary>
internal enum RestWrite
{
    None = 0,

    /// <summary>A <c>MESSAGE</c> frame of a server stream that goes on.</summary>
    Message = 1,

    /// <summary>The last bytes of a response: a value, a problem, or a terminal frame.</summary>
    Last = 2,
}

/// <summary>
/// One REST request that carried a token (OT-SES-824): its credential, the end of it, and what of the response has been
/// written. Every write of the response passes <see cref="TryBeginWrite"/>, so nothing starts once the call is ending.
/// </summary>
internal sealed class RestCall : IDisposable
{
    private readonly Lock _gate = new();
    private readonly RestHost _host;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _cancel;
    private readonly CancellationTokenSource _finished = new();

    // The validator's own: it is cancelled apart from the handler's, and what its callbacks throw is logged by type.
    private readonly CancellationTokenSource _validation = new();
    private readonly CancellationTokenRegistration _validationOnEnd;
    private Task _validationCancellation = Task.CompletedTask;
    private bool _isValidationCancelled;
    private bool _isFailed;
    private bool _isExpiredOnArrival;
    private readonly TaskCompletionSource _ended = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private SessionPrincipal? _principal;
    private long _acceptedTimestamp;
    private TimeSpan _lifetime;
    private ITimer? _expiryTimer;
    private Task _deadline = Task.CompletedTask;
    private Task _cancellation = Task.CompletedTask;
    private RestWrite _writing;
    private bool _isEnded;
    private bool _isFinished;
    private bool _isRevoked;
    private readonly TaskCompletionSource _answered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal RestCall(
        RestHost host,
        ILogger? logger,
        string operationKey,
        CancellationToken requestAborted
    )
    {
        _host = host;
        _clock = host.Options.TimeProvider;
        Logger = logger;
        OperationKey = operationKey;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        Token = _cancel.Token;
        ValidationToken = _validation.Token;
        // An end of the call, or an abort of the request, cancels a validation still running.
        _validationOnEnd = Token.UnsafeRegister(
            static state => ((RestCall)state!).CancelValidation(),
            this
        );
    }

    /// <summary>Cancelled when the call ends or the request is aborted: the handler's token.</summary>
    internal CancellationToken Token { get; }

    /// <summary>The validator's token.</summary>
    internal CancellationToken ValidationToken { get; }

    /// <summary>Taken from the request while it lives: an abandoned handler outlives it.</summary>
    internal ILogger? Logger { get; }

    internal string OperationKey { get; }

    internal RestHost Host => _host;

    /// <summary>Completes when nothing more of an ended call's response is to be sent, or the call is over.</summary>
    internal Task Answered => _answered.Task;

    internal void MarkAnswered() => _answered.TrySetResult();

    /// <summary>
    /// What an ended call is answered: 401 for a token expired or revoked, 500 when its validation gave no result,
    /// else the host was disposed.
    /// </summary>
    internal Problem EndProblem
    {
        get
        {
            lock (_gate)
            {
                if (_isRevoked || _isExpiredOnArrival || IsExpiredLocked())
                {
                    return ProblemCodes.Unauthenticated;
                }

                return _isFailed ? ProblemCodes.InternalError : ProblemCodes.Unavailable;
            }
        }
    }

    /// <summary>The host's count of revocations when the request arrived.</summary>
    internal long RevocationsAtArrival { get; set; }

    /// <summary>The call's place among those whose token is being validated, kept by the host.</summary>
    internal LinkedListNode<RestCall>? Validating { get; set; }

    /// <summary>The codec of a problem that ends this call: JSON until the media types are chosen.</summary>
    internal SessionCodecKind Codec { get; set; } = SessionCodecKind.Json;

    /// <summary>Completes when the call is to end: its answer is then <see cref="EndProblem"/>.</summary>
    internal Task Ended => _ended.Task;

    /// <summary>Completes <see cref="RestHost.TerminalWriteDeadline"/> after <see cref="Ended"/>.</summary>
    internal Task Deadline
    {
        get
        {
            lock (_gate)
            {
                return _deadline;
            }
        }
    }

    /// <summary>Whether a status has been handed to the server.</summary>
    internal bool StatusSent { get; private set; }

    /// <summary>Whether the response is a server stream that answered 200.</summary>
    internal bool IsStream { get; private set; }

    /// <summary>Whether all of the response has been taken, or the response was aborted.</summary>
    internal bool IsResponseOver { get; private set; }

    /// <summary>Whether a write started and did not finish: nothing can be written after it.</summary>
    internal bool HasUnfinishedWrite
    {
        get
        {
            lock (_gate)
            {
                return _writing != RestWrite.None;
            }
        }
    }

    internal bool IsWritingMessage
    {
        get
        {
            lock (_gate)
            {
                return _writing == RestWrite.Message;
            }
        }
    }

    /// <summary>Whether the call is ending, its expiry judged now and not only when its timer has fired.</summary>
    internal bool IsEnding
    {
        get
        {
            lock (_gate)
            {
                return IsEndingLocked();
            }
        }
    }

    /// <summary>
    /// Commits the validated credential and starts its expiry. <see langword="false"/> when it has no lifetime left, and
    /// the call then ends with the 401 (OT-SES-835), or when the call has already ended.
    /// The host has judged the revocations since the request arrived.
    /// </summary>
    internal bool TryAccept(SessionPrincipal principal, DateTimeOffset expiry)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (!CredentialExpiry.IsLaterThan(expiry, now))
            {
                // Recorded also on a call that disposal is ending: its answer is then the 401.
                _isExpiredOnArrival = true;
                if (!_isFinished && !IsEndingLocked())
                {
                    EndLocked();
                    _ = ReportAsync(_cancellation);
                }

                return false;
            }

            if (_isEnded)
            {
                return false;
            }

            _principal = principal;
            _acceptedTimestamp = _clock.GetTimestamp();
            _lifetime = expiry - now + _host.ExpiryGrace;
            ArmExpiryTimer(_lifetime);
            return true;
        }
    }

    internal bool MatchesActiveSubject(string subject, string issuer)
    {
        lock (_gate)
        {
            return !_isFinished
                && _principal is not null
                && _principal.MatchesSubject(subject, issuer)
                && !IsEndingLocked();
        }
    }

    internal bool TryGetAuthenticatedSubject(
        [NotNullWhen(true)] out string? subject,
        [NotNullWhen(true)] out string? issuer
    )
    {
        lock (_gate)
        {
            if (_isFinished || _principal is null || IsEndingLocked())
            {
                subject = null;
                issuer = null;
                return false;
            }

            subject = _principal.Subject;
            issuer = _principal.Issuer;
            return true;
        }
    }

    /// <summary>
    /// The validator named a subject that was revoked while it ran: the call ends with the 401 (OT-SES-824).
    /// </summary>
    internal void EndRevoked()
    {
        lock (_gate)
        {
            _isRevoked = true;
            if (!_isFinished && !IsEndingLocked())
            {
                EndLocked();
                _ = ReportAsync(_cancellation);
            }
        }
    }

    /// <summary>
    /// The validation gave no result: the call ends with 500, its write bounded like any end (OT-SES-835).
    /// </summary>
    internal void Fail()
    {
        lock (_gate)
        {
            if (!_isFinished && !IsEndingLocked())
            {
                _isFailed = true;
                EndLocked();
                _ = ReportAsync(_cancellation);
            }
        }
    }

    /// <summary>Cancels the validator's token, once. A callback of it that throws is logged.</summary>
    internal void CancelValidation()
    {
        Task cancellation;
        lock (_gate)
        {
            if (_isFinished || _isValidationCancelled)
            {
                return;
            }

            _isValidationCancelled = true;
            cancellation = _validationCancellation = _validation.CancelAsync();
        }

        _ = ReportValidationAsync(cancellation);
    }

    /// <summary>The validator gave its result: nothing cancels its token any more.</summary>
    internal void ValidationReturned() => _validationOnEnd.Dispose();

    /// <summary>Ends the call when it matches, returning the cancellation of its handler.</summary>
    internal Task? TryRevoke(string subject, string issuer)
    {
        lock (_gate)
        {
            if (_isFinished || _principal is null || !_principal.MatchesSubject(subject, issuer))
            {
                return null;
            }

            var wasEnding = IsEndingLocked();
            // Also of a call that disposal is ending: its answer is then the 401.
            _isRevoked = true;
            if (wasEnding)
            {
                return null;
            }

            EndLocked();
            return _cancellation;
        }
    }

    /// <summary>Ends the call because its host is disposed. A failure of a cancellation callback is logged.</summary>
    internal void EndForDisposal()
    {
        lock (_gate)
        {
            if (!_isFinished && !IsEndingLocked())
            {
                EndLocked();
                _ = ReportAsync(_cancellation);
            }
        }
    }

    /// <summary>
    /// Waits for the handler's cancellation and returns what failed. A failure that comes after the caller stopped
    /// waiting is logged.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The revoker throws every failure once all of them are in."
    )]
    internal async Task<Exception?> WaitForCancellationAsync(
        Task cancellation,
        CancellationToken stopWaiting
    )
    {
        try
        {
            await cancellation.WaitAsync(stopWaiting).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException ex) when (!cancellation.IsCompleted)
        {
            _ = ReportAsync(cancellation);
            return ex;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Whether a write may start: not once the call is ending. A write that started is paired with
    /// <see cref="EndWrite"/>.
    /// </summary>
    internal bool TryBeginWrite(RestWrite write, bool stream)
    {
        lock (_gate)
        {
            if (IsEndingLocked())
            {
                return false;
            }

            _writing = write;
            StatusSent = true;
            IsStream |= stream;
            return true;
        }
    }

    internal void EndWrite(bool responseOver)
    {
        lock (_gate)
        {
            _writing = RestWrite.None;
            IsResponseOver |= responseOver;
        }
    }

    /// <summary>Drops the call from the host and stops its timers. The handler may still be running.</summary>
    public void Dispose()
    {
        _validationOnEnd.Dispose();
        Task cancellation;
        lock (_gate)
        {
            _isFinished = true;
            _expiryTimer?.Dispose();
            cancellation = _cancellation;
        }

        _host.Forget(this);
        _answered.TrySetResult();
        _finished.Cancel();
        _finished.Dispose();
        _ = DisposeAfterAsync(cancellation);
    }

    private async Task DisposeAfterAsync(Task cancellation)
    {
        // A callback that threw is reported by whoever ended the call.
        await cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _cancel.Dispose();
        await _validationCancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _validation.Dispose();
    }

    private bool IsEndingLocked()
    {
        if (!_isEnded && !_isFinished && IsExpiredLocked())
        {
            EndLocked();
            _ = ReportAsync(_cancellation);
        }

        return _isEnded;
    }

    private bool IsExpiredLocked() =>
        _principal is not null && _clock.GetElapsedTime(_acceptedTimestamp) >= _lifetime;

    private void EndLocked()
    {
        _isEnded = true;
        _expiryTimer?.Dispose();
        _deadline = Task.Delay(_host.TerminalWriteDeadline, _clock, _finished.Token);
        // Does not run the handler's callbacks on this thread, which holds the gate.
        // Ended first: a handler that sees the cancellation belongs to a call that has ended.
        _ended.TrySetResult();
        _host.BetweenEndSteps?.Invoke(this);
        _cancellation = _cancel.CancelAsync();
    }

    // A timer that is early waits again.
    private void ArmExpiryTimer(TimeSpan due) =>
        _expiryTimer = _clock.CreateTimer(
            static state => ((RestCall)state!).OnExpiry(),
            this,
            CredentialBounds.TimerWait(due),
            Timeout.InfiniteTimeSpan
        );

    private void OnExpiry()
    {
        lock (_gate)
        {
            if (_isEnded || _isFinished)
            {
                return;
            }

            var left = _lifetime - _clock.GetElapsedTime(_acceptedTimestamp);
            if (left > TimeSpan.Zero)
            {
                _expiryTimer?.Dispose();
                ArmExpiryTimer(left);
                return;
            }

            _ = IsEndingLocked();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing cancellation callback of a handler is logged: an expiry has no caller to give it to."
    )]
    private async Task ReportAsync(Task cancellation)
    {
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Logger is { } logger)
            {
                RestLog.UnhandledException(logger, OperationKey, ex);
            }
        }
    }

    // The type only: a validator's message can quote the token.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing cancellation callback of a validator is logged: nothing waits for it."
    )]
    private async Task ReportValidationAsync(Task cancellation)
    {
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Logger is { } logger)
            {
                RestLog.CredentialValidationFailed(
                    logger,
                    OperationKey,
                    ex.GetType().FullName ?? ex.GetType().Name
                );
            }
        }
    }
}
