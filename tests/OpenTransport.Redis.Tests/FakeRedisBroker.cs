using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Redis.Tests;

/// <summary>
/// Deterministic, in-process fake Redis pub/sub broker supporting multiple simulated host connections,
/// channel subscription inspection, raw wire injection, and disconnect/restore simulation.
/// </summary>
internal sealed class FakeRedisBroker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<SubscriptionEntry>> _channels = new(
        StringComparer.Ordinal
    );

    internal FakeRedisHostTransport CreateHostTransport() => new(this);

    internal IReadOnlyCollection<string> ActiveChannels
    {
        get
        {
            lock (_gate)
            {
                return [.. _channels.Keys];
            }
        }
    }

    internal int SubscriberCount(string channel)
    {
        lock (_gate)
        {
            return _channels.TryGetValue(channel, out var list) ? list.Count : 0;
        }
    }

    internal void InjectRawMessage(string channel, ReadOnlyMemory<byte> payload)
    {
        SubscriptionEntry[] snapshot;
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var list) || list.Count == 0)
            {
                return;
            }

            snapshot = list.ToArray();
        }

        var copy = payload.IsEmpty ? ReadOnlyMemory<byte>.Empty : payload.ToArray();
        for (var i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i].Transport.IsConnected)
            {
                snapshot[i].Handler(copy);
            }
        }
    }

    private void Subscribe(
        FakeRedisHostTransport transport,
        string channel,
        Action<ReadOnlyMemory<byte>> handler
    )
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channel, out var list))
            {
                list = [];
                _channels.Add(channel, list);
            }

            list.Add(new SubscriptionEntry(transport, handler));
        }
    }

    private void Unsubscribe(FakeRedisHostTransport transport, string channel)
    {
        lock (_gate)
        {
            if (_channels.TryGetValue(channel, out var list))
            {
                _ = list.RemoveAll(entry => ReferenceEquals(entry.Transport, transport));
                if (list.Count == 0)
                {
                    _ = _channels.Remove(channel);
                }
            }
        }
    }

    private void UnsubscribeAll(FakeRedisHostTransport transport)
    {
        lock (_gate)
        {
            List<string>? empty = null;
            foreach (var (channel, list) in _channels)
            {
                _ = list.RemoveAll(entry => ReferenceEquals(entry.Transport, transport));
                if (list.Count == 0)
                {
                    empty ??= [];
                    empty.Add(channel);
                }
            }

            if (empty is not null)
            {
                for (var i = 0; i < empty.Count; i++)
                {
                    _ = _channels.Remove(empty[i]);
                }
            }
        }
    }

    private sealed record SubscriptionEntry(
        FakeRedisHostTransport Transport,
        Action<ReadOnlyMemory<byte>> Handler
    );

    internal sealed class FakeRedisHostTransport(FakeRedisBroker broker) : IRedisPubSubTransport
    {
        private int _connected = 1;
        private int _subscribeCalls;
        private int _unsubscribeCalls;
        private int _publishCalls;
        private int _disposed;

        public event Action? ConnectionRestored;

        internal bool IsConnected => Volatile.Read(ref _connected) != 0;

        internal int SubscribeCalls => Volatile.Read(ref _subscribeCalls);

        internal int UnsubscribeCalls => Volatile.Read(ref _unsubscribeCalls);

        internal int PublishCalls => Volatile.Read(ref _publishCalls);

        internal void SimulateDisconnect() => Volatile.Write(ref _connected, 0);

        internal void SimulateRestore()
        {
            Volatile.Write(ref _connected, 1);
            ConnectionRestored?.Invoke();
        }

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            _ = Interlocked.Increment(ref _publishCalls);

            if (IsConnected)
            {
                broker.InjectRawMessage(channel, payload);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask SubscribeAsync(
            string channel,
            Action<ReadOnlyMemory<byte>> handler,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            _ = Interlocked.Increment(ref _subscribeCalls);
            broker.Subscribe(this, channel, handler);
            return ValueTask.CompletedTask;
        }

        public ValueTask UnsubscribeAsync(string channel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Interlocked.Increment(ref _unsubscribeCalls);
            broker.Unsubscribe(this, channel);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                broker.UnsubscribeAll(this);
            }

            return ValueTask.CompletedTask;
        }
    }
}
