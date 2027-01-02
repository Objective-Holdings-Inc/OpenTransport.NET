// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// Application-supplied check used after a revocation backplane gap (#251 R7). Returning
/// <see langword="true"/> means the subject is revoked and must be closed locally.
/// </summary>
/// <param name="subject">The principal subject (ordinal).</param>
/// <param name="issuer">The principal issuer (ordinal).</param>
/// <param name="cancellationToken">Cancels the check.</param>
/// <returns><see langword="true"/> when the subject is revoked.</returns>
public delegate ValueTask<bool> SubjectRevocationCheck(
    string subject,
    string issuer,
    CancellationToken cancellationToken
);

/// <summary>
/// Cross-server subject revocation over the dedicated backplane revocation channel (#251 R6/R7).
/// Closes local attached hosts first, then publishes. On <see cref="IOpenTransportBackplaneSubscriber.OnReconnected"/>
/// or an unreadable/oversized revocation envelope, runs recovery via the required
/// <see cref="SubjectRevocationCheck"/> off the delivery loop. Remote revocation envelopes are drained
/// through a bounded deduplicating queue (cap 4,096) by a single async worker.
/// </summary>
public sealed class SubjectRevoker : ISubjectRevoker, IAsyncDisposable
{
    internal const int MAX_PENDING_REVOCATIONS = 4096;

    private readonly IOpenTransportBackplane _backplane;
    private readonly SubjectRevocationCheck _isRevokedAsync;
    private readonly BackplaneSubscriber _subscriber;
    private readonly object _gate = new();
    private readonly Dictionary<IOpenTransportRevocationTarget, int> _hosts = new(
        ReferenceEqualityComparer.Instance
    );
    private readonly Queue<(string Subject, string Issuer)> _pendingRevocations = new();
    private readonly HashSet<(string Subject, string Issuer)> _pendingRevocationKeys = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private TaskCompletionSource _workAvailable = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private IAsyncDisposable? _subscription;
    private Task? _subscribeTask;
    private Task? _workerTask;
    private Task? _disposeSubscriptionTask;
    private bool _disposed;
    private bool _recoveryRequested;
    private bool _workerStarted;

    /// <summary>Distinct attached hosts (reference-counted registrations collapse to one entry).</summary>
    internal int AttachedHostCount
    {
        get
        {
            lock (_gate)
            {
                return _hosts.Count;
            }
        }
    }

    /// <summary>
    /// Creates a revoker that publishes and recovers over <paramref name="backplane"/> using
    /// <paramref name="isRevokedAsync"/> after a gap.
    /// </summary>
    /// <param name="backplane">The shared server-to-server backplane.</param>
    /// <param name="isRevokedAsync">
    /// Required application callback; refused when <see langword="null"/> (#251 R7).
    /// </param>
    public SubjectRevoker(IOpenTransportBackplane backplane, SubjectRevocationCheck isRevokedAsync)
    {
        ArgumentNullException.ThrowIfNull(backplane);
        ArgumentNullException.ThrowIfNull(isRevokedAsync);
        _backplane = backplane;
        _isRevokedAsync = isRevokedAsync;
        _subscriber = new BackplaneSubscriber(this);
    }

