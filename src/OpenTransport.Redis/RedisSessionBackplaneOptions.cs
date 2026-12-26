using System;

namespace OpenTransport.Redis;

/// <summary>Configuration options for <see cref="RedisSessionBackplane"/>.</summary>
public sealed class RedisSessionBackplaneOptions
{
    /// <summary>Default Redis pub/sub channel prefix (<c>opentransport</c>).</summary>
    public const string DefaultChannelPrefix = "opentransport";

    /// <summary>Default bounded per-subscriber delivery queue capacity.</summary>
    public const int DefaultSubscriberQueueCapacity = 256;

    /// <summary>Maximum allowed length for <see cref="ChannelPrefix"/>.</summary>
    public const int MaximumChannelPrefixLength = 128;

    /// <summary>
    /// Literal Redis pub/sub channel prefix used to namespace group channels (<c>{prefix}:g:{group}</c>)
    /// and the revocation channel (<c>{prefix}:revoke</c>). Must be non-empty, at most
    /// <see cref="MaximumChannelPrefixLength"/> characters, contain no whitespace, control characters,
    /// or glob wildcards (<c>*</c>, <c>?</c>, <c>[</c>, <c>]</c>), and neither start nor end with <c>:</c>.
    /// </summary>
    public string ChannelPrefix { get; init; } = DefaultChannelPrefix;

    /// <summary>
    /// Maximum number of undelivered messages buffered per local subscriber before non-blocking drop
    /// (OT-SES-613). Must be greater than zero.
    /// </summary>
    public int SubscriberQueueCapacity { get; init; } = DefaultSubscriberQueueCapacity;

    /// <summary>
    /// Whether disposing <see cref="RedisSessionBackplane"/> also disposes the underlying
    /// <see cref="StackExchange.Redis.IConnectionMultiplexer"/>. Defaults to <see langword="false"/>
    /// because the host or DI container typically owns the shared multiplexer.
    /// </summary>
    public bool DisposeMultiplexer { get; init; }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ChannelPrefix, nameof(ChannelPrefix));

        if (ChannelPrefix.Length > MaximumChannelPrefixLength)
        {
            throw new ArgumentException(
                $"ChannelPrefix must not exceed {MaximumChannelPrefixLength} characters.",
                nameof(ChannelPrefix)
            );
        }

        if (ChannelPrefix[0] == ':' || ChannelPrefix[^1] == ':')
        {
            throw new ArgumentException(
                "ChannelPrefix must not start or end with ':'.",
                nameof(ChannelPrefix)
            );
        }

        for (var i = 0; i < ChannelPrefix.Length; i++)
        {
            var c = ChannelPrefix[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '*' or '?' or '[' or ']')
            {
                throw new ArgumentException(
                    "ChannelPrefix must not contain whitespace, control characters, or glob wildcards.",
                    nameof(ChannelPrefix)
                );
            }
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            SubscriberQueueCapacity,
            0,
            nameof(SubscriberQueueCapacity)
        );
    }
}
