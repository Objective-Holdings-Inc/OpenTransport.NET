// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using StackExchange.Redis;

namespace OpenTransport.Session.StackExchangeRedis;

/// <summary>
/// <see cref="IOpenTransportBackplane"/> implementation backed by StackExchange.Redis pub/sub.
/// Uses literal channels, bounded per-channel receive queues drained off the reader callback,
/// and per-channel confirmation after subscription-connection failure or restoration
/// (and interactive failure when SharedSubscriptionConnection is enabled).
/// </summary>
/// <remarks>
/// <para>
/// Redis must be trusted: any client able to publish to this instance and channel prefix can
/// inject group messages into subscribed hubs. Enable TLS when Redis is reachable over a network.
/// </para>
/// <para>
/// A multiplexer's hub channels belong to one <see cref="RedisBackplane"/> instance because
/// cleanup after a failed subscribe unsubscribes all handlers on that channel.
/// </para>
/// </remarks>
public sealed class RedisBackplane : IOpenTransportBackplane, IAsyncDisposable
{
    internal const int MAX_PENDING_MESSAGES = 4096;
    internal const long MAX_PENDING_BYTES = 16L * 1024 * 1024;
    internal const int MAX_RECEIVED_MESSAGE_BYTES = SessionLimits.MessagePayload + 64 * 1024;

