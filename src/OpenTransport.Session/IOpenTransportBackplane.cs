// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Server-to-server publish/subscribe transport for hub groups and cross-server signals (OT-SES-601).
/// Implementations deliver messages on each channel in order and signal gaps after a reconnection.
/// </summary>
public interface IOpenTransportBackplane
{
    /// <summary>Publishes <paramref name="message"/> to <paramref name="channel"/>.</summary>
    /// <param name="channel">The opaque backplane channel name.</param>
    /// <param name="message">The serialized message bytes.</param>
    /// <param name="cancellationToken">Cancels publishing to the backplane.</param>
    /// <returns>A task that completes when the message has been handed to the backplane.</returns>
    ValueTask PublishAsync(
        string channel,
        ReadOnlyMemory<byte> message,
        CancellationToken cancellationToken
    );

    /// <summary>Subscribes <paramref name="subscriber"/> to <paramref name="channel"/>.</summary>
    /// <param name="channel">The opaque backplane channel name.</param>
    /// <param name="subscriber">Receives messages and reconnection signals for this channel.</param>
    /// <param name="cancellationToken">Cancels establishing the subscription.</param>
    /// <returns>A handle that unsubscribes when disposed.</returns>
    ValueTask<IAsyncDisposable> SubscribeAsync(
        string channel,
        IOpenTransportBackplaneSubscriber subscriber,
        CancellationToken cancellationToken
    );
}

/// <summary>Receives messages and reconnection signals for one <see cref="IOpenTransportBackplane"/> channel.</summary>
public interface IOpenTransportBackplaneSubscriber
{
    /// <summary>
    /// Delivers one message in channel order. Implementations must not block the caller and must not throw.
    /// </summary>
    /// <param name="message">The received message bytes.</param>
    void OnMessage(ReadOnlyMemory<byte> message);

    /// <summary>
    /// Signals that the subscription was lost and is live again; messages published during the gap may have been lost.
    /// Implementations must not block the caller and must not throw; dispatch application callbacks off the delivery loop.
    /// </summary>
    void OnReconnected();
}
