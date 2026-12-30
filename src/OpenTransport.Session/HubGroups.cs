// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>Writes one typed client-channel push value in the requested codec (OT-SES-613).</summary>
/// <typeparam name="TPush">The push payload type.</typeparam>
/// <param name="codec">The session codec.</param>
/// <param name="output">The buffer for the encoded value, not the <c>PUSH</c> envelope.</param>
/// <param name="value">The push payload value.</param>
/// <returns><see cref="WireReason.None"/>, or the reason the value cannot be written.</returns>
public delegate WireReason ClientPushWrite<TPush>(
    SessionCodecKind codec,
    IBufferWriter<byte> output,
    TPush value
);

/// <summary>
/// Scoped group membership manager for a single session of <typeparamref name="THub"/> (OT-SES-601).
/// Membership ends automatically when the session scope is disposed.
/// </summary>
/// <typeparam name="THub">The hub type.</typeparam>
public interface IGroupManager<THub>
{
    /// <summary>Adds this session to <paramref name="groupName"/>.</summary>
    /// <param name="groupName">The opaque server-side group name.</param>
    /// <param name="cancellationToken">Cancels subscribing to the backplane if not yet subscribed.</param>
    ValueTask AddToGroupAsync(string groupName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes this session from <paramref name="groupName"/>.
    /// Messages already in flight on the backplane or already snapshotted for delivery may still arrive.
    /// </summary>
    /// <param name="groupName">The opaque server-side group name.</param>
    /// <param name="cancellationToken">Cancels the removal check.</param>
    ValueTask RemoveFromGroupAsync(string groupName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Singleton entry point for sending typed server-to-client calls to groups of <typeparamref name="THub"/>
/// and observing backplane recovery (OT-SES-601).
/// </summary>
/// <typeparam name="THub">The hub type.</typeparam>
public interface IHubContext<THub>
{
    /// <summary>Provides targets for sending pushes to groups of <typeparamref name="THub"/>.</summary>
    IHubClients<THub> Clients { get; }

    /// <summary>
    /// Raised after the backplane subscription recovers from an outage. Calls published during the outage may have been lost.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Matches the owner-approved design surface and the event style of SessionClient and IDuplexSession."
    )]
    event Action? Reconnected;
}

/// <summary>Selects client groups of <typeparamref name="THub"/> to send pushes to (OT-SES-601).</summary>
/// <typeparam name="THub">The hub type.</typeparam>
public interface IHubClients<THub>
{
    /// <summary>Returns a proxy that publishes push calls to <paramref name="groupName"/>.</summary>
    /// <param name="groupName">The opaque server-side group name.</param>
    /// <returns>A proxy targeting <paramref name="groupName"/>.</returns>
    IClientProxy<THub> Group(string groupName);
}

/// <summary>Publishes push calls to a group of sessions of <typeparamref name="THub"/> (OT-SES-601).</summary>
/// <typeparam name="THub">The hub type.</typeparam>
public interface IClientProxy<THub>
{
    /// <summary>
    /// Encodes a push value in MessagePack and publishes it to the backplane for the target group.
    /// Success means the message was handed to the backplane, not that every recipient has received it.
    /// </summary>
    /// <param name="operationKey">The catalog key of the push operation.</param>
    /// <param name="write">Writes the push value in the requested codec.</param>
    /// <param name="cancellationToken">Cancels publishing to the backplane.</param>
    ValueTask SendAsync(
        string operationKey,
        ClientPushWrite write,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Describes one hub's path key and typed push dispatch without reflection (OT-SES-601).
/// Implementations are emitted by the server generator.
/// </summary>
/// <typeparam name="THub">The hub type.</typeparam>
public interface IOpenTransportHubGroupDescriptor<THub>
{
    /// <summary>The hub path key (the catalog key without <c>/client</c>).</summary>
    string HubKey { get; }

    /// <summary>
    /// Decodes a MessagePack push payload received from the backplane and hands it to <paramref name="delivery"/>.
    /// Returns <see langword="false"/> if the operation is unknown or the payload cannot be decoded.
    /// </summary>
    /// <param name="operationKey">The catalog key of the push operation.</param>
    /// <param name="messagePackValue">The MessagePack-encoded push payload value.</param>
    /// <param name="delivery">Delivers the decoded value to the target group's local recipients.</param>
    /// <returns><see langword="true"/> when decoded and dispatched; otherwise <see langword="false"/>.</returns>
    bool TryDispatch(
        string operationKey,
        ReadOnlySpan<byte> messagePackValue,
        IOpenTransportPushDelivery delivery
    );
}

/// <summary>
/// Delivers a decoded push value to the local recipients of a group, encoding once per session codec
/// and resetting any recipient channel that cannot carry the encoded call (OT-SES-601, OT-SES-613).
/// </summary>
public interface IOpenTransportPushDelivery
{
    /// <summary>Delivers <paramref name="value"/> for <paramref name="operationKey"/> to the target group.</summary>
    /// <typeparam name="TPush">The push payload type.</typeparam>
    /// <param name="operationKey">The catalog key of the push operation.</param>
    /// <param name="value">The decoded push payload value.</param>
    /// <param name="write">Encodes the push payload value in the requested codec.</param>
    void Deliver<TPush>(string operationKey, TPush value, ClientPushWrite<TPush> write);
}

/// <summary>
/// Default singleton <see cref="IHubContext{THub}"/> coordinating local group membership and backplane
/// publish/subscribe for <typeparamref name="THub"/> (OT-SES-601).
/// </summary>
/// <typeparam name="THub">The hub type.</typeparam>
public sealed class HubContext<THub> : IHubContext<THub>, IAsyncDisposable
{
    private readonly IOpenTransportBackplane _backplane;
    private readonly IOpenTransportHubGroupDescriptor<THub> _descriptor;
    private readonly string _channel;
    private readonly BackplaneSubscriber _subscriber;
    private readonly HubClients _clients;
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<SessionServer>> _groups = new(
        StringComparer.Ordinal
    );
    private IAsyncDisposable? _subscription;
    private Task? _subscribeTask;
    private bool _disposed;

    /// <summary>Creates a hub context backed by <paramref name="backplane"/> and <paramref name="descriptor"/>.</summary>
    /// <param name="backplane">The backplane used to publish and receive group pushes.</param>
    /// <param name="descriptor">The generated descriptor describing the hub key and typed push dispatch.</param>
    public HubContext(
        IOpenTransportBackplane backplane,
        IOpenTransportHubGroupDescriptor<THub> descriptor
    )
    {
        ArgumentNullException.ThrowIfNull(backplane);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrEmpty(descriptor.HubKey);
        _backplane = backplane;
        _descriptor = descriptor;
        _channel = BackplaneCodec.HubChannel(typeof(THub), descriptor.HubKey);
        _subscriber = new BackplaneSubscriber(this);
        _clients = new HubClients(this);
    }

    /// <inheritdoc />
    public IHubClients<THub> Clients => _clients;

    /// <summary>The hub path key (the catalog key without <c>/client</c>).</summary>
    public string HubKey => _descriptor.HubKey;

    internal string Channel => _channel;

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Matches the owner-approved design surface and the event style of SessionClient and IDuplexSession."
    )]
    public event Action? Reconnected;

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A stale in-flight subscribe fault was already delivered to EnsureSubscribedAsync callers and must not fail DisposeAsync."
    )]
    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable? subscription;
        Task? subscribeTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            subscription = _subscription;
            _subscription = null;
            subscribeTask = _subscribeTask;
            _subscribeTask = null;
            _groups.Clear();
        }

        if (subscription is not null)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
        else if (subscribeTask is not null)
        {
            try
            {
                await subscribeTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed during teardown; EnsureSubscribedAsync callers already received the exception.
            }
        }
    }

    internal ValueTask EnsureSubscribedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource? startTcs = null;
        Task subscribeTask;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_subscription is not null)
            {
                return default;
            }

            if (_subscribeTask is null)
            {
                startTcs = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _subscribeTask = startTcs.Task;
            }

            subscribeTask = _subscribeTask;
        }

        if (startTcs is not null)
        {
            _ = SubscribeCoreAsync(startTcs);
        }

        return new ValueTask(subscribeTask.WaitAsync(cancellationToken));
    }

    internal void AddMember(string groupName, SessionServer server)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_groups.TryGetValue(groupName, out var members))
            {
                members = new HashSet<SessionServer>(ReferenceEqualityComparer.Instance);
                _groups.Add(groupName, members);
            }

            members.Add(server);
        }
    }

    internal void RemoveMember(string groupName, SessionServer server)
    {
        lock (_gate)
        {
            if (_groups.TryGetValue(groupName, out var members) && members.Remove(server))
            {
                if (members.Count == 0)
                {
                    _groups.Remove(groupName);
                }
            }
        }
    }

    internal void RemoveMemberFromGroups(
        IReadOnlyCollection<string> groupNames,
        SessionServer server
    )
    {
        lock (_gate)
        {
            foreach (var groupName in groupNames)
            {
                if (_groups.TryGetValue(groupName, out var members) && members.Remove(server))
                {
                    if (members.Count == 0)
                    {
                        _groups.Remove(groupName);
                    }
                }
            }
        }
    }

    internal ValueTask PublishAsync(
        string groupName,
        string operationKey,
        ClientPushWrite write,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        var valueBuffer = new ArrayBufferWriter<byte>();
        var valueReason = write(SessionCodecKind.MessagePack, valueBuffer);
        if (valueReason != WireReason.None)
        {
            throw new WireEncodeException(valueReason);
        }

        // OT-SES-613: refuse before publishing if the MessagePack PUSH payload itself cannot fit on a client channel.
        var pushCheckBuffer = new ArrayBufferWriter<byte>();
        var pushReason = ProtocolCodec.WritePush(
            SessionCodecKind.MessagePack,
            pushCheckBuffer,
            operationKey,
            valueBuffer.WrittenSpan
        );
        if (pushReason != WireReason.None)
        {
            throw new WireEncodeException(pushReason);
        }

        if (pushCheckBuffer.WrittenCount > SessionLimits.MessagePayload)
        {
            throw new InvalidOperationException(
                $"The encoded MessagePack PUSH payload exceeds {SessionLimits.MessagePayload} bytes."
            );
        }

        var envelopeBuffer = new ArrayBufferWriter<byte>();
        var envelopeReason = BackplaneCodec.WritePushEnvelope(
            envelopeBuffer,
            groupName,
            operationKey,
            valueBuffer.WrittenSpan
        );
        if (envelopeReason != WireReason.None)
        {
            throw new WireEncodeException(envelopeReason);
        }

        return _backplane.PublishAsync(_channel, envelopeBuffer.WrittenMemory, cancellationToken);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any synchronous or asynchronous failure from the backplane must clear the cached task and surface to waiters through the TaskCompletionSource so later calls can retry."
    )]
    private async Task SubscribeCoreAsync(TaskCompletionSource tcs)
    {
        IAsyncDisposable subscription;
        try
        {
            subscription = await _backplane
                .SubscribeAsync(_channel, _subscriber, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_subscribeTask, tcs.Task))
                {
                    _subscribeTask = null;
                }
            }

            tcs.TrySetException(ex);
            return;
        }

        var disposeNow = false;
        lock (_gate)
        {
            if (_disposed)
            {
                disposeNow = true;
            }
            else
            {
                _subscription = subscription;
            }
        }

        if (disposeNow)
        {
            try
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                return;
            }
        }

        tcs.TrySetResult();
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing custom hub-group descriptor must reset recipients fail-closed and never cross the non-throwing backplane subscriber contract."
    )]
    private void OnMessage(ReadOnlyMemory<byte> message)
    {
        if (
            !BackplaneCodec.TryReadPushEnvelope(
                message.Span,
                out var groupName,
                out var operationKey,
                out var valueBytes
            )
        )
        {
            OnReconnected();
            return;
        }

        SessionServer[]? recipients = null;
        lock (_gate)
        {
            if (!_disposed && _groups.TryGetValue(groupName, out var members) && members.Count > 0)
            {
                recipients = new SessionServer[members.Count];
                members.CopyTo(recipients);
            }
        }

        if (recipients is null)
        {
            return;
        }

        try
        {
            if (
                !_descriptor.TryDispatch(
                    operationKey,
                    valueBytes,
                    new GroupDelivery(this, recipients)
                )
            )
            {
                OnReconnected();
            }
        }
        catch (Exception)
        {
            // A custom descriptor must not throw across the backplane subscriber contract: reset
            // every recipient fail-closed and leave the gap signal alone (#251 N1).
            foreach (var server in recipients)
            {
                server.ResetClientChannel(HubKey);
            }
        }
    }

    private void OnReconnected() => Reconnected?.Invoke();

    private static bool TryEncodeValue<TPush>(
        ClientPushWrite<TPush> write,
        SessionCodecKind codec,
        TPush value,
        out byte[]? encoded
    )
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = write(codec, buffer, value);
        if (reason != WireReason.None)
        {
            encoded = null;
            return false;
        }

        encoded = buffer.WrittenSpan.ToArray();
        return true;
    }

    private sealed class BackplaneSubscriber(HubContext<THub> owner)
        : IOpenTransportBackplaneSubscriber
    {
        public void OnMessage(ReadOnlyMemory<byte> message) => owner.OnMessage(message);

        public void OnReconnected() => owner.OnReconnected();
    }

    private sealed class HubClients(HubContext<THub> owner) : IHubClients<THub>
    {
        public IClientProxy<THub> Group(string groupName)
        {
            ArgumentException.ThrowIfNullOrEmpty(groupName);
            return new GroupProxy(owner, groupName);
        }
    }

    private sealed class GroupProxy(HubContext<THub> owner, string groupName) : IClientProxy<THub>
    {
        public ValueTask SendAsync(
            string operationKey,
            ClientPushWrite write,
            CancellationToken cancellationToken = default
        ) => owner.PublishAsync(groupName, operationKey, write, cancellationToken);
    }

    private sealed class GroupDelivery(HubContext<THub> owner, SessionServer[] recipients)
        : IOpenTransportPushDelivery
    {
        public void Deliver<TPush>(string operationKey, TPush value, ClientPushWrite<TPush> write)
        {
            ArgumentException.ThrowIfNullOrEmpty(operationKey);
            ArgumentNullException.ThrowIfNull(write);

            byte[]? messagePackValue = null;
            byte[]? jsonValue = null;
            var messagePackFailed = false;
            var jsonFailed = false;

            foreach (var server in recipients)
            {
                byte[]? encoded;
                bool failed;
                if (server.Codec == SessionCodecKind.MessagePack)
                {
                    if (messagePackValue is null && !messagePackFailed)
                    {
                        if (
                            !TryEncodeValue(
                                write,
                                SessionCodecKind.MessagePack,
                                value,
                                out messagePackValue
                            )
                        )
                        {
                            messagePackFailed = true;
                        }
                    }

                    encoded = messagePackValue;
                    failed = messagePackFailed;
                }
                else
                {
                    if (jsonValue is null && !jsonFailed)
                    {
                        if (!TryEncodeValue(write, SessionCodecKind.Json, value, out jsonValue))
                        {
                            jsonFailed = true;
                        }
                    }

                    encoded = jsonValue;
                    failed = jsonFailed;
                }

                if (failed || encoded is null)
                {
                    server.ResetClientChannel(owner.HubKey);
                    continue;
                }

                var bytes = encoded;
                var result = server.PushAsync(
                    operationKey,
                    (_, output) =>
                    {
                        var span = output.GetSpan(bytes.Length);
                        bytes.AsSpan().CopyTo(span);
                        output.Advance(bytes.Length);
                        return WireReason.None;
                    },
                    CancellationToken.None
                );
                if (result.IsCompletedSuccessfully)
                {
                    if (result.Result == ClientPushResult.Refused)
                    {
                        server.ResetClientChannel(owner.HubKey);
                    }
                }
                else
                {
                    _ = ObservePushResultAsync(result, server, owner.HubKey);
                }
            }
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "An asynchronous PushAsync fault cannot be surfaced to the backplane subscriber loop; fail closed by resetting the recipient channel."
        )]
        private static async Task ObservePushResultAsync(
            ValueTask<ClientPushResult> result,
            SessionServer server,
            string hubKey
        )
        {
            try
            {
                if (await result.ConfigureAwait(false) == ClientPushResult.Refused)
                {
                    server.ResetClientChannel(hubKey);
                }
            }
            catch (Exception)
            {
                server.ResetClientChannel(hubKey);
            }
        }
    }
}

