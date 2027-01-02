// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace OpenTransport.Session.StackExchangeRedis;

/// <summary>
/// Options for configuring <see cref="RedisBackplane"/> over StackExchange.Redis.
/// </summary>
public sealed class RedisOptions
{
    private RedisChannel _channelPrefix;

    /// <summary>
    /// Gets or sets the StackExchange.Redis configuration options used when creating the connection.
    /// </summary>
    public ConfigurationOptions Configuration { get; set; } = new();

    /// <summary>
    /// Gets or sets an optional factory used to create the <see cref="IConnectionMultiplexer"/>.
    /// When set, neither <see cref="ChannelPrefix"/> nor <see cref="Configuration"/>'s
    /// <see cref="ConfigurationOptions.ChannelPrefix"/> may be set; apply the prefix
    /// to the <see cref="ConfigurationOptions"/> inside the factory instead.
    /// </summary>
    public Func<TextWriter, Task<IConnectionMultiplexer>>? ConnectionFactory { get; set; }

    /// <summary>
    /// Gets or sets the literal prefix applied to every Redis pub/sub channel so multiple applications
    /// can share one Redis server without colliding. Stored independently so reassigning
    /// <see cref="Configuration"/> does not discard it.
    /// </summary>
    public RedisChannel ChannelPrefix
    {
        get => _channelPrefix;
        set => _channelPrefix = value;
    }
}
