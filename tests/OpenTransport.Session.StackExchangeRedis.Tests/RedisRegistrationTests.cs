// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTransport.Session;
using StackExchange.Redis;
using StackExchange.Redis.Maintenance;
using StackExchange.Redis.Profiling;
using TUnit.Core;

namespace OpenTransport.Session.StackExchangeRedis.Tests;

[NotInParallel("session-redis")]
internal sealed class RedisRegistrationTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    public void OptionsChannelPrefixSurvivesReassigningConfiguration()
    {
        var options = new RedisOptions { ChannelPrefix = RedisChannel.Literal("app-a:") };
        options.Configuration = ConfigurationOptions.Parse("127.0.0.1:6379");
        Expect.That(
            options.ChannelPrefix == RedisChannel.Literal("app-a:"),
            "ChannelPrefix retained after Configuration reassignment"
        );
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Constructor throws before the instance is returned."
    )]
    public void ChannelPrefixWithConnectionFactoryIsRefused()
    {
        var options = new RedisOptions
        {
            ChannelPrefix = RedisChannel.Literal("app-a:"),
            ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(null!),
        };
        Expect.Throws<ArgumentException>(() => _ = new RedisBackplane(options));
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Constructor throws before the instance is returned."
    )]
    public void ConfigurationChannelPrefixWithConnectionFactoryIsRefused()
    {
        var options = new RedisOptions
        {
            Configuration = ConfigurationOptions.Parse("127.0.0.1:6379,channelPrefix=app-a:"),
            ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(null!),
        };
        Expect.Throws<ArgumentException>(() => _ = new RedisBackplane(options));
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Constructor throws before the instance is returned."
    )]
    public void ConflictingChannelPrefixAndConfigurationPrefixIsRefused()
    {
        var options = new RedisOptions
        {
            ChannelPrefix = RedisChannel.Literal("app-a:"),
            Configuration = new ConfigurationOptions
            {
                EndPoints = { "127.0.0.1:6379" },
                ChannelPrefix = RedisChannel.Literal("app-b:"),
            },
        };
        Expect.Throws<ArgumentException>(() => _ = new RedisBackplane(options));
    }

    [Test]
    public async Task AddOpenTransportStackExchangeRedisRegistersAndReplacesBackplane()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOpenTransportBackplane, InMemoryBackplane>();
        services.AddOpenTransportStackExchangeRedis("127.0.0.1:6379");

        await using var provider = services.BuildServiceProvider();
        var backplane = provider.GetRequiredService<IOpenTransportBackplane>();
        Expect.That(backplane is RedisBackplane, "RedisBackplane replaced InMemoryBackplane");
    }

    [Test]
    public async Task AddOpenTransportStackExchangeRedisWithConfigureActionRegistersBackplane()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportStackExchangeRedis(options =>
        {
            options.Configuration.EndPoints.Add("127.0.0.1:6379");
            options.ChannelPrefix = RedisChannel.Literal("svc:");
        });

        await using var provider = services.BuildServiceProvider();
        var backplane = provider.GetRequiredService<IOpenTransportBackplane>();
        Expect.That(backplane is RedisBackplane, "RedisBackplane registered via configure action");
    }

    [Test]
    public async Task AddOpenTransportStackExchangeRedisBeforeTryAddInMemoryKeepsRedis()
    {
        var services = new ServiceCollection();
        services.AddOpenTransportStackExchangeRedis("127.0.0.1:6379");
        services.TryAddSingleton<IOpenTransportBackplane, InMemoryBackplane>();

        await using var provider = services.BuildServiceProvider();
        var backplane = provider.GetRequiredService<IOpenTransportBackplane>();
        Expect.That(backplane is RedisBackplane, "RedisBackplane kept when TryAdd runs after it");
    }

    [Test]
    public async Task EmptyEndpointsWithoutFactoryFailsClearly()
    {
        await using var backplane = new RedisBackplane(new RedisOptions());
        await ExpectThrowsAsync<InvalidOperationException>(() =>
            backplane.PublishAsync("hub:test", new byte[] { 1 }, CancellationToken.None).AsTask()
        );
    }

    [Test]
    public async Task ConnectionFactoryReturningNullFailsClearly()
    {
        var options = new RedisOptions
        {
            ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(null!),
        };
        await using var backplane = new RedisBackplane(options);
        await ExpectThrowsAsync<InvalidOperationException>(() =>
            backplane.PublishAsync("hub:test", new byte[] { 1 }, CancellationToken.None).AsTask()
        );
    }

    [Test]
    public async Task DisposeAsyncDoesNotRethrowFaultedInFlightConnect()
    {
        var connectStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var connectTcs = new TaskCompletionSource<IConnectionMultiplexer>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var options = new RedisOptions
        {
            ConnectionFactory = _ =>
            {
                connectStarted.TrySetResult();
                return connectTcs.Task;
            },
        };
        var backplane = new RedisBackplane(options);
        var publishTask = backplane
            .PublishAsync("hub:test", new byte[] { 1 }, CancellationToken.None)
            .AsTask();
        await connectStarted.Task.WaitAsync(Bound);

        // DisposeAsync snapshots the still-in-flight connect task synchronously before its first await.
        var disposeTask = backplane.DisposeAsync().AsTask();
        connectTcs.SetException(new InvalidOperationException("connect boom"));

        await disposeTask.WaitAsync(Bound);
        await ExpectThrowsAsync<InvalidOperationException>(() => publishTask.WaitAsync(Bound));
    }

    [Test]
    public async Task SubscribeThrowsOnDisposedBackplane()
    {
        var backplane = new RedisBackplane(new RedisOptions());
        await backplane.DisposeAsync();
        await ExpectThrowsAsync<ObjectDisposedException>(() =>
            backplane
                .SubscribeAsync("hub:test", new RecordingSubscriber(), CancellationToken.None)
                .AsTask()
        );
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task ReceiveQueueOverflowClearsPendingAndSignalsSingleGap()
    {
        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        var reconnectedCount = 0;
        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var subscriber = new RecordingSubscriber(() =>
        {
            Interlocked.Increment(ref reconnectedCount);
            reconnected.TrySetResult();
        });
        state.Subscribers = [new RedisBackplane.Subscription(null!, state, subscriber)];
        // Hold the worker busy so messages accumulate past MAX_PENDING_MESSAGES.
        state.Draining = true;

        for (var i = 0; i < RedisBackplane.MAX_PENDING_MESSAGES + 1; i++)
        {
            RedisBackplane.Enqueue(state, new byte[] { 1 });
        }

        Expect.That(state.GapPending, "overflow set GapPending");
        Expect.That(state.Pending.Count == 0, "overflow cleared pending queue");
        Expect.That(state.PendingBytes == 0, "overflow reset pending byte count");

        RedisBackplane.DrainWorker(state);
        await reconnected.Task.WaitAsync(Bound);
        Expect.That(
            Volatile.Read(ref reconnectedCount) == 1,
            "overflow emitted exactly one OnReconnected"
        );
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task RepeatedConnectionFailedRaisesOnReconnectedEachTime()
    {
        var subscriber = new FakeSubscriber();
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);

        var firstReconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondReconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reconnectedCount = 0;
        var channelSubscriber = new RecordingSubscriber(() =>
        {
            var count = Interlocked.Increment(ref reconnectedCount);
            if (count == 1)
            {
                firstReconnected.TrySetResult();
            }
            else if (count == 2)
            {
                secondReconnected.TrySetResult();
            }
        });

        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        state.Subscribers = [new RedisBackplane.Subscription(backplane, state, channelSubscriber)];
        backplane.Channels.Add("ch", state);

        // Hold the first multiplexer check so we confirm MarkGap schedules off the event thread.
        using var checkGate = new ManualResetEventSlim(initialState: false);
        subscriber.SetCheckGate(checkGate);
        bool checkCompletedDuringEvent;
        try
        {
            multiplexer.RaiseConnectionFailed(ConnectionType.Subscription);
            checkCompletedDuringEvent = subscriber.CheckCompleted;
        }
        finally
        {
            checkGate.Set();
        }

        await firstReconnected.Task.WaitAsync(Bound);
        Expect.That(!checkCompletedDuringEvent, "multiplexer check ran off the event thread");
        subscriber.SetCheckGate(null);

        // A second outage must still start confirmation (fails if Task.CompletedTask was cached).
        multiplexer.RaiseConnectionFailed(ConnectionType.Subscription);
        await secondReconnected.Task.WaitAsync(Bound);
        Expect.That(Volatile.Read(ref reconnectedCount) == 2, "both outages raised OnReconnected");
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task InteractiveConnectionFailedDoesNotMarkGapWithoutSharedSubscription()
    {
        var subscriber = new FakeSubscriber();
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);

        var reconnected = false;
        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        state.Subscribers =
        [
            new RedisBackplane.Subscription(
                backplane,
                state,
                new RecordingSubscriber(() => reconnected = true)
            ),
        ];
        backplane.Channels.Add("ch", state);

        multiplexer.RaiseConnectionFailed(ConnectionType.Interactive);
        lock (state.Gate)
        {
            Expect.That(!state.NeedsReconnect, "interactive-only failure did not mark a gap");
        }

        Expect.That(!reconnected, "interactive-only failure did not raise OnReconnected");
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task ConnectionFailedOnUnrelatedEndpointDoesNotMarkGap()
    {
        var subscriber = new FakeSubscriber();
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);

        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        state.LastSubscribedEndpoint = new IPEndPoint(IPAddress.Loopback, 6379);
        state.Subscribers =
        [
            new RedisBackplane.Subscription(backplane, state, new RecordingSubscriber()),
        ];
        backplane.Channels.Add("ch", state);

        multiplexer.RaiseConnectionFailed(
            ConnectionType.Subscription,
            new IPEndPoint(IPAddress.Loopback, 6380)
        );
        lock (state.Gate)
        {
            Expect.That(
                !state.NeedsReconnect,
                "failure on an endpoint that does not carry the channel did not mark a gap"
            );
        }
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task ConnectionFailedAfterFailoverResubscribeStillMarksGap()
    {
        var endpointA = new IPEndPoint(IPAddress.Loopback, 6379);
        var endpointB = new IPEndPoint(IPAddress.Loopback, 6380);
        var subscriber = new FakeSubscriber { SubscribedEndpointOverride = endpointB };
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);

        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        state.LastSubscribedEndpoint = endpointA;
        state.Subscribers =
        [
            new RedisBackplane.Subscription(
                backplane,
                state,
                new RecordingSubscriber(() => reconnected.TrySetResult())
            ),
        ];
        backplane.Channels.Add("ch", state);

        // StackExchange.Redis can finish SUBSCRIBE on B before ConnectionFailed(A) runs.
        multiplexer.RaiseConnectionFailed(ConnectionType.Subscription, endpointA);
        await reconnected.Task.WaitAsync(Bound);
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
        Justification = "ConnectionFactory returns the same FakeMultiplexer instance the test raises events on; RedisBackplane owns and disposes it after the test awaits PublishAsync and OnReconnected."
    )]
    public async Task ConnectionFactorySharedSubscriptionInteractiveFailureRaisesOnReconnected()
    {
        var subscriber = new FakeSubscriber();
        var multiplexer = new FakeMultiplexer(
            subscriber,
            configuration: "127.0.0.1:6379,sharedSubscriptionConnection=true"
        );
        var options = new RedisOptions
        {
            ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(multiplexer),
        };
        await using var backplane = new RedisBackplane(options);

        // Trigger ConnectCoreAsync so ResolveSharedSubscriptionConnection reads the multiplexer string.
        await ExpectThrowsAsync<NotSupportedException>(() =>
            backplane.PublishAsync("ch", new byte[] { 1 }, CancellationToken.None).AsTask()
        );

        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        state.LastSubscribedEndpoint = new IPEndPoint(IPAddress.Loopback, 6379);
        state.Subscribers =
        [
            new RedisBackplane.Subscription(
                backplane,
                state,
                new RecordingSubscriber(() => reconnected.TrySetResult())
            ),
        ];
        backplane.Channels.Add("ch", state);

        multiplexer.RaiseConnectionFailed(ConnectionType.Interactive);
        await reconnected.Task.WaitAsync(Bound);
    }

    [Test]
    public async Task CancelledThenFailedSubscribeKeepsChannelEntryUntilCleanupCompletes()
    {
        var subscribeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var subscribeTcs = new TaskCompletionSource<ChannelMessageQueue>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var unsubscribeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var unsubscribeTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var subscriber = new FakeSubscriber
        {
            OnSubscribeAsync = () =>
            {
                subscribeStarted.TrySetResult();
                return subscribeTcs.Task;
            },
            OnUnsubscribeAsync = () =>
            {
                unsubscribeStarted.TrySetResult();
                return unsubscribeTcs.Task;
            },
        };
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);

        using var ctsA = new CancellationTokenSource();
        var subATask = backplane
            .SubscribeAsync("ch", new RecordingSubscriber(), ctsA.Token)
            .AsTask();
        await subscribeStarted.Task.WaitAsync(Bound);

        await ctsA.CancelAsync();
        await ExpectThrowsAsync<OperationCanceledException>(() => subATask.WaitAsync(Bound));
        Expect.That(
            backplane.Channels.ContainsKey("ch"),
            "channel entry stays registered while subscribe is in flight"
        );

        // A second subscriber joins the in-flight attempt instead of creating a second queue.
        var subBTask = backplane
            .SubscribeAsync("ch", new RecordingSubscriber(), CancellationToken.None)
            .AsTask();
        Expect.That(
            subscriber.SubscribeCallCount == 1,
            "second subscriber joined the existing subscribe attempt"
        );

        subscribeTcs.SetException(new InvalidOperationException("subscribe boom"));
        await unsubscribeStarted.Task.WaitAsync(Bound);
        Expect.That(
            backplane.Channels.ContainsKey("ch"),
            "channel entry stays registered during failed-subscribe cleanup"
        );

        unsubscribeTcs.SetResult();
        await ExpectThrowsAsync<InvalidOperationException>(() => subBTask.WaitAsync(Bound));
        Expect.That(
            !backplane.Channels.ContainsKey("ch"),
            "channel entry removed after cleanup completes"
        );
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Subscription is stored on ChannelState for the duration of the fake-multiplexer test and is not a live Redis lease."
    )]
    public async Task OversizedReceivedMessageTriggersGapWithoutBuffering()
    {
        var state = new RedisBackplane.ChannelState("ch", RedisChannel.Literal("ch"));
        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var receivedMessage = false;
        var subscriber = new RecordingSubscriber(
            () => reconnected.TrySetResult(),
            () => receivedMessage = true
        );
        state.Subscribers = [new RedisBackplane.Subscription(null!, state, subscriber)];

        var oversized = new byte[RedisBackplane.MAX_RECEIVED_MESSAGE_BYTES + 1];
        RedisBackplane.Enqueue(state, oversized);

        await reconnected.Task.WaitAsync(Bound);
        Expect.That(!receivedMessage, "oversized message was never delivered");
        Expect.That(state.Pending.Count == 0, "oversized message was never buffered");
    }

    [Test]
    public async Task PublishAsyncRefusesOversizedMessage()
    {
        var subscriber = new FakeSubscriber();
        await using var multiplexer = new FakeMultiplexer(subscriber);
        await using var backplane = new RedisBackplane(multiplexer, TimeProvider.System);
        var oversized = new byte[RedisBackplane.MAX_RECEIVED_MESSAGE_BYTES + 1];
        await ExpectThrowsAsync<ArgumentOutOfRangeException>(() =>
            backplane.PublishAsync("ch", oversized, CancellationToken.None).AsTask()
        );
    }

    private static async Task ExpectThrowsAsync<T>(Func<Task> action)
        where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(T).Name} was not thrown");
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "ConnectionFactory returns the FakeMultiplexer under test; RedisBackplane owns disposal after the failed connect."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
        Justification = "The ConnectionFactory task completes synchronously with the same FakeMultiplexer instance observed by the test."
    )]
    public async Task ConnectCoreAsyncGetSubscriberThrowDisposesConnectionAndFailsWaiters()
    {
        var subscriber = new FakeSubscriber();
        var multiplexer = new FakeMultiplexer(subscriber)
        {
            GetSubscriberOverride = () => throw new InvalidOperationException("subscriber boom"),
        };
        var options = new RedisOptions
        {
            ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(multiplexer),
        };
        await using var backplane = new RedisBackplane(options);

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            backplane.PublishAsync("ch", new byte[] { 1 }, CancellationToken.None).AsTask()
        );
        Expect.That(multiplexer.WasDisposed, "failed connect disposed the multiplexer");
        await backplane.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "ConnectionFactory returns the FakeMultiplexer under test; RedisBackplane owns disposal."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
        Justification = "The ConnectionFactory task completes with the same FakeMultiplexer instance observed by the test."
    )]
    public async Task DisposeAsyncDuringConnectCoreAsyncDetachesEvents()
    {
        var subscriber = new FakeSubscriber();
        var connectStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseConnect = new TaskCompletionSource<IConnectionMultiplexer>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var multiplexer = new FakeMultiplexer(subscriber);
        var options = new RedisOptions
        {
            ConnectionFactory = async _ =>
            {
                connectStarted.TrySetResult();
                return await releaseConnect.Task.ConfigureAwait(false);
            },
        };
        var backplane = new RedisBackplane(options);
        var publishTask = backplane
            .PublishAsync("ch", new byte[] { 1 }, CancellationToken.None)
            .AsTask();
        await connectStarted.Task.WaitAsync(Bound);

        var disposeTask = backplane.DisposeAsync().AsTask();
        releaseConnect.TrySetResult(multiplexer);
        await disposeTask.WaitAsync(Bound);
        await ExpectThrowsAsync<ObjectDisposedException>(() => publishTask.WaitAsync(Bound));
        Expect.That(
            multiplexer.ConnectionFailedHandlerCount == 0,
            "DisposeAsync during connect left no ConnectionFailed handlers attached"
        );
    }

    private sealed class RecordingSubscriber(Action? onReconnected = null, Action? onMessage = null)
        : IOpenTransportBackplaneSubscriber
    {
        public void OnMessage(ReadOnlyMemory<byte> message) => onMessage?.Invoke();

        public void OnReconnected() => onReconnected?.Invoke();
    }

    private sealed class FakeMultiplexer(
        FakeSubscriber subscriber,
        string configuration = "127.0.0.1:6379"
    ) : IConnectionMultiplexer
    {
        private static readonly IPEndPoint FakeEndPoint = new(IPAddress.Loopback, 6379);
        private int _disposed;

        public string ClientName => "fake";

        public string Configuration { get; } = configuration;

        public Func<ISubscriber>? GetSubscriberOverride { get; set; }

        public bool WasDisposed => Volatile.Read(ref _disposed) != 0;

        // Count live handlers (not add/remove increments): ConnectCoreAsync and DisposeAsync may
        // both DetachEvents when dispose races connect, and -= is a no-op once already removed.
        public int ConnectionFailedHandlerCount =>
            _connectionFailed?.GetInvocationList().Length ?? 0;

        public int TimeoutMilliseconds => 5000;

        public long OperationCount => 0;

        [Obsolete("Deprecated on IConnectionMultiplexer.", error: false)]
        public bool PreserveAsyncOrder
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public bool IsConnected => true;

        string IConnectionMultiplexer.ToString() => Configuration;

        public bool IsConnecting => false;

        [Obsolete("Deprecated on IConnectionMultiplexer.", error: true)]
        public bool IncludeDetailInExceptions
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public int StormLogThreshold
        {
            get => 0;
            set { }
        }

        public event EventHandler<RedisErrorEventArgs>? ErrorMessage
        {
            add { }
            remove { }
        }

        public event EventHandler<ConnectionFailedEventArgs>? ConnectionFailed
        {
            add => _connectionFailed += value;
            remove => _connectionFailed -= value;
        }

        private event EventHandler<ConnectionFailedEventArgs>? _connectionFailed;

        public event EventHandler<InternalErrorEventArgs>? InternalError
        {
            add { }
            remove { }
        }

        public event EventHandler<ConnectionFailedEventArgs>? ConnectionRestored
        {
            add { }
            remove { }
        }

        public event EventHandler<EndPointEventArgs>? ConfigurationChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<EndPointEventArgs>? ConfigurationChangedBroadcast
        {
            add { }
            remove { }
        }

        public event EventHandler<ServerMaintenanceEvent>? ServerMaintenanceEvent
        {
            add { }
            remove { }
        }

        public event EventHandler<HashSlotMovedEventArgs>? HashSlotMoved
        {
            add { }
            remove { }
        }

        public void RaiseConnectionFailed(
            ConnectionType connectionType,
            EndPoint? endPoint = null
        ) =>
            _connectionFailed?.Invoke(
                this,
                new ConnectionFailedEventArgs(
                    this,
                    endPoint ?? FakeEndPoint,
                    connectionType,
                    ConnectionFailureType.SocketFailure,
                    new IOException("simulated failure"),
                    "fake"
                )
            );

        public void RegisterProfiler(Func<ProfilingSession?> profilingSessionProvider) =>
            throw new NotSupportedException();

        public ServerCounters GetCounters() => throw new NotSupportedException();

        public EndPoint[] GetEndPoints(bool configuredOnly = false) => [FakeEndPoint];

        public void Wait(Task task) => throw new NotSupportedException();

        public T Wait<T>(Task<T> task) => throw new NotSupportedException();

        public void WaitAll(params Task[] tasks) => throw new NotSupportedException();

        public int HashSlot(RedisKey key) => throw new NotSupportedException();

        public int HashSlot(RedisChannel channel) => throw new NotSupportedException();

        public ISubscriber GetSubscriber(object? asyncState = null)
        {
            if (GetSubscriberOverride is not null)
            {
                return GetSubscriberOverride();
            }

            return subscriber;
        }

        public IDatabase GetDatabase(int db = -1, object? asyncState = null) =>
            throw new NotSupportedException();

        public IServer GetServer(string host, int port, object? asyncState = null) =>
            throw new NotSupportedException();

        public IServer GetServer(string hostAndPort, object? asyncState = null) =>
            throw new NotSupportedException();

        public IServer GetServer(IPAddress host, int port) => throw new NotSupportedException();

        public IServer GetServer(EndPoint endpoint, object? asyncState = null) =>
            throw new NotSupportedException();

        public IServer GetServer(
            RedisKey key,
            object? asyncState = null,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public IServer[] GetServers() => throw new NotSupportedException();

        public Task<bool> ConfigureAsync(TextWriter? log = null) =>
            throw new NotSupportedException();

        public bool Configure(TextWriter? log = null) => throw new NotSupportedException();

        public string GetStatus() => "fake";

        public void GetStatus(TextWriter log) => throw new NotSupportedException();

        public void Close(bool allowCommandsToComplete = true) { }

        public Task CloseAsync(bool allowCommandsToComplete = true) => Task.CompletedTask;

        public string? GetStormLog() => null;

        public void ResetStormLog() { }

        public long PublishReconfigure(CommandFlags flags = CommandFlags.None) => 0;

        public Task<long> PublishReconfigureAsync(CommandFlags flags = CommandFlags.None) =>
            Task.FromResult(0L);

        public int GetHashSlot(RedisKey key) => throw new NotSupportedException();

        public void ExportConfiguration(
            Stream destination,
            ExportOptions options = ExportOptions.All
        ) => throw new NotSupportedException();

        public void AddLibraryNameSuffix(string suffix) { }

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSubscriber : ISubscriber
    {
        private static readonly IPEndPoint FakeEndPoint = new(IPAddress.Loopback, 6379);
        private ManualResetEventSlim? _checkGate;
        private int _checkCompleted;
        private int _subscribeCallCount;

        public Func<Task<ChannelMessageQueue>>? OnSubscribeAsync { get; set; }

        public Func<Task>? OnUnsubscribeAsync { get; set; }

        public EndPoint? SubscribedEndpointOverride { get; set; }

        public bool CheckCompleted => Volatile.Read(ref _checkCompleted) != 0;

        public int SubscribeCallCount => Volatile.Read(ref _subscribeCallCount);

        public void SetCheckGate(ManualResetEventSlim? gate) =>
            Volatile.Write(ref _checkGate, gate);

        public IConnectionMultiplexer Multiplexer => throw new NotSupportedException();

        public TimeSpan Ping(CommandFlags flags = CommandFlags.None) =>
            throw new NotSupportedException();

        public Task<TimeSpan> PingAsync(CommandFlags flags = CommandFlags.None) =>
            throw new NotSupportedException();

        public bool TryWait(Task task) => throw new NotSupportedException();

        public void Wait(Task task) => throw new NotSupportedException();

        public T Wait<T>(Task<T> task) => throw new NotSupportedException();

        public void WaitAll(params Task[] tasks) => throw new NotSupportedException();

        public EndPoint? IdentifyEndpoint(
            RedisChannel channel,
            CommandFlags flags = CommandFlags.None
        ) => FakeEndPoint;

        public Task<EndPoint?> IdentifyEndpointAsync(
            RedisChannel channel,
            CommandFlags flags = CommandFlags.None
        ) => Task.FromResult<EndPoint?>(FakeEndPoint);

        public bool IsConnected(RedisChannel channel = default)
        {
            var gate = Volatile.Read(ref _checkGate);
            if (gate is not null)
            {
                gate.Wait(Bound);
                Volatile.Write(ref _checkCompleted, 1);
            }

            return true;
        }

        public long Publish(
            RedisChannel channel,
            RedisValue message,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public Task<long> PublishAsync(
            RedisChannel channel,
            RedisValue message,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public void Subscribe(
            RedisChannel channel,
            Action<RedisChannel, RedisValue> handler,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public Task SubscribeAsync(
            RedisChannel channel,
            Action<RedisChannel, RedisValue> handler,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public ChannelMessageQueue Subscribe(
            RedisChannel channel,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public Task<ChannelMessageQueue> SubscribeAsync(
            RedisChannel channel,
            CommandFlags flags = CommandFlags.None
        )
        {
            Interlocked.Increment(ref _subscribeCallCount);
            return OnSubscribeAsync is not null
                ? OnSubscribeAsync()
                : throw new NotSupportedException();
        }

        public EndPoint? SubscribedEndpoint(RedisChannel channel) =>
            SubscribedEndpointOverride ?? FakeEndPoint;

        public void Unsubscribe(
            RedisChannel channel,
            Action<RedisChannel, RedisValue>? handler = null,
            CommandFlags flags = CommandFlags.None
        ) => throw new NotSupportedException();

        public Task UnsubscribeAsync(
            RedisChannel channel,
            Action<RedisChannel, RedisValue>? handler = null,
            CommandFlags flags = CommandFlags.None
        ) => OnUnsubscribeAsync is not null ? OnUnsubscribeAsync() : Task.CompletedTask;

        public void UnsubscribeAll(CommandFlags flags = CommandFlags.None) =>
            throw new NotSupportedException();

        public Task UnsubscribeAllAsync(CommandFlags flags = CommandFlags.None) =>
            throw new NotSupportedException();
    }
}

internal static class Expect
{
    internal static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal static void Throws<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(T).Name} was not thrown");
    }
}
