using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace OpenTransport.Redis;

internal sealed class StackExchangeRedisPubSubTransport : IRedisPubSubTransport
{
    private readonly IConnectionMultiplexer _multiplexer;
    private readonly ISubscriber _subscriber;
    private readonly bool _disposeMultiplexer;
    private readonly ConcurrentDictionary<string, Action<RedisChannel, RedisValue>> _handlers =
        new(StringComparer.Ordinal);
    private int _disposed;

    internal StackExchangeRedisPubSubTransport(
        IConnectionMultiplexer multiplexer,
        bool disposeMultiplexer
    )
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        _multiplexer = multiplexer;
        _subscriber = multiplexer.GetSubscriber();
        _disposeMultiplexer = disposeMultiplexer;
        _multiplexer.ConnectionRestored += OnMultiplexerConnectionRestored;
    }

    public event Action? ConnectionRestored;

    public async ValueTask PublishAsync(
        string channel,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        _ = await _subscriber
            .PublishAsync(RedisChannel.Literal(channel), payload, CommandFlags.FireAndForget)
            .ConfigureAwait(false);
    }

    public async ValueTask SubscribeAsync(
        string channel,
        Action<ReadOnlyMemory<byte>> handler,
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        Action<RedisChannel, RedisValue> redisHandler = (_, value) =>
        {
            if (!value.IsNull)
            {
                handler(value);
            }
        };

        if (!_handlers.TryAdd(channel, redisHandler))
        {
            throw new InvalidOperationException($"Channel '{channel}' is already subscribed.");
        }

        try
        {
            await _subscriber
                .SubscribeAsync(RedisChannel.Literal(channel), redisHandler, CommandFlags.None)
                .ConfigureAwait(false);
        }
        catch
        {
            _ = _handlers.TryRemove(channel, out _);
            throw;
        }
    }

    public async ValueTask UnsubscribeAsync(string channel, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_handlers.TryRemove(channel, out var redisHandler))
        {
            await _subscriber
                .UnsubscribeAsync(RedisChannel.Literal(channel), redisHandler, CommandFlags.None)
                .ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _multiplexer.ConnectionRestored -= OnMultiplexerConnectionRestored;

        if (_disposeMultiplexer)
        {
            await _multiplexer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnMultiplexerConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0 && e.ConnectionType == ConnectionType.Subscription)
        {
            ConnectionRestored?.Invoke();
        }
    }
}
