using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Redis;

/// <summary>
/// Thin pub/sub transport seam over <see cref="StackExchange.Redis.IConnectionMultiplexer"/> and
/// <see cref="StackExchange.Redis.ISubscriber"/> so contract tests run deterministically in-process
/// without requiring a live Redis daemon.
/// </summary>
internal interface IRedisPubSubTransport : IAsyncDisposable
{
    event Action? ConnectionRestored;

    ValueTask PublishAsync(
        string channel,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    );

    ValueTask SubscribeAsync(
        string channel,
        Action<ReadOnlyMemory<byte>> handler,
        CancellationToken cancellationToken
    );

    ValueTask UnsubscribeAsync(string channel, CancellationToken cancellationToken);
}
