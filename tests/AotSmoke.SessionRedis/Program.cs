// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using OpenTransport.Session.StackExchangeRedis;
using StackExchange.Redis;

// Roots OpenTransport.Session.StackExchangeRedis and StackExchange.Redis pub/sub paths for Native AOT.
var services = new ServiceCollection();
services.AddOpenTransportStackExchangeRedis(options =>
{
    options.Configuration.EndPoints.Add("127.0.0.1:6379");
    options.ChannelPrefix = RedisChannel.Literal("ot-aot-smoke:");
});

var provider = services.BuildServiceProvider();
try
{
    var backplane = provider.GetRequiredService<IOpenTransportBackplane>();
    if (backplane is not RedisBackplane)
    {
        return 1;
    }

    var descriptor = new SmokeDescriptor();
    var context = new HubContext<SmokeHub>(backplane, descriptor, provider);
    // Root SubjectRevoker against an in-process backplane so Native AOT covers StartAsync without a live Redis.
    var memoryBackplane = new InMemoryBackplane();
    var revoker = new SubjectRevoker(
        memoryBackplane,
        static (_, _, _) => ValueTask.FromResult(false)
    );
    try
    {
        var groups = new GroupManager<SmokeHub>(context);
        await groups.DisposeAsync().ConfigureAwait(false);
        await revoker.StartAsync().ConfigureAwait(false);
        using var attachment = revoker.Attach(new AotRevocationTarget());
        await revoker.RevokeBySubjectAsync("aot-sub", "aot-iss").ConfigureAwait(false);
    }
    finally
    {
        await revoker.DisposeAsync().ConfigureAwait(false);
        await context.DisposeAsync().ConfigureAwait(false);
    }
}
finally
{
    await provider.DisposeAsync().ConfigureAwait(false);
}

var empty = new RedisBackplane(new RedisOptions());
try
{
    await empty
        .PublishAsync("hub:v1/smoke", new byte[] { 1 }, CancellationToken.None)
        .ConfigureAwait(false);
    return 1;
}
catch (InvalidOperationException)
{
    // Expected when no endpoint or factory is configured.
}
finally
{
    await empty.DisposeAsync().ConfigureAwait(false);
}

// When OPENTRANSPORT_TEST_REDIS is set, exercise a real connect/subscribe/publish/unsubscribe round-trip.
var endpoint = Environment.GetEnvironmentVariable("OPENTRANSPORT_TEST_REDIS");
if (!string.IsNullOrWhiteSpace(endpoint))
{
    var config = ConfigurationOptions.Parse(endpoint);
    config.ChannelPrefix = RedisChannel.Literal($"ot-aot:{Guid.NewGuid():N}:");
    var live = new RedisBackplane(new RedisOptions { Configuration = config });
    try
    {
        var received = new TaskCompletionSource<byte>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var subscription = await live.SubscribeAsync(
                "hub:v1/smoke",
                new SmokeSubscriber(m => received.TrySetResult(m.Span[0])),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        try
        {
            await live.PublishAsync("hub:v1/smoke", new byte[] { 7 }, CancellationToken.None)
                .ConfigureAwait(false);
            var value = await received
                .Task.WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
            if (value != 7)
            {
                return 1;
            }
        }
        finally
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }
    finally
    {
        await live.DisposeAsync().ConfigureAwait(false);
    }
}

return 0;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1812:Avoid uninstantiated internal classes",
    Justification = "Hub type parameter for HubContext and GroupManager; never constructed."
)]
file sealed class SmokeHub;

file sealed class SmokeDescriptor : IOpenTransportHubGroupDescriptor<SmokeHub>
{
    public string HubKey => "v1/smoke";

    public bool TryDispatch(
        string operationKey,
        ReadOnlySpan<byte> messagePackValue,
        IOpenTransportPushDelivery delivery
    )
    {
        _ = operationKey;
        _ = messagePackValue;
        _ = delivery;
        return false;
    }
}

file sealed class SmokeSubscriber(Action<ReadOnlyMemory<byte>> onMessage)
    : IOpenTransportBackplaneSubscriber
{
    public void OnMessage(ReadOnlyMemory<byte> message) => onMessage(message);

    public void OnReconnected() { }
}

file sealed class AotRevocationTarget : IOpenTransportRevocationTarget
{
    public ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    )
    {
        _ = subject;
        _ = issuer;
        _ = cancellationToken;
        return ValueTask.FromResult(0);
    }

    public void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination) =>
        ArgumentNullException.ThrowIfNull(destination);
}