/// <summary>
/// Default scoped <see cref="IGroupManager{THub}"/> bound to a single <see cref="SessionServer"/> (OT-SES-601).
/// Calls made before <see cref="BindSession"/> (for example during <see cref="IOpenTransportSessionScopeInitializer.InitializeAsync"/>)
/// are recorded and applied when the session is bound. All memberships end when this manager is disposed.
/// </summary>
/// <typeparam name="THub">The hub type.</typeparam>
public sealed class GroupManager<THub> : IGroupManager<THub>, IDisposable, IAsyncDisposable
{
    private readonly HubContext<THub> _context;
    private readonly object _gate = new();
    private readonly HashSet<string> _groups = new(StringComparer.Ordinal);
    private SessionServer? _server;
    private bool _disposed;

    /// <summary>Creates a scoped group manager associated with <paramref name="context"/>.</summary>
    /// <param name="context">The hub context managing groups for <typeparamref name="THub"/>.</param>
    public GroupManager(HubContext<THub> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <summary>
    /// Binds this group manager to the session that owns it, applying any groups joined earlier in the scope.
    /// </summary>
    /// <param name="server">The session server.</param>
    public void BindSession(SessionServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_server is not null)
            {
                throw new InvalidOperationException(
                    "The group manager is already bound to a session."
                );
            }

            _server = server;
            foreach (var groupName in _groups)
            {
                _context.AddMember(groupName, server);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask AddToGroupAsync(
        string groupName,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        await _context.EnsureSubscribedAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_groups.Add(groupName) && _server is not null)
            {
                _context.AddMember(groupName, _server);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask RemoveFromGroupAsync(
        string groupName,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_groups.Remove(groupName) && _server is not null)
            {
                _context.RemoveMember(groupName, _server);
            }
        }

        return default;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_server is not null && _groups.Count > 0)
            {
                _context.RemoveMemberFromGroups(_groups, _server);
            }

            _server = null;
            _groups.Clear();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
