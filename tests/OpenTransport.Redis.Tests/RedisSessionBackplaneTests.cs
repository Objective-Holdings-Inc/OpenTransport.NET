using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using StackExchange.Redis;
using TUnit.Core;

namespace OpenTransport.Redis.Tests;

internal sealed class RedisSessionBackplaneTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private static readonly byte[] MalformedRevocationPayload = [0xFF, 0x00, 0x01];

    [Test]
    public async Task TwoHosts_ShareGroupFanOut()
    {
        var broker = new FakeRedisBroker();
        await using var hostA = new RedisSessionBackplane(broker.CreateHostTransport());
        await using var hostB = new RedisSessionBackplane(broker.CreateHostTransport());

        var receivedOnA = Channel.CreateUnbounded<string>();
        var receivedOnB = Channel.CreateUnbounded<string>();

        await using var subA = await hostA.SubscribeAsync(
            "group:shared",
            (payload, _) =>
            {
                _ = receivedOnA.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );
        await using var subB = await hostB.SubscribeAsync(
            "group:shared",
            (payload, _) =>
            {
                _ = receivedOnB.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        await hostA.PublishAsync("group:shared", Encoding.UTF8.GetBytes("event-from-a"));
        await hostB.PublishAsync("group:shared", Encoding.UTF8.GetBytes("event-from-b"));

        using var cts = new CancellationTokenSource(TestTimeout);
        AssertEqual("event-from-a", await receivedOnA.Reader.ReadAsync(cts.Token));
        AssertEqual("event-from-b", await receivedOnA.Reader.ReadAsync(cts.Token));
        AssertEqual("event-from-a", await receivedOnB.Reader.ReadAsync(cts.Token));
        AssertEqual("event-from-b", await receivedOnB.Reader.ReadAsync(cts.Token));
    }

    [Test]
    public async Task PrivatePerUserGroup_NeverLeaksToSharedGroup()
    {
        var broker = new FakeRedisBroker();
        await using var hostA = new RedisSessionBackplane(broker.CreateHostTransport());
        await using var hostB = new RedisSessionBackplane(broker.CreateHostTransport());

        var sharedInbox = Channel.CreateUnbounded<string>();
        var userAInbox = Channel.CreateUnbounded<string>();
        var userBInbox = Channel.CreateUnbounded<string>();

        await using var sharedSub = await hostB.SubscribeAsync(
            "room:lobby",
            (payload, _) =>
            {
                _ = sharedInbox.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );
        await using var userASub = await hostB.SubscribeAsync(
            "user:alice",
            (payload, _) =>
            {
                _ = userAInbox.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );
        await using var userBSub = await hostB.SubscribeAsync(
            "user:bob",
            (payload, _) =>
            {
                _ = userBInbox.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        await hostA.PublishAsync("user:alice", Encoding.UTF8.GetBytes("secret-alice-only"));

        using var cts = new CancellationTokenSource(TestTimeout);
        AssertEqual("secret-alice-only", await userAInbox.Reader.ReadAsync(cts.Token));
        AssertTrue(
            !sharedInbox.Reader.TryRead(out _),
            "Private per-user payload must never leak to a shared group."
        );
        AssertTrue(
            !userBInbox.Reader.TryRead(out _),
            "Private per-user payload must never leak to another user's group."
        );
    }

    [Test]
    public async Task PerConnectionProjectionCallback_EmitsDistinctBytesPerViewer()
    {
        var broker = new FakeRedisBroker();
        await using var hostA = new RedisSessionBackplane(broker.CreateHostTransport());
        await using var hostB = new RedisSessionBackplane(broker.CreateHostTransport());

        var viewerAdminWire = Channel.CreateUnbounded<byte[]>();
        var viewerGuestWire = Channel.CreateUnbounded<byte[]>();

        await using var adminSub = await hostB.SubscribeAsync(
            "doc:42",
            (payload, _) =>
            {
                var raw = Encoding.UTF8.GetString(payload.Span);
                var projected = Encoding.UTF8.GetBytes($"admin:{raw}:full");
                _ = viewerAdminWire.Writer.TryWrite(projected);
                return ValueTask.CompletedTask;
            }
        );
        await using var guestSub = await hostB.SubscribeAsync(
            "doc:42",
            (payload, _) =>
            {
                var raw = Encoding.UTF8.GetString(payload.Span);
                var projected = Encoding.UTF8.GetBytes($"guest:{raw}:redacted");
                _ = viewerGuestWire.Writer.TryWrite(projected);
                return ValueTask.CompletedTask;
            }
        );

        await hostA.PublishAsync("doc:42", Encoding.UTF8.GetBytes("rev-7"));

        using var cts = new CancellationTokenSource(TestTimeout);
        var adminBytes = await viewerAdminWire.Reader.ReadAsync(cts.Token);
        var guestBytes = await viewerGuestWire.Reader.ReadAsync(cts.Token);

        AssertEqual("admin:rev-7:full", Encoding.UTF8.GetString(adminBytes));
        AssertEqual("guest:rev-7:redacted", Encoding.UTF8.GetString(guestBytes));
        AssertTrue(
            !adminBytes.AsSpan().SequenceEqual(guestBytes),
            "Per-viewer projections must emit distinct wire bytes."
        );
    }

    [Test]
    public async Task ReconnectedSignal_FiresOnSimulatedDisconnectAndRestore()
    {
        var broker = new FakeRedisBroker();
        var transportA = broker.CreateHostTransport();
        var transportB = broker.CreateHostTransport();
        await using var hostA = new RedisSessionBackplane(transportA);
        await using var hostB = new RedisSessionBackplane(transportB);

        var reconnectedCount = 0;
        var reconnectedSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        // Throwing listener must be isolated so subsequent listeners still run.
        hostB.Reconnected += () => throw new InvalidOperationException("Listener fault.");
        hostB.Reconnected += () =>
        {
            _ = Interlocked.Increment(ref reconnectedCount);
            _ = reconnectedSignal.TrySetResult();
        };

        var received = Channel.CreateUnbounded<string>();
        await using var sub = await hostB.SubscribeAsync(
            "stream:cursor",
            (payload, _) =>
            {
                _ = received.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        transportB.SimulateDisconnect();
        await hostA.PublishAsync("stream:cursor", Encoding.UTF8.GetBytes("missed-while-offline"));
        AssertTrue(
            !received.Reader.TryRead(out _),
            "Disconnected host must not receive messages published during outage."
        );

        transportB.SimulateRestore();
        await reconnectedSignal.Task.WaitAsync(TestTimeout);
        AssertEqual(1, Volatile.Read(ref reconnectedCount));

        await hostA.PublishAsync("stream:cursor", Encoding.UTF8.GetBytes("after-restore"));
        using var cts = new CancellationTokenSource(TestTimeout);
        AssertEqual("after-restore", await received.Reader.ReadAsync(cts.Token));
    }

    [Test]
    public async Task SlowAndThrowingSubscribers_DropAndIsolateNonBlocking()
    {
        var broker = new FakeRedisBroker();
        await using var hostA = new RedisSessionBackplane(broker.CreateHostTransport());
        await using var hostB = new RedisSessionBackplane(
            broker.CreateHostTransport(),
            new RedisSessionBackplaneOptions { SubscriberQueueCapacity = 2 }
        );

        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowReceivedCount = 0;
        var throwingCount = 0;
        var fastReceived = Channel.CreateUnbounded<int>();

        await using var slowSub = await hostB.SubscribeAsync(
            "group:burst",
            async (_, ct) =>
            {
                _ = Interlocked.Increment(ref slowReceivedCount);
                _ = slowStarted.TrySetResult();
                await releaseSlow.Task.WaitAsync(ct);
            }
        );
        await using var throwingSub = await hostB.SubscribeAsync(
            "group:burst",
            (_, _) =>
            {
                _ = Interlocked.Increment(ref throwingCount);
                throw new InvalidOperationException("Boom from faulting subscriber.");
            }
        );
        await using var fastSub = await hostB.SubscribeAsync(
            "group:burst",
            (payload, _) =>
            {
                _ = fastReceived.Writer.TryWrite(BitConverter.ToInt32(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        // Prime slow subscriber so it blocks inside its callback.
        await hostA.PublishAsync("group:burst", BitConverter.GetBytes(0));
        await slowStarted.Task.WaitAsync(TestTimeout);

        // Publish more than the bounded queue capacity (2). Publish and fast delivery must not block.
        const int burst = 16;
        for (var i = 1; i <= burst; i++)
        {
            await hostA.PublishAsync("group:burst", BitConverter.GetBytes(i));
        }

        using var cts = new CancellationTokenSource(TestTimeout);
        for (var i = 0; i <= burst; i++)
        {
            var value = await fastReceived.Reader.ReadAsync(cts.Token);
            AssertEqual(i, value);
        }

        // Release slow subscriber; because queue capacity is 2, it must have dropped the overflow.
        _ = releaseSlow.TrySetResult();
        await slowSub.DisposeAsync();

        AssertTrue(
            Volatile.Read(ref slowReceivedCount) < burst + 1,
            "Slow subscriber must have dropped overflow messages instead of buffering unboundedly."
        );
        AssertTrue(
            Volatile.Read(ref throwingCount) >= 1,
            "Faulting subscriber must have been invoked and isolated."
        );
    }

    [Test]
    public async Task RefCountedGroupUnsubscribe_CleansUpRedisSubscription()
    {
        var broker = new FakeRedisBroker();
        var transport = broker.CreateHostTransport();
        await using var host = new RedisSessionBackplane(
            transport,
            new RedisSessionBackplaneOptions { ChannelPrefix = "ot-test" }
        );

        const string expectedChannel = "ot-test:g:team:42";

        var sub1 = await host.SubscribeAsync("team:42", (_, _) => ValueTask.CompletedTask);
        AssertEqual(1, transport.SubscribeCalls);
        AssertEqual(0, transport.UnsubscribeCalls);
        AssertEqual(1, broker.SubscriberCount(expectedChannel));

        // Second local subscriber for the same group reuses the existing Redis subscription.
        var sub2 = await host.SubscribeAsync("team:42", (_, _) => ValueTask.CompletedTask);
        AssertEqual(1, transport.SubscribeCalls);
        AssertEqual(0, transport.UnsubscribeCalls);
        AssertEqual(1, broker.SubscriberCount(expectedChannel));

        // Disposing the first subscriber keeps the Redis subscription alive.
        await sub1.DisposeAsync();
        AssertEqual(0, transport.UnsubscribeCalls);
        AssertEqual(1, broker.SubscriberCount(expectedChannel));

        // Disposing the last subscriber unsubscribes from Redis cleanly.
        await sub2.DisposeAsync();
        AssertEqual(1, transport.UnsubscribeCalls);
        AssertEqual(0, broker.SubscriberCount(expectedChannel));
        AssertEqual(0, broker.ActiveChannels.Count);

        // Idempotent second dispose does not double-unsubscribe.
        await sub2.DisposeAsync();
        AssertEqual(1, transport.UnsubscribeCalls);

        // Re-subscribing after cleanup subscribes cleanly on Redis again.
        await using var sub3 = await host.SubscribeAsync(
            "team:42",
            (_, _) => ValueTask.CompletedTask
        );
        AssertEqual(2, transport.SubscribeCalls);
        AssertEqual(1, broker.SubscriberCount(expectedChannel));
    }

    [Test]
    public async Task CrossHostRevocation_InvokesBothHosts_AndIgnoresMalformedWirePayload()
    {
        var broker = new FakeRedisBroker();
        var transportA = broker.CreateHostTransport();
        var transportB = broker.CreateHostTransport();
        var options = new RedisSessionBackplaneOptions { ChannelPrefix = "ot-rev" };

        await using var hostA = new RedisSessionBackplane(transportA, options);
        await using var hostB = new RedisSessionBackplane(transportB, options);

        var revocationsA = Channel.CreateUnbounded<(string Subject, string Issuer)>();
        var revocationsB = Channel.CreateUnbounded<(string Subject, string Issuer)>();

        var regA = await hostA.SubscribeRevocationsAsync((subject, issuer, _) =>
        {
            _ = revocationsA.Writer.TryWrite((subject, issuer));
            return ValueTask.CompletedTask;
        });
        var regB = await hostB.SubscribeRevocationsAsync((subject, issuer, _) =>
        {
            _ = revocationsB.Writer.TryWrite((subject, issuer));
            return ValueTask.CompletedTask;
        });

        AssertEqual(2, broker.SubscriberCount("ot-rev:revoke"));

        // Malformed wire payload must fail closed without crashing subscriber loop.
        broker.InjectRawMessage("ot-rev:revoke", MalformedRevocationPayload);

        const string subject = "urn:user:42:unicode-\u00e9";
        const string issuer = "https://auth.example.invalid:8443/realm";
        await hostA.PublishRevokeSubjectAsync(subject, issuer);

        using var cts = new CancellationTokenSource(TestTimeout);
        var gotA = await revocationsA.Reader.ReadAsync(cts.Token);
        var gotB = await revocationsB.Reader.ReadAsync(cts.Token);

        AssertEqual(subject, gotA.Subject);
        AssertEqual(issuer, gotA.Issuer);
        AssertEqual(subject, gotB.Subject);
        AssertEqual(issuer, gotB.Issuer);

        await regA.DisposeAsync();
        await regB.DisposeAsync();
        AssertEqual(0, broker.SubscriberCount("ot-rev:revoke"));
    }

    [Test]
    public async Task InvalidOptions_Arguments_AndDisposedBackplane_FailClosed()
    {
        var broker = new FakeRedisBroker();

        AssertThrows<ArgumentNullException>(() =>
            _ = new RedisSessionBackplane((IConnectionMultiplexer)null!)
        );
        AssertThrows<ArgumentNullException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = null! }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = "   " }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = ":leading" }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = "trailing:" }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = "has*wildcard" }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { ChannelPrefix = "has space" }
            )
        );
        AssertThrows<ArgumentException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions
                {
                    ChannelPrefix = new string('a', RedisSessionBackplaneOptions.MaximumChannelPrefixLength + 1),
                }
            )
        );
        AssertThrows<ArgumentOutOfRangeException>(() =>
            _ = new RedisSessionBackplane(
                broker.CreateHostTransport(),
                new RedisSessionBackplaneOptions { SubscriberQueueCapacity = 0 }
            )
        );

        var backplane = new RedisSessionBackplane(broker.CreateHostTransport());
        await AssertThrowsAsync<ArgumentNullException>(() =>
            backplane.PublishAsync(null!, ReadOnlyMemory<byte>.Empty).AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishAsync("", ReadOnlyMemory<byte>.Empty).AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.SubscribeAsync(" ", (_, _) => ValueTask.CompletedTask).AsTask()
        );
        await AssertThrowsAsync<ArgumentNullException>(() =>
            backplane.SubscribeAsync("g", null!).AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishRevokeSubjectAsync("", "issuer").AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishRevokeSubjectAsync("sub", "").AsTask()
        );
        await AssertThrowsAsync<ArgumentNullException>(() =>
            backplane.SubscribeRevocationsAsync(null!).AsTask()
        );

        await backplane.DisposeAsync();
        await backplane.DisposeAsync(); // Idempotent.

        await AssertThrowsAsync<ObjectDisposedException>(() =>
            backplane.PublishAsync("g", ReadOnlyMemory<byte>.Empty).AsTask()
        );
        await AssertThrowsAsync<ObjectDisposedException>(() =>
            backplane.SubscribeAsync("g", (_, _) => ValueTask.CompletedTask).AsTask()
        );
        await AssertThrowsAsync<ObjectDisposedException>(() =>
            backplane.PublishRevokeSubjectAsync("sub", "issuer").AsTask()
        );
        await AssertThrowsAsync<ObjectDisposedException>(() =>
            backplane.SubscribeRevocationsAsync((_, _, _) => ValueTask.CompletedTask).AsTask()
        );
    }

    [Test]
    public void ServiceCollectionExtensions_ValidateArgumentsFailClosed()
    {
        var services = new ServiceCollection();
        AssertThrows<ArgumentNullException>(() =>
            _ = RedisSessionBackplaneServiceCollectionExtensions.AddOpenTransportRedisBackplane(
                null!
            )
        );
        AssertThrows<ArgumentNullException>(() =>
            _ = services.AddOpenTransportRedisBackplane((RedisSessionBackplaneOptions)null!)
        );
        AssertThrows<ArgumentNullException>(() =>
            _ = services.AddOpenTransportRedisBackplane((IConnectionMultiplexer)null!)
        );
        AssertThrows<ArgumentException>(() =>
            _ = services.AddOpenTransportRedisBackplane(
                new RedisSessionBackplaneOptions { ChannelPrefix = "bad*prefix" }
            )
        );
        AssertThrows<ArgumentOutOfRangeException>(() =>
            _ = services.AddOpenTransportRedisBackplane(
                new RedisSessionBackplaneOptions { SubscriberQueueCapacity = -1 }
            )
        );

        _ = services.AddOpenTransportRedisBackplane();
        AssertTrue(
            services.Count >= 2,
            "AddOpenTransportRedisBackplane must register RedisSessionBackplane and ISessionBackplane."
        );
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
        }
    }

    private static void AssertThrows<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(TException).Name} was not thrown.");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(TException).Name} was not thrown.");
    }
}
