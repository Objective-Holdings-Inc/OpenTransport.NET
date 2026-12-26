using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using StackExchange.Redis;

namespace OpenTransport.Redis;

/// <summary>
/// Redis pub/sub implementation of <see cref="ISessionBackplane"/>. Provides multi-host opaque group
/// fan-out (OT-SES-601), ref-counted lazy Redis channel subscription/unsubscription, bounded non-blocking
/// per-subscriber delivery isolation (OT-SES-613), reconnection signaling, and cross-host subject revocation.
/// </summary>
public sealed class RedisSessionBackplane : ISessionBackplane
{
    private readonly IRedisPubSubTransport _transport;
    private readonly RedisSessionBackplaneOptions _options;
    private readonly string _groupChannelPrefix;
    private readonly string _revocationChannel;
    private readonly SemaphoreSlim _subscriptionGate = new(1, 1);
    private readonly Dictionary<string, GroupEntry> _groups = new(StringComparer.Ordinal);
    private readonly object _revocationsLock = new();
    private readonly List<BoundedSubscriber<(string Subject, string Issuer)>> _revocations = [];
    private bool _revocationChannelSubscribed;
    private int _disposed;

    /// <summary>
    /// Creates a Redis session backplane over <paramref name="multiplexer"/>.
    /// </summary>
    /// <param name="multiplexer">Shared Redis connection multiplexer.</param>
    /// <param name="options">Optional backplane configuration. Defaults are used when <see langword="null"/>.</param>
    public RedisSessionBackplane(
        IConnectionMultiplexer multiplexer,
        RedisSessionBackplaneOptions? options = null
    )
        : this(CreateTransport(multiplexer, options), options) { }

