// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// In-process <see cref="IOpenTransportBackplane"/> implementation delivering messages in FIFO order per channel.
/// Suitable for single-process deployments and multi-server contract tests.
/// </summary>
public sealed class InMemoryBackplane : IOpenTransportBackplane
{
    internal const int MAX_PENDING_MESSAGES = 4096;
    internal const long MAX_PENDING_BYTES = 16L * 1024 * 1024;

    private readonly object _channelsGate = new();
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask PublishAsync(
        string channel,
        ReadOnlyMemory<byte> message,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        cancellationToken.ThrowIfCancellationRequested();

        ChannelState? state;
        lock (_channelsGate)
        {
            if (!_channels.TryGetValue(channel, out state))
            {
                return default;
            }
        }

        var copy = message.IsEmpty ? [] : message.ToArray();
        bool startDrain;
        lock (state.Gate)
        {
            if (state.Dropped || state.Subscribers.Length == 0)
            {
                return default;
            }

            if (
                state.Pending.Count >= MAX_PENDING_MESSAGES
                || state.PendingBytes + copy.Length > MAX_PENDING_BYTES
            )
            {
                // Enqueue one reconnect sentinel at the FIFO position of the drop so OnReconnected
                // fires before any later message even when traffic keeps the queue non-empty.
                if (!state.GapAtTail)
                {
                    state.Pending.Enqueue(new Delivery(default, IsReconnect: true));
                    state.GapAtTail = true;
                }

                if (!state.Draining)
                {
                    state.Draining = true;
                    ThreadPool.UnsafeQueueUserWorkItem(
                        static args => args.Owner.DrainRemaining(args.Channel, args.State),
                        (Owner: this, Channel: channel, State: state),
                        preferLocal: false
                    );
                }

                throw new InvalidOperationException(
                    "The backplane channel queue limit was exceeded."
                );
            }

            state.Pending.Enqueue(new Delivery(copy, IsReconnect: false));
            state.GapAtTail = false;
            state.PendingBytes += copy.Length;
            if (state.Draining)
            {
                return default;
            }

            state.Draining = true;
            startDrain = true;
        }

        if (startDrain)
        {
            DrainSingle(channel, state, cancellationToken);
        }

        return default;
    }

    /// <inheritdoc />
    public ValueTask<IAsyncDisposable> SubscribeAsync(
        string channel,
        IOpenTransportBackplaneSubscriber subscriber,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        ArgumentNullException.ThrowIfNull(subscriber);
        cancellationToken.ThrowIfCancellationRequested();

        Subscription subscription;
        lock (_channelsGate)
        {
            if (!_channels.TryGetValue(channel, out var state))
            {
                state = new ChannelState();
                _channels.Add(channel, state);
            }

            subscription = new Subscription(this, channel, state, subscriber);
            lock (state.Gate)
            {
                var current = state.Subscribers;
                var next = new Subscription[current.Length + 1];
                current.CopyTo(next, 0);
                next[current.Length] = subscription;
                state.Subscribers = next;
            }
        }

        return new ValueTask<IAsyncDisposable>(subscription);
    }

