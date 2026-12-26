using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Single-host, in-memory <see cref="ISessionBackplane"/> implementation for single-process deployments
/// and deterministic tests. Enforces opaque server-side group isolation (OT-SES-601) and bounded,
/// non-blocking per-subscriber fan-out isolation (OT-SES-613).
/// </summary>
public sealed class InMemorySessionBackplane : ISessionBackplane
{
    /// <summary>Default bounded per-subscriber delivery queue capacity.</summary>
    public const int DefaultSubscriberQueueCapacity = 256;

    private readonly int _subscriberQueueCapacity;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<BoundedSubscriber<ReadOnlyMemory<byte>>>> _groups =
        new(StringComparer.Ordinal);
    private readonly List<BoundedSubscriber<(string Subject, string Issuer)>> _revocations = [];
    private int _disposed;

    /// <summary>
    /// Creates an in-memory session backplane with the specified per-subscriber bounded queue capacity.
    /// </summary>
    /// <param name="subscriberQueueCapacity">
    /// Maximum number of undelivered messages buffered per subscriber before non-blocking drop. Must be positive.
    /// </param>
    public InMemorySessionBackplane(
        int subscriberQueueCapacity = DefaultSubscriberQueueCapacity
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(subscriberQueueCapacity, 0);
        _subscriberQueueCapacity = subscriberQueueCapacity;
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "A reconnection signal carries no payload; an EventArgs wrapper would add a type with no extra data."
    )]
    public event Action? Reconnected
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public ValueTask PublishAsync(
        string group,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        cancellationToken.ThrowIfCancellationRequested();

        BoundedSubscriber<ReadOnlyMemory<byte>>[]? snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_groups.TryGetValue(group, out var list) || list.Count == 0)
            {
                return ValueTask.CompletedTask;
            }

            snapshot = list.ToArray();
        }

        var owned = payload.IsEmpty ? ReadOnlyMemory<byte>.Empty : payload.ToArray();
        for (var i = 0; i < snapshot.Length; i++)
        {
            _ = snapshot[i].TryEnqueue(owned);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IAsyncDisposable> SubscribeAsync(
        string group,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onMessage,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        ArgumentNullException.ThrowIfNull(onMessage);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var subscriber = new BoundedSubscriber<ReadOnlyMemory<byte>>(
                _subscriberQueueCapacity,
                onMessage
            );
            if (!_groups.TryGetValue(group, out var list))
            {
                list = [];
                _groups.Add(group, list);
            }

            list.Add(subscriber);
            return ValueTask.FromResult<IAsyncDisposable>(
                new GroupSubscriptionHandle(this, group, subscriber)
            );
        }
    }

    /// <inheritdoc />
    public ValueTask PublishRevokeSubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        cancellationToken.ThrowIfCancellationRequested();

        BoundedSubscriber<(string Subject, string Issuer)>[] snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_revocations.Count == 0)
            {
                return ValueTask.CompletedTask;
            }

            snapshot = _revocations.ToArray();
        }

        var item = (subject, issuer);
        for (var i = 0; i < snapshot.Length; i++)
        {
            _ = snapshot[i].TryEnqueue(item);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IAsyncDisposable> SubscribeRevocationsAsync(
        Func<string, string, CancellationToken, ValueTask> onRevoke,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(onRevoke);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var subscriber = new BoundedSubscriber<(string Subject, string Issuer)>(
                _subscriberQueueCapacity,
                (item, ct) => onRevoke(item.Subject, item.Issuer, ct)
            );
            _revocations.Add(subscriber);
            return ValueTask.FromResult<IAsyncDisposable>(
                new RevocationSubscriptionHandle(this, subscriber)
            );
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<IAsyncDisposable> toDispose = [];
        lock (_gate)
        {
            foreach (var list in _groups.Values)
            {
                toDispose.AddRange(list);
            }

            _groups.Clear();
            toDispose.AddRange(_revocations);
            _revocations.Clear();
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            await toDispose[i].DisposeAsync().ConfigureAwait(false);
        }
    }

    private ValueTask UnsubscribeGroupAsync(
        string group,
        BoundedSubscriber<ReadOnlyMemory<byte>> subscriber
    )
    {
        lock (_gate)
        {
            if (_groups.TryGetValue(group, out var list))
            {
                _ = list.Remove(subscriber);
                if (list.Count == 0)
                {
                    _ = _groups.Remove(group);
                }
            }
        }

        return subscriber.DisposeAsync();
    }

    private ValueTask UnsubscribeRevocationAsync(
        BoundedSubscriber<(string Subject, string Issuer)> subscriber
    )
    {
        lock (_gate)
        {
            _ = _revocations.Remove(subscriber);
        }

        return subscriber.DisposeAsync();
    }

    private sealed class GroupSubscriptionHandle(
        InMemorySessionBackplane owner,
        string group,
        BoundedSubscriber<ReadOnlyMemory<byte>> subscriber
    ) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) != 0
                ? ValueTask.CompletedTask
                : owner.UnsubscribeGroupAsync(group, subscriber);
    }

    private sealed class RevocationSubscriptionHandle(
        InMemorySessionBackplane owner,
        BoundedSubscriber<(string Subject, string Issuer)> subscriber
    ) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) != 0
                ? ValueTask.CompletedTask
                : owner.UnsubscribeRevocationAsync(subscriber);
    }
}
