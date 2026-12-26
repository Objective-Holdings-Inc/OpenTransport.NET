using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Redis.Tests;

internal sealed class InMemorySessionBackplaneTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task GroupFanOut_AndPerUserGroupIsolation()
    {
        await using var backplane = new InMemorySessionBackplane();
        var sharedReceived = Channel.CreateUnbounded<string>();
        var userAReceived = Channel.CreateUnbounded<string>();
        var userBReceived = Channel.CreateUnbounded<string>();

        await using var subShared = await backplane.SubscribeAsync(
            "room:alpha",
            (payload, _) =>
            {
                _ = sharedReceived.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );
        await using var subUserA = await backplane.SubscribeAsync(
            "user:subject-a",
            (payload, _) =>
            {
                _ = userAReceived.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );
        await using var subUserB = await backplane.SubscribeAsync(
            "user:subject-b",
            (payload, _) =>
            {
                _ = userBReceived.Writer.TryWrite(Encoding.UTF8.GetString(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        await backplane.PublishAsync("user:subject-a", Encoding.UTF8.GetBytes("private-for-a"));
        await backplane.PublishAsync("room:alpha", Encoding.UTF8.GetBytes("shared-event"));

        using var cts = new CancellationTokenSource(TestTimeout);
        var privateMsg = await userAReceived.Reader.ReadAsync(cts.Token);
        var sharedMsg = await sharedReceived.Reader.ReadAsync(cts.Token);

        AssertEqual("private-for-a", privateMsg);
        AssertEqual("shared-event", sharedMsg);
        AssertTrue(!userBReceived.Reader.TryRead(out _), "User B must not receive User A or room events.");
        AssertTrue(!sharedReceived.Reader.TryRead(out _), "Shared group must not receive private events.");
    }

    [Test]
    public async Task SlowAndThrowingSubscribers_DoNotStallFastSubscribers()
    {
        await using var backplane = new InMemorySessionBackplane(subscriberQueueCapacity: 2);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastReceived = Channel.CreateUnbounded<int>();
        var throwCount = 0;

        await using var slowSub = await backplane.SubscribeAsync(
            "group:isolated",
            async (_, ct) =>
            {
                _ = slowStarted.TrySetResult();
                await releaseSlow.Task.WaitAsync(ct);
            }
        );
        await using var throwingSub = await backplane.SubscribeAsync(
            "group:isolated",
            (_, _) =>
            {
                _ = Interlocked.Increment(ref throwCount);
                throw new InvalidOperationException("Simulated subscriber fault.");
            }
        );
        await using var fastSub = await backplane.SubscribeAsync(
            "group:isolated",
            (payload, _) =>
            {
                _ = fastReceived.Writer.TryWrite(BitConverter.ToInt32(payload.Span));
                return ValueTask.CompletedTask;
            }
        );

        await backplane.PublishAsync("group:isolated", BitConverter.GetBytes(0));
        await slowStarted.Task.WaitAsync(TestTimeout);

        const int messageCount = 12;
        for (var i = 1; i <= messageCount; i++)
        {
            await backplane.PublishAsync("group:isolated", BitConverter.GetBytes(i));
        }

        using var cts = new CancellationTokenSource(TestTimeout);
        var seen = new List<int>();
        for (var i = 0; i <= messageCount; i++)
        {
            seen.Add(await fastReceived.Reader.ReadAsync(cts.Token));
        }

        AssertEqual(messageCount + 1, seen.Count);
        for (var i = 0; i <= messageCount; i++)
        {
            AssertEqual(i, seen[i]);
        }

        AssertTrue(Volatile.Read(ref throwCount) >= 1, "Throwing subscriber must have been invoked.");
        _ = releaseSlow.TrySetResult();
    }

    [Test]
    public async Task Revocation_DeliversAndCleansUpOnDispose()
    {
        await using var backplane = new InMemorySessionBackplane();
        var revocations = Channel.CreateUnbounded<(string Subject, string Issuer)>();

        var handle = await backplane.SubscribeRevocationsAsync((subject, issuer, _) =>
        {
            _ = revocations.Writer.TryWrite((subject, issuer));
            return ValueTask.CompletedTask;
        });

        await backplane.PublishRevokeSubjectAsync("sub-1", "https://issuer.example");
        using var cts = new CancellationTokenSource(TestTimeout);
        var received = await revocations.Reader.ReadAsync(cts.Token);
        AssertEqual("sub-1", received.Subject);
        AssertEqual("https://issuer.example", received.Issuer);

        await handle.DisposeAsync();
        await backplane.PublishRevokeSubjectAsync("sub-2", "https://issuer.example");
        AssertTrue(!revocations.Reader.TryRead(out _), "Disposed revocation handler must not receive events.");
    }

    [Test]
    public async Task InvalidArguments_AndDisposedBackplane_FailClosed()
    {
        AssertThrows<ArgumentOutOfRangeException>(() => _ = new InMemorySessionBackplane(0));
        AssertThrows<ArgumentOutOfRangeException>(() => _ = new InMemorySessionBackplane(-5));

        var backplane = new InMemorySessionBackplane();
        await AssertThrowsAsync<ArgumentNullException>(() =>
            backplane.PublishAsync(null!, ReadOnlyMemory<byte>.Empty).AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishAsync("   ", ReadOnlyMemory<byte>.Empty).AsTask()
        );
        await AssertThrowsAsync<ArgumentNullException>(() =>
            backplane.SubscribeAsync("g", null!).AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishRevokeSubjectAsync("", "issuer").AsTask()
        );
        await AssertThrowsAsync<ArgumentException>(() =>
            backplane.PublishRevokeSubjectAsync("sub", " ").AsTask()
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