    /// <summary>
    /// Simulates a subscription outage on <paramref name="channel"/>: messages published until
    /// <see cref="Restore"/> is called are dropped.
    /// </summary>
    internal void Cut(string channel)
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        lock (_channelsGate)
        {
            if (_channels.TryGetValue(channel, out var state))
            {
                lock (state.Gate)
                {
                    state.Dropped = true;
                }
            }
        }
    }

    /// <summary>
    /// Ends a simulated subscription outage on <paramref name="channel"/> and schedules
    /// <see cref="IOpenTransportBackplaneSubscriber.OnReconnected"/> in channel order before any later publish.
    /// </summary>
    internal void Restore(string channel)
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        ChannelState? state;
        bool startDrain;
        lock (_channelsGate)
        {
            if (!_channels.TryGetValue(channel, out state))
            {
                return;
            }

            lock (state.Gate)
            {
                if (!state.Dropped)
                {
                    return;
                }

                state.Dropped = false;
                if (state.Subscribers.Length == 0)
                {
                    return;
                }

                if (!state.GapAtTail)
                {
                    state.Pending.Enqueue(new Delivery(default, IsReconnect: true));
                    state.GapAtTail = true;
                }

                if (state.Draining)
                {
                    return;
                }

                state.Draining = true;
                startDrain = true;
            }
        }

        if (startDrain)
        {
            DrainSingle(channel, state, CancellationToken.None);
        }
    }

    // Delivers the calling publisher's single item inline; any remaining items or pending gap
    // are handed to the ThreadPool so one publisher never drains other callers' messages or ignores cancellation.
    private void DrainSingle(
        string channel,
        ChannelState state,
        CancellationToken cancellationToken
    )
    {
        Delivery item;
        Subscription[] snapshot;
        lock (state.Gate)
        {
            if (state.Pending.Count == 0)
            {
                state.GapAtTail = false;
                state.Draining = false;
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static args => args.Owner.DrainRemaining(args.Channel, args.State),
                    (Owner: this, Channel: channel, State: state),
                    preferLocal: false
                );
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            item = state.Pending.Dequeue();
            state.PendingBytes = Math.Max(0, state.PendingBytes - item.Message.Length);
            if (state.Pending.Count == 0)
            {
                state.GapAtTail = false;
            }

            snapshot = state.Subscribers;
        }

        Exception? failure = null;
        try
        {
            failure = DispatchItem(snapshot, item);
        }
        finally
        {
            var handOff = false;
            lock (state.Gate)
            {
                if (state.Pending.Count > 0)
                {
                    handOff = true;
                }
                else
                {
                    state.GapAtTail = false;
                    state.Draining = false;
                }
            }

            if (handOff)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static args => args.Owner.DrainRemaining(args.Channel, args.State),
                    (Owner: this, Channel: channel, State: state),
                    preferLocal: false
                );
            }
            else
            {
                CleanupIfEmpty(channel, state);
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private void DrainRemaining(string channel, ChannelState state)
    {
        try
        {
            while (true)
            {
                Delivery item;
                Subscription[] snapshot;
                lock (state.Gate)
                {
                    if (state.Pending.Count > 0)
                    {
                        item = state.Pending.Dequeue();
                        state.PendingBytes = Math.Max(0, state.PendingBytes - item.Message.Length);
                        if (state.Pending.Count == 0)
                        {
                            state.GapAtTail = false;
                        }
                    }
                    else
                    {
                        state.GapAtTail = false;
                        state.Draining = false;
                        break;
                    }

                    snapshot = state.Subscribers;
                }

                // Do not let a throwing subscriber strand subsequent queued messages on this channel.
                _ = DispatchItem(snapshot, item);
            }
        }
        finally
        {
            lock (state.Gate)
            {
                if (state.Pending.Count == 0)
                {
                    state.GapAtTail = false;
                    state.Draining = false;
                }
            }
        }

        CleanupIfEmpty(channel, state);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing subscriber must not skip remaining subscribers or strand queued messages on the channel."
    )]
    private static Exception? DispatchItem(Subscription[] snapshot, Delivery item)
    {
        List<Exception>? failures = null;
        foreach (var subscription in snapshot)
        {
            if (Volatile.Read(ref subscription.Disposed) != 0)
            {
                continue;
            }

            try
            {
                if (item.IsReconnect)
                {
                    subscription.Subscriber.OnReconnected();
                }
                else
                {
                    subscription.Subscriber.OnMessage(item.Message);
                }
            }
            catch (Exception ex)
            {
                failures ??= [];
                failures.Add(ex);
            }
        }

        return failures switch
        {
            null => null,
            [var single] => single,
            _ => new AggregateException(failures),
        };
    }

    private void Unsubscribe(string channel, ChannelState state, Subscription subscription)
    {
        lock (_channelsGate)
        {
            lock (state.Gate)
            {
                var current = state.Subscribers;
                var index = Array.IndexOf(current, subscription);
                if (index < 0)
                {
                    return;
                }

                if (current.Length == 1)
                {
                    state.Subscribers = [];
                }
                else
                {
                    var next = new Subscription[current.Length - 1];
                    if (index > 0)
                    {
                        Array.Copy(current, 0, next, 0, index);
                    }

                    if (index < current.Length - 1)
                    {
                        Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                    }

                    state.Subscribers = next;
                }

                if (
                    state.Subscribers.Length == 0
                    && state.Pending.Count == 0
                    && !state.Draining
                    && _channels.TryGetValue(channel, out var registered)
                    && ReferenceEquals(registered, state)
                )
                {
                    _channels.Remove(channel);
                }
            }
        }
    }

    private void CleanupIfEmpty(string channel, ChannelState state)
    {
        lock (_channelsGate)
        {
            lock (state.Gate)
            {
                if (
                    state.Subscribers.Length == 0
                    && state.Pending.Count == 0
                    && !state.Draining
                    && _channels.TryGetValue(channel, out var registered)
                    && ReferenceEquals(registered, state)
                )
                {
                    _channels.Remove(channel);
                }
            }
        }
    }

    private readonly record struct Delivery(ReadOnlyMemory<byte> Message, bool IsReconnect);

    private sealed class ChannelState
    {
        internal readonly object Gate = new();
        internal Subscription[] Subscribers = [];
        internal readonly Queue<Delivery> Pending = new();
        internal long PendingBytes;
        internal bool Draining;
        internal bool GapAtTail;
        internal bool Dropped;
    }

    private sealed class Subscription : IAsyncDisposable
    {
        private readonly InMemoryBackplane _owner;
        private readonly string _channel;
        private readonly ChannelState _state;
        internal readonly IOpenTransportBackplaneSubscriber Subscriber;
        internal int Disposed;

        internal Subscription(
            InMemoryBackplane owner,
            string channel,
            ChannelState state,
            IOpenTransportBackplaneSubscriber subscriber
        )
        {
            _owner = owner;
            _channel = channel;
            _state = state;
            Subscriber = subscriber;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref Disposed, 1) == 0)
            {
                _owner.Unsubscribe(_channel, _state, this);
            }

            return default;
        }
    }
}