    /// <summary>
    /// Raised off the delivery loop when recovery's revocation check throws (other than shutdown
    /// cancellation). Subjects and issuers are never passed to this event.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Matches HubContext<THub>.DeliveryFailed and the event style of SessionClient."
    )]
    public event Action<Exception>? RecoveryFailed;

    /// <summary>
    /// Attaches <paramref name="host"/> so local and remote revocations cover it. Duplicate attachments
    /// of the same host are reference-counted: the host is invoked once until every registration is
    /// disposed. Dispose the returned registration to detach; hosts that attach automatically also
    /// detach on host dispose.
    /// </summary>
    /// <param name="host">A WebSocket, WebTransport, or REST host (or test double).</param>
    /// <returns>A registration that removes <paramref name="host"/> when disposed.</returns>
    public IDisposable Attach(IOpenTransportRevocationTarget host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _hosts[host] = _hosts.TryGetValue(host, out var count) ? count + 1 : 1;
        }

        return new HostRegistration(this, host);
    }

    /// <summary>
    /// Idempotently subscribes to the revocation backplane channel. Thread-safe; a dispose that races
    /// an in-flight subscribe tears the subscription down (mirrors <see cref="HubContext{THub}"/>).
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the subscription to become live.</param>
    public ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource? startTcs = null;
        Task subscribeTask;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureWorkerLocked();
            if (_subscription is not null)
            {
                return default;
            }

            if (_subscribeTask is null)
            {
                startTcs = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _subscribeTask = startTcs.Task;
            }

            subscribeTask = _subscribeTask;
        }

        if (startTcs is not null)
        {
            _ = SubscribeCoreAsync(startTcs);
        }

        return new ValueTask(subscribeTask.WaitAsync(cancellationToken));
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Local host faults must not skip backplane publish; failures are aggregated for the caller."
    )]
    public async ValueTask RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        var envelope = new ArrayBufferWriter<byte>();
        var reason = BackplaneCodec.WriteRevocationEnvelope(envelope, subject, issuer);
        if (reason != WireReason.None)
        {
            throw new WireEncodeException(reason);
        }

        if (envelope.WrittenCount > BackplaneCodec.MAX_REVOCATION_ENVELOPE_BYTES)
        {
            throw new InvalidOperationException(
                $"The encoded revocation envelope exceeds {BackplaneCodec.MAX_REVOCATION_ENVELOPE_BYTES} bytes."
            );
        }

        Exception? localFailure = null;
        try
        {
            await RevokeLocalAsync(subject, issuer, throwIfDisposed: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            localFailure = ex;
        }

        Exception? publishFailure = null;
        try
        {
            await _backplane
                .PublishAsync(
                    BackplaneCodec.REVOCATION_CHANNEL,
                    envelope.WrittenMemory,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException oce) when (cancellationToken.IsCancellationRequested)
        {
            if (localFailure is not null)
            {
                throw new AggregateException(localFailure, oce);
            }

            throw;
        }
        catch (Exception ex)
        {
            publishFailure = ex;
        }

        if (localFailure is null && publishFailure is null)
        {
            return;
        }

        if (localFailure is not null && publishFailure is not null)
        {
            throw new AggregateException(localFailure, publishFailure);
        }

        ExceptionDispatchInfo.Throw(localFailure ?? publishFailure!);
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A stale in-flight subscribe fault was already delivered to StartAsync callers and must not fail DisposeAsync."
    )]
    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable? subscription;
        Task? subscribeTask;
        Task? workerTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            subscription = _subscription;
            _subscription = null;
            subscribeTask = _subscribeTask;
            _subscribeTask = null;
            workerTask = _workerTask;
            _hosts.Clear();
            _pendingRevocations.Clear();
            _pendingRevocationKeys.Clear();
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);
        SignalWorker();

        try
        {
            if (subscription is not null)
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            else if (subscribeTask is not null)
            {
                try
                {
                    await subscribeTask.ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Dispose raced StartAsync; the ObjectDisposedException was delivered to waiters.
                }
                catch (Exception)
                {
                    // Observed during teardown; StartAsync callers already received the exception.
                }

                // SubscribeCoreAsync assigns _disposeSubscriptionTask before completing tcs on the
                // disposeNow path; read it only after subscribeTask finishes so teardown is awaited.
                Task? disposeSubscriptionTask;
                lock (_gate)
                {
                    disposeSubscriptionTask = _disposeSubscriptionTask;
                    _disposeSubscriptionTask = null;
                }

                if (disposeSubscriptionTask is not null)
                {
                    await disposeSubscriptionTask.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (workerTask is not null)
            {
                await workerTask.ConfigureAwait(false);
            }

            _disposeCts.Dispose();
        }
    }

    /// <summary>
    /// Schedules an R7 recovery pass. Used by attached hosts after a mid-validation race with
    /// <see cref="IOpenTransportRevocationTarget.CollectActiveSubjects"/> and by the backplane
    /// subscriber when a gap or corrupt envelope is observed. No-ops after dispose.
    /// </summary>
    internal void RequestRecovery()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _recoveryRequested = true;
            EnsureWorkerLocked();
        }

        SignalWorker();
    }

    private void Detach(IOpenTransportRevocationTarget host)
    {
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var count))
            {
                return;
            }

            if (count <= 1)
            {
                _hosts.Remove(host);
            }
            else
            {
                _hosts[host] = count - 1;
            }
        }
    }

    private void EnsureWorkerLocked()
    {
        if (_workerStarted)
        {
            return;
        }

        _workerStarted = true;
        _workerTask = Task.Run(RunWorkerAsync);
    }

    private void SignalWorker()
    {
        TaskCompletionSource pulse;
        lock (_gate)
        {
            pulse = _workAvailable;
        }

        pulse.TrySetResult();
    }

    private async Task RunWorkerAsync()
    {
        var token = _disposeCts.Token;
        while (!token.IsCancellationRequested)
        {
            Task pulse;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                pulse = _workAvailable.Task;
            }

            try
            {
                await pulse.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            await DrainWorkAsync(token).ConfigureAwait(false);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Worker loop must not crash; faults are reported via RecoveryFailed."
    )]
    private async Task DrainWorkAsync(CancellationToken token)
    {
        while (true)
        {
            (string Subject, string Issuer)? next = null;
            var runRecovery = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (_recoveryRequested)
                {
                    _recoveryRequested = false;
                    runRecovery = true;
                }
                else if (_pendingRevocations.Count > 0)
                {
                    var item = _pendingRevocations.Dequeue();
                    _pendingRevocationKeys.Remove(item);
                    next = item;
                }
                else
                {
                    if (_workAvailable.Task.IsCompleted)
                    {
                        _workAvailable = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                    }

                    return;
                }
            }

            if (next is { } revoke)
            {
                try
                {
                    await RevokeLocalAsync(
                            revoke.Subject,
                            revoke.Issuer,
                            throwIfDisposed: false,
                            token
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    ReportRecoveryFailure(ex);
                }

                continue;
            }

            if (runRecovery)
            {
                try
                {
                    await RecoverPassAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    ReportRecoveryFailure(ex);
                }
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any subscribe failure must clear the cached task and surface to waiters through the TaskCompletionSource so later calls can retry."
    )]
    private async Task SubscribeCoreAsync(TaskCompletionSource tcs)
    {
        IAsyncDisposable subscription;
        try
        {
            subscription = await _backplane
                .SubscribeAsync(BackplaneCodec.REVOCATION_CHANNEL, _subscriber, _disposeCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_subscribeTask, tcs.Task))
                {
                    _subscribeTask = null;
                }
            }

            tcs.TrySetException(ex);
            _ = tcs.Task.Exception;
            return;
        }

        var disposeNow = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposeNow = true;
            }
            else
            {
                _subscription = subscription;
            }
        }

        if (disposeNow)
        {
            // Start teardown outside _gate so subscription.DisposeAsync's synchronous prelude never
            // runs while holding the lock; publish the task under the gate before completing
            // StartAsync waiters so DisposeAsync can await it (and its faults) after subscribeTask.
            var disposeSubscription = DisposeSubscriptionAsync(subscription);
            lock (_gate)
            {
                _disposeSubscriptionTask = disposeSubscription;
            }

            tcs.TrySetException(new ObjectDisposedException(nameof(SubjectRevoker)));
            _ = tcs.Task.Exception;
            return;
        }

        tcs.TrySetResult();
    }

    private static async Task DisposeSubscriptionAsync(IAsyncDisposable subscription) =>
        await subscription.DisposeAsync().ConfigureAwait(false);

    private void OnMessage(ReadOnlyMemory<byte> message)
    {
        if (
            !BackplaneCodec.TryReadRevocationEnvelope(message.Span, out var subject, out var issuer)
        )
        {
            // Unreadable or oversized: treat as a lost message and recover (#251 design).
            RequestRecovery();
            return;
        }

        EnqueueRemoteRevocation(subject, issuer);
    }

    private void OnReconnected() => RequestRecovery();

    private void EnqueueRemoteRevocation(string subject, string issuer)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            EnsureWorkerLocked();
            var key = (subject, issuer);
            if (_pendingRevocationKeys.Contains(key))
            {
                return;
            }

            if (_pendingRevocations.Count >= MAX_PENDING_REVOCATIONS)
            {
                _pendingRevocations.Clear();
                _pendingRevocationKeys.Clear();
                _recoveryRequested = true;
            }
            else
            {
                _pendingRevocationKeys.Add(key);
                _pendingRevocations.Enqueue(key);
            }
        }

        SignalWorker();
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing isRevokedAsync, CollectActiveSubjects, or local revoke must fail closed per subject, report RecoveryFailed, and keep checking remaining subjects."
    )]
    private async Task RecoverPassAsync(CancellationToken cancellationToken)
    {
        IOpenTransportRevocationTarget[] hosts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            hosts = SnapshotHostsLocked();
        }

        if (hosts.Length == 0)
        {
            return;
        }

        var subjects = new HashSet<(string Subject, string Issuer)>();
        foreach (var host in hosts)
        {
            try
            {
                host.CollectActiveSubjects(subjects);
            }
            catch (Exception ex)
            {
                ReportRecoveryFailure(ex);
            }
        }

        foreach (var (subject, issuer) in subjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool revoked;
            try
            {
                revoked = await _isRevokedAsync(subject, issuer, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Fail closed for the subject whose check threw; keep checking the rest (#251 R7).
                ReportRecoveryFailure(ex);
                try
                {
                    await RevokeLocalAsync(
                            subject,
                            issuer,
                            throwIfDisposed: false,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception revokeEx)
                {
                    ReportRecoveryFailure(revokeEx);
                }

                continue;
            }

            if (!revoked)
            {
                continue;
            }

            try
            {
                await RevokeLocalAsync(subject, issuer, throwIfDisposed: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ReportRecoveryFailure(ex);
            }
        }
    }

    private async Task RevokeLocalAsync(
        string subject,
        string issuer,
        bool throwIfDisposed,
        CancellationToken cancellationToken
    )
    {
        IOpenTransportRevocationTarget[] hosts;
        lock (_gate)
        {
            if (_disposed)
            {
                if (throwIfDisposed)
                {
                    ObjectDisposedException.ThrowIf(true, this);
                }

                return;
            }

            hosts = SnapshotHostsLocked();
        }

        if (hosts.Length == 0)
        {
            return;
        }

        var errors = new Exception?[hosts.Length];
        var tasks = new Task[hosts.Length];
        for (var i = 0; i < hosts.Length; i++)
        {
            var index = i;
            var host = hosts[i];
            tasks[i] = RevokeOneHostAsync(host, subject, issuer, errors, index, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        SubjectRevocation.ThrowIfAny(errors, cancellationToken);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every attached host must be attempted; failures are aggregated like SubjectRevocation.RevokeAsync."
    )]
    private static async Task RevokeOneHostAsync(
        IOpenTransportRevocationTarget host,
        string subject,
        string issuer,
        Exception?[] errors,
        int index,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await host.RevokeBySubjectAsync(subject, issuer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors[index] = ex;
        }
    }

    private IOpenTransportRevocationTarget[] SnapshotHostsLocked()
    {
        if (_hosts.Count == 0)
        {
            return [];
        }

        var hosts = new IOpenTransportRevocationTarget[_hosts.Count];
        var i = 0;
        foreach (var host in _hosts.Keys)
        {
            hosts[i++] = host;
        }

        return hosts;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Failure-reporting callbacks must not break recovery or the backplane delivery loop."
    )]
    private void ReportRecoveryFailure(Exception exception)
    {
        var handler = RecoveryFailed;
        if (handler is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static args =>
            {
                foreach (var entry in args.Handler.GetInvocationList())
                {
                    try
                    {
                        ((Action<Exception>)entry)(args.Exception);
                    }
                    catch (Exception)
                    {
                        // A failing diagnostic callback cannot surface further without risking recursion.
                    }
                }
            },
            (Handler: handler, Exception: exception),
            preferLocal: false
        );
    }

    private sealed class BackplaneSubscriber(SubjectRevoker owner)
        : IOpenTransportBackplaneSubscriber
    {
        public void OnMessage(ReadOnlyMemory<byte> message) => owner.OnMessage(message);

        public void OnReconnected() => owner.OnReconnected();
    }

    private sealed class HostRegistration(SubjectRevoker owner, IOpenTransportRevocationTarget host)
        : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            owner.Detach(host);
        }
    }
}