    private static readonly TimeSpan[] ReconnectDelays =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
    ];

    private readonly RedisOptions? _options;
    private readonly RedisChannel _channelPrefix;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsConnection;
    private readonly object _gate = new();
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _confirmCts = new();

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "DisposeAsync disposes the connection via a local snapshot only when this instance owns it."
    )]
    private IConnectionMultiplexer? _connection;
    private Task<IConnectionMultiplexer>? _connectTask;
    private ISubscriber? _subscriber;
    private Task? _confirmTask;
    private bool _sharedSubscriptionConnection;
    private bool _disposed;

    /// <summary>Creates a backplane that connects lazily using <paramref name="options"/>.</summary>
    /// <param name="options">The Redis connection options.</param>
    public RedisBackplane(RedisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ConnectionFactory is not null)
        {
            if (
                !options.ChannelPrefix.IsNullOrEmpty
                || (
                    options.Configuration is not null
                    && !options.Configuration.ChannelPrefix.IsNullOrEmpty
                )
            )
            {
                throw new ArgumentException(
                    "ChannelPrefix cannot be set on options or Configuration when ConnectionFactory is supplied; apply the prefix inside ConnectionFactory's ConfigurationOptions.",
                    nameof(options)
                );
            }
        }
        else
        {
            if (options.Configuration is null)
            {
                throw new ArgumentException(
                    "Either Configuration or ConnectionFactory must be provided.",
                    nameof(options)
                );
            }

            if (
                !options.ChannelPrefix.IsNullOrEmpty
                && !options.Configuration.ChannelPrefix.IsNullOrEmpty
                && options.Configuration.ChannelPrefix != options.ChannelPrefix
            )
            {
                throw new ArgumentException(
                    "ChannelPrefix conflicts with Configuration.ChannelPrefix.",
                    nameof(options)
                );
            }
        }

        _options = options;
        _channelPrefix = options.ChannelPrefix;
        _timeProvider = TimeProvider.System;
        _ownsConnection = true;
        if (options.Configuration is not null)
        {
            _sharedSubscriptionConnection = options.Configuration.SharedSubscriptionConnection;
        }
    }

    /// <summary>
    /// Creates a backplane over an existing caller-owned <paramref name="connection"/>.
    /// Disposing this backplane unsubscribes its channels and detaches event handlers without
    /// disposing <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The existing Redis multiplexer.</param>
    public RedisBackplane(IConnectionMultiplexer connection)
        : this(connection, TimeProvider.System) { }

    internal Dictionary<string, ChannelState> Channels => _channels;

    internal RedisBackplane(IConnectionMultiplexer connection, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _connection = connection;
        _subscriber = connection.GetSubscriber();
        _timeProvider = timeProvider;
        _ownsConnection = false;
        _sharedSubscriptionConnection = ResolveSharedSubscriptionConnection(
            connection,
            connectedOptions: null
        );
        AttachEvents(connection);
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(
        string channel,
        ReadOnlyMemory<byte> message,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        cancellationToken.ThrowIfCancellationRequested();
        if (message.Length > MAX_RECEIVED_MESSAGE_BYTES)
        {
            throw new ArgumentOutOfRangeException(
                nameof(message),
                message.Length,
                $"The backplane message exceeds {MAX_RECEIVED_MESSAGE_BYTES} bytes."
            );
        }

        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var subscriber = GetSubscriber(connection);
        var redisChannel = RedisChannel.Literal(channel);
        _ = await subscriber
            .PublishAsync(redisChannel, message, CommandFlags.None)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> SubscribeAsync(
        string channel,
        IOpenTransportBackplaneSubscriber subscriber,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(channel);
        ArgumentNullException.ThrowIfNull(subscriber);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var redisSubscriber = GetSubscriber(connection);

        ChannelState state;
        Subscription subscription;
        Task? subscribeTask;
        TaskCompletionSource? startSubscribe = null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_channels.TryGetValue(channel, out state!))
            {
                state = new ChannelState(channel, RedisChannel.Literal(channel))
                {
                    SubscribeInFlight = true,
                };
                _channels.Add(channel, state);
                startSubscribe = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                state.SubscribeTask = startSubscribe.Task;
            }

            subscribeTask = state.SubscribeTask;
            subscription = new Subscription(this, state, subscriber);
            lock (state.Gate)
            {
                var current = state.Subscribers;
                var next = new Subscription[current.Length + 1];
                current.CopyTo(next, 0);
                next[current.Length] = subscription;
                state.Subscribers = next;
            }
        }

        // Never invoke the multiplexer while holding _gate; a synchronous throw would otherwise cache a faulted task.
        if (startSubscribe is not null)
        {
            _ = SubscribeChannelCoreAsync(redisSubscriber, state, startSubscribe);
        }

        if (subscribeTask is not null)
        {
            try
            {
                await subscribeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return subscription;
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Dispose must attempt every channel unsubscribe and still release an owned multiplexer; a stale connect fault was already delivered to callers."
    )]
    public async ValueTask DisposeAsync()
    {
        IConnectionMultiplexer? connection;
        Task<IConnectionMultiplexer>? connectTask;
        Task? confirmTask;
        ChannelState[] states;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            connection = _connection;
            connectTask = _connection is null ? _connectTask : null;
            _connectTask = null;
            confirmTask = _confirmTask;
            _confirmTask = null;
            states = new ChannelState[_channels.Count];
            _channels.Values.CopyTo(states, 0);
            _channels.Clear();
        }

        List<Exception>? failures = null;
        try
        {
            await _confirmCts.CancelAsync().ConfigureAwait(false);
            if (confirmTask is not null)
            {
                try
                {
                    await confirmTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Teardown canceled confirmation retries.
                }
            }

            _confirmCts.Dispose();

            if (connection is not null)
            {
                DetachEvents(connection);
            }

            foreach (var state in states)
            {
                ChannelMessageQueue? queue;
                lock (state.Gate)
                {
                    queue = state.Queue;
                    state.Queue = null;
                    state.Subscribers = [];
                    state.Pending.Clear();
                    state.PendingBytes = 0;
                    state.GapPending = false;
                }

                if (queue is null)
                {
                    continue;
                }

                try
                {
                    await queue.UnsubscribeAsync(CommandFlags.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failures ??= [];
                    failures.Add(ex);
                }
            }

            if (connection is null && connectTask is not null)
            {
                try
                {
                    connection = await connectTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Callers awaiting GetConnectionAsync already observed the connect failure.
                    connection = null;
                }

                if (connection is not null)
                {
                    DetachEvents(connection);
                }
            }
        }
        finally
        {
            if (_ownsConnection && connection is not null)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failures ??= [];
                    failures.Add(ex);
                }
            }
        }

        if (failures is null)
        {
            return;
        }

        if (failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        }

        throw new AggregateException(failures);
    }

    private ValueTask<IConnectionMultiplexer> GetConnectionAsync(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<IConnectionMultiplexer>? startConnect = null;
        Task<IConnectionMultiplexer> connectTask;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not null)
            {
                return new ValueTask<IConnectionMultiplexer>(_connection);
            }

            if (_connectTask is null)
            {
                startConnect = new TaskCompletionSource<IConnectionMultiplexer>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _connectTask = startConnect.Task;
            }

            connectTask = _connectTask;
        }

        // Never invoke ConnectionFactory or ConnectAsync while holding _gate.
        if (startConnect is not null)
        {
            _ = ConnectCoreAsync(startConnect);
        }

        return new ValueTask<IConnectionMultiplexer>(connectTask.WaitAsync(cancellationToken));
    }

    private ISubscriber GetSubscriber(IConnectionMultiplexer connection)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_subscriber is not null)
            {
                return _subscriber;
            }
        }

        var subscriber = connection.GetSubscriber();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _subscriber ??= subscriber;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any synchronous or asynchronous connection failure must clear _connectTask and surface to waiters so later calls can retry."
    )]
    private async Task ConnectCoreAsync(TaskCompletionSource<IConnectionMultiplexer> tcs)
    {
        IConnectionMultiplexer? connection = null;
        ConfigurationOptions? connectedOptions = null;
        var eventsAttached = false;
        try
        {
            var options =
                _options ?? throw new InvalidOperationException("Redis options were not provided.");
            if (options.ConnectionFactory is not null)
            {
                connection =
                    await options.ConnectionFactory(TextWriter.Null).ConfigureAwait(false)
                    ?? throw new InvalidOperationException(
                        "Redis ConnectionFactory returned null."
                    );
            }
            else
            {
                var config = options.Configuration.Clone();
                if (!_channelPrefix.IsNullOrEmpty)
                {
                    config.ChannelPrefix = _channelPrefix;
                }

                if (config.EndPoints.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Redis configuration does not contain any endpoints."
                    );
                }

                connectedOptions = config;
                connection = await ConnectionMultiplexer.ConnectAsync(config).ConfigureAwait(false);
            }

            var subscriber = connection.GetSubscriber();
            var sharedSubscriptionConnection = ResolveSharedSubscriptionConnection(
                connection,
                connectedOptions
            );
            AttachEvents(connection);
            eventsAttached = true;

            var detachEvents = false;
            lock (_gate)
            {
                if (!_disposed)
                {
                    _connection = connection;
                    _subscriber = subscriber;
                    _sharedSubscriptionConnection = sharedSubscriptionConnection;
                }
                else
                {
                    detachEvents = true;
                }
            }

            if (detachEvents)
            {
                DetachEvents(connection);
            }

            // DisposeAsync is the sole owner that disposes the connection if _disposed became true while connecting.
            tcs.TrySetResult(connection);
        }
        catch (Exception ex)
        {
            if (connection is not null)
            {
                if (eventsAttached)
                {
                    try
                    {
                        DetachEvents(connection);
                    }
                    catch (Exception)
                    {
                        // Prefer reporting the original connect failure.
                    }
                }

                if (_ownsConnection)
                {
                    try
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Prefer reporting the original connect failure.
                    }
                }
            }

            lock (_gate)
            {
                if (ReferenceEquals(_connectTask, tcs.Task))
                {
                    _connectTask = null;
                }
            }

            tcs.TrySetException(ex);
            _ = tcs.Task.Exception;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any synchronous or asynchronous subscribe failure must clean up the channel subscription and surface to waiters so later calls can retry."
    )]
    private async Task SubscribeChannelCoreAsync(
        ISubscriber subscriber,
        ChannelState state,
        TaskCompletionSource tcs
    )
    {
        ChannelMessageQueue queue;
        try
        {
            queue = await subscriber
                .SubscribeAsync(state.RedisChannel, CommandFlags.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                // StackExchange.Redis keeps a failed ChannelMessageQueue registered and retries it on the heartbeat.
                await subscriber
                    .UnsubscribeAsync(state.RedisChannel, handler: null, CommandFlags.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Preserve the original subscribe failure.
            }

            lock (_gate)
            {
                lock (state.Gate)
                {
                    state.SubscribeInFlight = false;
                }

                if (
                    _channels.TryGetValue(state.Channel, out var current)
                    && ReferenceEquals(current, state)
                )
                {
                    _channels.Remove(state.Channel);
                }
            }

            tcs.TrySetException(ex);
            _ = tcs.Task.Exception;
            return;
        }

        EndPoint? subscribedEndpoint = null;
        try
        {
            subscribedEndpoint = subscriber.SubscribedEndpoint(state.RedisChannel);
        }
        catch (Exception)
        {
            subscribedEndpoint = null;
        }

        var unsubscribeNow = false;
        lock (_gate)
        {
            lock (state.Gate)
            {
                state.SubscribeInFlight = false;
                if (_disposed || state.Subscribers.Length == 0)
                {
                    unsubscribeNow = true;
                    if (
                        _channels.TryGetValue(state.Channel, out var registered)
                        && ReferenceEquals(registered, state)
                    )
                    {
                        _channels.Remove(state.Channel);
                    }
                }
                else
                {
                    state.Queue = queue;
                    state.LastSubscribedEndpoint = subscribedEndpoint;
                }
            }
        }

        if (unsubscribeNow)
        {
            Exception? unsubscribeFailure = null;
            try
            {
                await queue.UnsubscribeAsync(CommandFlags.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                unsubscribeFailure = ex;
            }

            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
            }

            if (disposed)
            {
                tcs.TrySetException(new ObjectDisposedException(nameof(RedisBackplane)));
                _ = tcs.Task.Exception;
            }
            else if (unsubscribeFailure is not null)
            {
                tcs.TrySetException(unsubscribeFailure);
                _ = tcs.Task.Exception;
            }
            else
            {
                tcs.TrySetResult();
            }

            return;
        }

        queue.OnMessage(message =>
        {
            ReadOnlyMemory<byte> payload = message.Message.IsNull
                ? ReadOnlyMemory<byte>.Empty
                : (ReadOnlyMemory<byte>)message.Message;
            Enqueue(state, payload);
        });
        tcs.TrySetResult();
    }

    private void AttachEvents(IConnectionMultiplexer connection)
    {
        connection.ConnectionFailed += OnConnectionFailed;
        connection.ConnectionRestored += OnConnectionRestored;
    }

    private void DetachEvents(IConnectionMultiplexer connection)
    {
        connection.ConnectionFailed -= OnConnectionFailed;
        connection.ConnectionRestored -= OnConnectionRestored;
    }

    private static bool ResolveSharedSubscriptionConnection(
        IConnectionMultiplexer connection,
        ConfigurationOptions? connectedOptions
    )
    {
        if (connectedOptions is not null)
        {
            return connectedOptions.SharedSubscriptionConnection;
        }

        // ConnectionFactory and RedisBackplane(IConnectionMultiplexer) pass connectedOptions: null
        // and must inspect the live multiplexer configuration — never RedisOptions.Configuration,
        // which stays at its unused default when ConnectionFactory is set.
        try
        {
            return ConfigurationOptions
                .Parse(connection.Configuration)
                .SharedSubscriptionConnection;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Subscription-connection events always mark a gap. Interactive events mark a gap only when
    // RESP3 SharedSubscriptionConnection is enabled (there is no separate subscription socket).
    // Events for endpoints that do not carry any subscribed channel are ignored.
    private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs e) =>
        ConsiderConnectionEvent(e);

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e) =>
        ConsiderConnectionEvent(e);

    private void ConsiderConnectionEvent(ConnectionFailedEventArgs e)
    {
        if (
            e.ConnectionType != ConnectionType.Interactive
            && e.ConnectionType != ConnectionType.Subscription
        )
        {
            return;
        }

        ISubscriber? subscriber;
        ChannelState[] states;
        lock (_gate)
        {
            if (_disposed || _channels.Count == 0)
            {
                return;
            }

            if (e.ConnectionType == ConnectionType.Interactive && !_sharedSubscriptionConnection)
            {
                return;
            }

            subscriber = _subscriber;
            states = new ChannelState[_channels.Count];
            _channels.Values.CopyTo(states, 0);
        }

        List<ChannelState>? affected = null;
        foreach (var state in states)
        {
            if (!IsChannelOnEndpoint(subscriber, state, e.EndPoint))
            {
                continue;
            }

            affected ??= [];
            affected.Add(state);
        }

        if (affected is null)
        {
            return;
        }

        MarkGap(affected);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "SubscribedEndpoint may throw when the multiplexer is disposing or reconfiguring; treating that as unmatched keeps gap signalling conservative without failing the connection event handler."
    )]
    private static bool IsChannelOnEndpoint(
        ISubscriber? subscriber,
        ChannelState state,
        EndPoint? endpoint
    )
    {
        if (endpoint is null || subscriber is null)
        {
            return true;
        }

        EndPoint? subscribed;
        try
        {
            subscribed = subscriber.SubscribedEndpoint(state.RedisChannel);
        }
        catch (Exception)
        {
            return true;
        }

        EndPoint? last;
        lock (state.Gate)
        {
            last = state.LastSubscribedEndpoint;
        }

        // Failover A->B can finish SUBSCRIBE on B before ConnectionFailed(A) runs. Treat the
        // channel as affected when the event endpoint matches either the live or last known
        // subscription endpoint, or when those two disagree (A->B mid-failover).
        return subscribed is null
            || subscribed.Equals(endpoint)
            || last is null
            || last.Equals(endpoint)
            || !subscribed.Equals(last);
    }

    private void MarkGap(IReadOnlyList<ChannelState> states)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var state in states)
            {
                lock (state.Gate)
                {
                    state.NeedsReconnect = true;
                    state.ReconnectGeneration++;
                }
            }

            if (_confirmTask is null)
            {
                var token = _confirmCts.Token;
                // Schedule on the thread pool so _confirmTask is assigned before the loop can finish
                // and so the multiplexer is never called while holding _gate.
                _confirmTask = Task.Run(
                    () => ConfirmResubscribedAsync(token),
                    CancellationToken.None
                );
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed per-channel confirmation check must keep the gap pending and retry until every channel is confirmed or the backplane is disposed."
    )]
    private async Task ConfirmResubscribedAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            ISubscriber? subscriber;
            List<(ChannelState State, long Generation)>? pending = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    _confirmTask = null;
                    return;
                }

                subscriber = _subscriber;
                foreach (var state in _channels.Values)
                {
                    lock (state.Gate)
                    {
                        if (state.NeedsReconnect)
                        {
                            pending ??= [];
                            pending.Add((state, state.ReconnectGeneration));
                        }
                    }
                }

                if (pending is null || subscriber is null)
                {
                    _confirmTask = null;
                    return;
                }
            }

            var anyUnconfirmed = false;
            foreach (var (state, generation) in pending)
            {
                var confirmed = false;
                EndPoint? subscribedEndpoint = null;
                try
                {
                    subscribedEndpoint = subscriber.SubscribedEndpoint(state.RedisChannel);
                    confirmed =
                        subscriber.IsConnected(state.RedisChannel)
                        && subscribedEndpoint is not null;
                }
                catch (Exception)
                {
                    confirmed = false;
                }

                if (!confirmed)
                {
                    anyUnconfirmed = true;
                    continue;
                }

                var enqueueReconnect = false;
                lock (state.Gate)
                {
                    if (
                        state.NeedsReconnect
                        && state.ReconnectGeneration == generation
                        && state.Subscribers.Length > 0
                    )
                    {
                        state.NeedsReconnect = false;
                        state.LastSubscribedEndpoint = subscribedEndpoint;
                        enqueueReconnect = true;
                    }
                    else if (state.NeedsReconnect)
                    {
                        anyUnconfirmed = true;
                    }
                }

                if (enqueueReconnect)
                {
                    EnqueueGap(state);
                }
            }

            if (!anyUnconfirmed)
            {
                // Re-check under _gate so a concurrent MarkGap cannot be missed as this loop exits.
                lock (_gate)
                {
                    var stillPending = false;
                    foreach (var state in _channels.Values)
                    {
                        lock (state.Gate)
                        {
                            if (state.NeedsReconnect)
                            {
                                stillPending = true;
                                break;
                            }
                        }
                    }

                    if (!stillPending || _disposed)
                    {
                        _confirmTask = null;
                        return;
                    }
                }

                attempt = 0;
                continue;
            }

            var delay = ReconnectDelays[Math.Min(attempt, ReconnectDelays.Length - 1)];
            attempt++;
            try
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (_gate)
        {
            _confirmTask = null;
        }
    }

    internal static void Enqueue(ChannelState state, ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > MAX_RECEIVED_MESSAGE_BYTES)
        {
            EnqueueGap(state);
            return;
        }

        lock (state.Gate)
        {
            if (state.Subscribers.Length == 0)
            {
                return;
            }

            if (
                state.Pending.Count >= MAX_PENDING_MESSAGES
                || state.PendingBytes + payload.Length > MAX_PENDING_BYTES
            )
            {
                state.Pending.Clear();
                state.PendingBytes = 0;
                state.GapPending = true;
            }
            else
            {
                state.Pending.Enqueue(new Delivery(payload, IsReconnect: false));
                state.PendingBytes += payload.Length;
            }

            if (state.Draining)
            {
                return;
            }

            state.Draining = true;
        }

        ScheduleDrain(state);
    }

    private static void EnqueueGap(ChannelState state)
    {
        lock (state.Gate)
        {
            if (state.Subscribers.Length == 0)
            {
                return;
            }

            state.Pending.Clear();
            state.PendingBytes = 0;
            state.GapPending = true;
            if (state.Draining)
            {
                return;
            }

            state.Draining = true;
        }

        ScheduleDrain(state);
    }

    private static void ScheduleDrain(ChannelState state) =>
        ThreadPool.UnsafeQueueUserWorkItem(
            static target => DrainWorker(target),
            state,
            preferLocal: false
        );

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Subscriber callbacks must not skip other subscribers or strand queued messages on the channel."
    )]
    internal static void DrainWorker(ChannelState state)
    {
        try
        {
            while (true)
            {
                Delivery item;
                Subscription[] snapshot;
                lock (state.Gate)
                {
                    if (state.GapPending)
                    {
                        state.GapPending = false;
                        item = new Delivery(default, IsReconnect: true);
                    }
                    else if (state.Pending.Count > 0)
                    {
                        item = state.Pending.Dequeue();
                        state.PendingBytes = Math.Max(0, state.PendingBytes - item.Message.Length);
                    }
                    else
                    {
                        state.Draining = false;
                        return;
                    }

                    snapshot = state.Subscribers;
                }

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
                    catch (Exception)
                    {
                        // Subscriber contract forbids throwing; isolate so remaining subscribers and queued items still run.
                    }
                }
            }
        }
        finally
        {
            lock (state.Gate)
            {
                if (state.Pending.Count == 0 && !state.GapPending)
                {
                    state.Draining = false;
                }
            }
        }
    }

    private async ValueTask UnsubscribeAsync(ChannelState state, Subscription subscription)
    {
        ChannelMessageQueue? queueToUnsubscribe = null;
        lock (_gate)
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
                    state.Pending.Clear();
                    state.PendingBytes = 0;
                    state.GapPending = false;
                    state.NeedsReconnect = false;
                    queueToUnsubscribe = state.Queue;
                    state.Queue = null;
                    if (
                        !state.SubscribeInFlight
                        && _channels.TryGetValue(state.Channel, out var registered)
                        && ReferenceEquals(registered, state)
                    )
                    {
                        _channels.Remove(state.Channel);
                    }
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
            }
        }

        if (queueToUnsubscribe is not null)
        {
            await queueToUnsubscribe.UnsubscribeAsync(CommandFlags.None).ConfigureAwait(false);
        }
    }

    internal readonly record struct Delivery(ReadOnlyMemory<byte> Message, bool IsReconnect);

    internal sealed class ChannelState(string channel, RedisChannel redisChannel)
    {
        internal readonly string Channel = channel;
        internal readonly RedisChannel RedisChannel = redisChannel;
        internal readonly object Gate = new();
        internal Subscription[] Subscribers = [];
        internal readonly Queue<Delivery> Pending = new();
        internal long PendingBytes;
        internal ChannelMessageQueue? Queue;
        internal EndPoint? LastSubscribedEndpoint;
        internal Task? SubscribeTask;
        internal bool SubscribeInFlight;
        internal long ReconnectGeneration;
        internal bool NeedsReconnect;
        internal bool GapPending;
        internal bool Draining;
    }

    internal sealed class Subscription(
        RedisBackplane owner,
        ChannelState state,
        IOpenTransportBackplaneSubscriber subscriber
    ) : IAsyncDisposable
    {
        internal readonly IOpenTransportBackplaneSubscriber Subscriber = subscriber;
        internal int Disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref Disposed, 1) == 0
                ? owner.UnsubscribeAsync(state, this)
                : default;
    }
}