    internal RedisSessionBackplane(
        IRedisPubSubTransport transport,
        RedisSessionBackplaneOptions? options = null
    )
    {
        ArgumentNullException.ThrowIfNull(transport);
        var resolved = options ?? new RedisSessionBackplaneOptions();
        resolved.Validate();

        _transport = transport;
        _options = resolved;
        _groupChannelPrefix = resolved.ChannelPrefix + ":g:";
        _revocationChannel = resolved.ChannelPrefix + ":revoke";
        _transport.ConnectionRestored += OnConnectionRestored;
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "A reconnection signal carries no payload; an EventArgs wrapper would add a type with no extra data."
    )]
    public event Action? Reconnected;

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

        return _transport.PublishAsync(GroupChannelName(group), payload, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> SubscribeAsync(
        string group,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onMessage,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        ArgumentNullException.ThrowIfNull(onMessage);
        cancellationToken.ThrowIfCancellationRequested();

        await _subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        BoundedSubscriber<ReadOnlyMemory<byte>>? subscriber = null;
        var subscribedNewChannel = false;
        GroupEntry? entry = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            subscriber = new BoundedSubscriber<ReadOnlyMemory<byte>>(
                _options.SubscriberQueueCapacity,
                onMessage
            );

            if (!_groups.TryGetValue(group, out entry))
            {
                entry = new GroupEntry(GroupChannelName(group));
                entry.Add(subscriber);
                _groups.Add(group, entry);
                subscribedNewChannel = true;

                await _transport
                    .SubscribeAsync(entry.ChannelName, entry.Dispatch, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                entry.Add(subscriber);
            }

            return new GroupSubscriptionHandle(this, group, subscriber);
        }
        catch
        {
            if (entry is not null && subscriber is not null)
            {
                if (entry.Remove(subscriber) == 0 && subscribedNewChannel)
                {
                    _ = _groups.Remove(group);
                }
            }

            if (subscriber is not null)
            {
                await subscriber.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            _ = _subscriptionGate.Release();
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

        var encoded = SubjectRevocationCodec.Encode(subject, issuer);
        return _transport.PublishAsync(_revocationChannel, encoded, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> SubscribeRevocationsAsync(
        Func<string, string, CancellationToken, ValueTask> onRevoke,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(onRevoke);
        cancellationToken.ThrowIfCancellationRequested();

        await _subscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        BoundedSubscriber<(string Subject, string Issuer)>? subscriber = null;
        var subscribedChannel = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            subscriber = new BoundedSubscriber<(string Subject, string Issuer)>(
                _options.SubscriberQueueCapacity,
                (item, ct) => onRevoke(item.Subject, item.Issuer, ct)
            );

            lock (_revocationsLock)
            {
                _revocations.Add(subscriber);
            }

            if (!_revocationChannelSubscribed)
            {
                await _transport
                    .SubscribeAsync(_revocationChannel, DispatchRevocation, cancellationToken)
                    .ConfigureAwait(false);
                _revocationChannelSubscribed = true;
                subscribedChannel = true;
            }

            return new RevocationSubscriptionHandle(this, subscriber);
        }
        catch
        {
            if (subscriber is not null)
            {
                lock (_revocationsLock)
                {
                    _ = _revocations.Remove(subscriber);
                }

                await subscriber.DisposeAsync().ConfigureAwait(false);
            }

            if (subscribedChannel)
            {
                _revocationChannelSubscribed = false;
            }

            throw;
        }
        finally
        {
            _ = _subscriptionGate.Release();
        }
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Disposal must finish tearing down all local subscribers and the transport even if a broker unsubscribe fails."
    )]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transport.ConnectionRestored -= OnConnectionRestored;

        List<string> channelsToUnsubscribe = [];
        List<IAsyncDisposable> subscribersToDispose = [];

        await _subscriptionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (var entry in _groups.Values)
            {
                channelsToUnsubscribe.Add(entry.ChannelName);
                entry.DrainInto(subscribersToDispose);
            }

            _groups.Clear();

            if (_revocationChannelSubscribed)
            {
                channelsToUnsubscribe.Add(_revocationChannel);
                _revocationChannelSubscribed = false;
            }

            lock (_revocationsLock)
            {
                subscribersToDispose.AddRange(_revocations);
                _revocations.Clear();
            }

            for (var i = 0; i < channelsToUnsubscribe.Count; i++)
            {
                try
                {
                    await _transport
                        .UnsubscribeAsync(channelsToUnsubscribe[i], CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort unsubscribe during teardown.
                }
            }
        }
        finally
        {
            _ = _subscriptionGate.Release();
            _subscriptionGate.Dispose();
        }

        for (var i = 0; i < subscribersToDispose.Count; i++)
        {
            await subscribersToDispose[i].DisposeAsync().ConfigureAwait(false);
        }

        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    private string GroupChannelName(string group) => _groupChannelPrefix + group;

    private async ValueTask UnsubscribeGroupAsync(
        string group,
        BoundedSubscriber<ReadOnlyMemory<byte>> subscriber
    )
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await _subscriptionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (
                        Volatile.Read(ref _disposed) == 0
                        && _groups.TryGetValue(group, out var entry)
                        && entry.Remove(subscriber) == 0
                    )
                    {
                        _ = _groups.Remove(group);
                        await _transport
                            .UnsubscribeAsync(entry.ChannelName, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    _ = _subscriptionGate.Release();
                }
            }
            catch (ObjectDisposedException)
            {
                // Backplane was disposed concurrently; teardown handles channel cleanup.
            }
        }

        await subscriber.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask UnsubscribeRevocationAsync(
        BoundedSubscriber<(string Subject, string Issuer)> subscriber
    )
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                await _subscriptionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        var remaining = 0;
                        lock (_revocationsLock)
                        {
                            _ = _revocations.Remove(subscriber);
                            remaining = _revocations.Count;
                        }

                        if (remaining == 0 && _revocationChannelSubscribed)
                        {
                            _revocationChannelSubscribed = false;
                            await _transport
                                .UnsubscribeAsync(_revocationChannel, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    _ = _subscriptionGate.Release();
                }
            }
            catch (ObjectDisposedException)
            {
                // Backplane was disposed concurrently; teardown handles channel cleanup.
            }
        }

        await subscriber.DisposeAsync().ConfigureAwait(false);
    }

    private void DispatchRevocation(ReadOnlyMemory<byte> payload)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!SubjectRevocationCodec.TryDecode(payload.Span, out var subject, out var issuer))
        {
            // Fail closed on malformed revocation frames without impacting the subscriber loop.
            return;
        }

        BoundedSubscriber<(string Subject, string Issuer)>[] snapshot;
        lock (_revocationsLock)
        {
            if (_revocations.Count == 0)
            {
                return;
            }

            snapshot = _revocations.ToArray();
        }

        var item = (subject, issuer);
        for (var i = 0; i < snapshot.Length; i++)
        {
            _ = snapshot[i].TryEnqueue(item);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing Reconnected listener must not prevent other listeners or crash the Redis event thread."
    )]
    private void OnConnectionRestored()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var handler = Reconnected;
        if (handler is null)
        {
            return;
        }

        foreach (var listener in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                listener();
            }
            catch (Exception)
            {
                // Isolate throwing listeners.
            }
        }
    }

    private static StackExchangeRedisPubSubTransport CreateTransport(
        IConnectionMultiplexer multiplexer,
        RedisSessionBackplaneOptions? options
    )
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        var resolved = options ?? new RedisSessionBackplaneOptions();
        resolved.Validate();
        return new StackExchangeRedisPubSubTransport(multiplexer, resolved.DisposeMultiplexer);
    }

    private sealed class GroupEntry(string channelName)
    {
        private readonly object _syncRoot = new();
        private readonly List<BoundedSubscriber<ReadOnlyMemory<byte>>> _subscribers = [];

        internal string ChannelName { get; } = channelName;

        internal void Add(BoundedSubscriber<ReadOnlyMemory<byte>> subscriber)
        {
            lock (_syncRoot)
            {
                _subscribers.Add(subscriber);
            }
        }

        internal int Remove(BoundedSubscriber<ReadOnlyMemory<byte>> subscriber)
        {
            lock (_syncRoot)
            {
                _ = _subscribers.Remove(subscriber);
                return _subscribers.Count;
            }
        }

        internal void DrainInto(List<IAsyncDisposable> target)
        {
            lock (_syncRoot)
            {
                target.AddRange(_subscribers);
                _subscribers.Clear();
            }
        }

        internal void Dispatch(ReadOnlyMemory<byte> payload)
        {
            BoundedSubscriber<ReadOnlyMemory<byte>>[] snapshot;
            lock (_syncRoot)
            {
                if (_subscribers.Count == 0)
                {
                    return;
                }

                snapshot = _subscribers.ToArray();
            }

            var owned = payload.IsEmpty ? ReadOnlyMemory<byte>.Empty : payload.ToArray();
            for (var i = 0; i < snapshot.Length; i++)
            {
                _ = snapshot[i].TryEnqueue(owned);
            }
        }
    }

    private sealed class GroupSubscriptionHandle(
        RedisSessionBackplane owner,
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
        RedisSessionBackplane owner,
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
