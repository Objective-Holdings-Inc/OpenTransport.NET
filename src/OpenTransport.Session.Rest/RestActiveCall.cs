using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Tracks one in-flight authenticated REST call across credential validation, active execution,
/// monotonic expiry enforcement, and subject revocation.
/// </summary>
internal sealed class RestActiveCall : IDisposable
{
    private readonly RestHostOptions _host;
    private readonly object _gate;
    private readonly CancellationTokenSource _authCts = new();
    private int _refCount = 1;
    private bool _active;
    private bool _ended;
    private volatile bool _authEnded;
    private SessionPrincipal? _principal;
    private HashSet<(string Subject, string Issuer)>? _revokedSubjects;
    private TimeProvider? _timeProvider;
    private long _startTimestamp;
    private TimeSpan _expiryDelay;
    private ITimer? _expiryTimer;

    internal RestActiveCall(RestHostOptions host, object gate)
    {
        _host = host;
        _gate = gate;
    }

    internal CancellationToken Token => _authCts.Token;

    internal bool IsAuthEnded => _authEnded;

    internal bool MatchesActiveSubjectLocked(string subject, string issuer) =>
        !_ended && _active && _principal is not null && _principal.MatchesSubject(subject, issuer);

    internal bool TryMarkRevokedOrPendingLocked(
        string subject,
        string issuer,
        out ITimer? timerToDispose
    )
    {
        timerToDispose = null;
        if (_ended)
        {
            return false;
        }

        if (_active)
        {
            if (_principal is not null && _principal.MatchesSubject(subject, issuer))
            {
                _ended = true;
                _authEnded = true;
                _active = false;
                timerToDispose = _expiryTimer;
                _expiryTimer = null;
                Interlocked.Increment(ref _refCount);
                return true;
            }

            return false;
        }

        _revokedSubjects ??= [];
        _revokedSubjects.Add((subject, issuer));
        return false;
    }

    internal bool TryActivate(
        SessionPrincipal principal,
        long startTimestamp,
        TimeSpan expiryDelay,
        TimeProvider timeProvider
    )
    {
        lock (_gate)
        {
            if (
                _ended
                || (
                    _revokedSubjects is not null
                    && _revokedSubjects.Contains((principal.Subject, principal.Issuer))
                )
            )
            {
                _ended = true;
                _authEnded = true;
                _revokedSubjects = null;
                _host.RemoveCallLocked(this);
                return false;
            }

            _principal = principal;
            _revokedSubjects = null;
            _active = true;
            _timeProvider = timeProvider;
            _startTimestamp = startTimestamp;
            _expiryDelay = expiryDelay;
            _expiryTimer = CreateExpiryTimer(timeProvider, expiryDelay);
            return true;
        }
    }

    internal async Task CancelAuthAsync()
    {
        try
        {
            await _authCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    public void Dispose() => End();

    internal void End()
    {
        ITimer? timerToDispose;
        lock (_gate)
        {
            _ended = true;
            _active = false;
            _revokedSubjects = null;
            timerToDispose = _expiryTimer;
            _expiryTimer = null;
            _host.RemoveCallLocked(this);
        }

        timerToDispose?.Dispose();
        Release();
    }

    private void OnExpiryTimer()
    {
        ITimer? timerToDispose = null;
        var cancel = false;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            var remaining = _expiryDelay - _timeProvider!.GetElapsedTime(_startTimestamp);
            if (remaining > TimeSpan.Zero)
            {
                timerToDispose = _expiryTimer;
                _expiryTimer = CreateExpiryTimer(_timeProvider, remaining);
            }
            else
            {
                _ended = true;
                _authEnded = true;
                _active = false;
                timerToDispose = _expiryTimer;
                _expiryTimer = null;
                _host.RemoveCallLocked(this);
                Interlocked.Increment(ref _refCount);
                cancel = true;
            }
        }

        timerToDispose?.Dispose();
        if (cancel)
        {
            _ = CancelExpiryAsync();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Expiry cancellation runs off the timer thread; throwing handler callbacks must be observed and must not crash the process."
    )]
    private async Task CancelExpiryAsync()
    {
        try
        {
            await _authCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Observed so a throwing handler cancellation callback cannot fault the timer thread.
        }
        finally
        {
            Release();
        }
    }

    private ITimer CreateExpiryTimer(TimeProvider timeProvider, TimeSpan remaining)
    {
        var due =
            remaining <= TimeSpan.Zero
                ? TimeSpan.Zero
                : TimeSpan.FromTicks(
                    (remaining.Ticks + TimeSpan.TicksPerMillisecond - 1)
                        / TimeSpan.TicksPerMillisecond
                        * TimeSpan.TicksPerMillisecond
                );
        return timeProvider.CreateTimer(
            static state => ((RestActiveCall)state!).OnExpiryTimer(),
            this,
            due,
            Timeout.InfiniteTimeSpan
        );
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _authCts.Dispose();
        }
    }
}
