// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using StackExchange.Redis;
using TUnit.Core;

namespace OpenTransport.Session.StackExchangeRedis.Tests;

/// <summary>
/// Contract tests executed against a live Valkey server started by
/// <see cref="ValkeyTestContainerHost"/> at the start of the test assembly via Testcontainers.
/// Each test reserves its own database index and a unique channel prefix.
/// These tests fail rather than skip when Docker is absent or startup fails.
/// </summary>
// Serialized because CLIENT KILL TYPE pubsub affects every pub/sub connection on the server,
// and registration fakes must not starve the live Valkey drain callbacks under full-suite load.
[NotInParallel("session-redis")]
internal sealed class RedisBackplaneContractTests
{
    private const string HUB_KEY = "v1/items";
    private const string CLIENT_CHANNEL_KEY = "v1/items/client";
    private const string NOTIFY_KEY = "v1/items/notify";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // DefaultDatabase isolates keyspace data per test; ChannelPrefix isolates pub/sub channels
    // because classic Redis/Valkey pub/sub is server-wide across databases.
    private static ConfigurationOptions CreateServerOptions(
        int database,
        string prefix,
        bool allowAdmin = false
    )
    {
        var options = ConfigurationOptions.Parse(ValkeyTestContainerHost.SharedConnectionString);
        options.DefaultDatabase = database;
        options.ChannelPrefix = RedisChannel.Literal(prefix);
        options.AbortOnConnectFail = false;
        if (allowAdmin)
        {
            options.AllowAdmin = true;
        }

        return options;
    }

    private static string UniquePrefix(int database) => $"ot-test:{database}:{Guid.NewGuid():N}:";

    [Test]
    public async Task ReservedDatabasesIsolateKeyWritesOnSharedValkey()
    {
        var dbAIndex = ValkeyTestContainerHost.ReserveSharedDatabase();
        var dbBIndex = ValkeyTestContainerHost.ReserveSharedDatabase();
        Expect.That(dbAIndex != dbBIndex, "each reservation returns a distinct database index");

        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(
            CreateServerOptions(dbAIndex, UniquePrefix(dbAIndex))
        );
        var key = new RedisKey($"ot-isolation:{Guid.NewGuid():N}");
        var dbA = multiplexer.GetDatabase(dbAIndex);
        var dbB = multiplexer.GetDatabase(dbBIndex);

        _ = await dbA.StringSetAsync(key, "value-in-a");
        var inA = await dbA.StringGetAsync(key);
        var inB = await dbB.StringGetAsync(key);

        Expect.That(inA == "value-in-a", "reserved database reads back its own write");
        Expect.That(inB.IsNull, "other reserved database does not see the key");
    }

    [Test]
    public async Task DeliversMessagesInOrderAndIsolatesChannelsAndPrefixes()
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefixA = UniquePrefix(database);
        var prefixB = UniquePrefix(database);
        await using var backplaneA = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefixA) }
        );
        await using var backplaneB = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefixA) }
        );
        await using var otherPrefix = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefixB) }
        );

        var received = new ConcurrentQueue<byte>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherChannelHit = false;
        var otherPrefixHit = false;

        await using var sub = await backplaneA.SubscribeAsync(
            "ch-1",
            new CallbackSubscriber(
                m =>
                {
                    received.Enqueue(m.Span[0]);
                    if (received.Count == 3)
                    {
                        done.TrySetResult();
                    }
                },
                () => { }
            ),
            CancellationToken.None
        );
        await using var subOtherChannel = await backplaneA.SubscribeAsync(
            "ch-2",
            new CallbackSubscriber(_ => otherChannelHit = true, () => { }),
            CancellationToken.None
        );
        await using var subOtherPrefix = await otherPrefix.SubscribeAsync(
            "ch-1",
            new CallbackSubscriber(_ => otherPrefixHit = true, () => { }),
            CancellationToken.None
        );

        await backplaneB.PublishAsync("ch-1", new byte[] { 1 }, CancellationToken.None);
        await backplaneB.PublishAsync("ch-1", new byte[] { 2 }, CancellationToken.None);
        await backplaneB.PublishAsync("ch-1", new byte[] { 3 }, CancellationToken.None);

        await done.Task.WaitAsync(Bound);
        var items = received.ToArray();
        Expect.That(
            items.Length == 3 && items[0] == 1 && items[1] == 2 && items[2] == 3,
            "FIFO order preserved across two RedisBackplane instances"
        );
        Expect.That(!otherChannelHit, "other channel stayed isolated");
        Expect.That(!otherPrefixHit, "other ChannelPrefix stayed isolated");
    }

    [Test]
    [Arguments(SessionCodecKind.MessagePack)]
    [Arguments(SessionCodecKind.Json)]
    public async Task GroupPushCrossesTwoServersOverRedisWithoutGroupOrSubjectOnWire(
        SessionCodecKind codec
    )
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefix = UniquePrefix(database);
        await using var backplaneA = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );
        await using var backplaneB = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );
        var descriptor = new ItemsGroupDescriptor();
        await using var serverAContext = new HubContext<ItemsHub>(backplaneA, descriptor);
        await using var serverBContext = new HubContext<ItemsHub>(backplaneB, descriptor);

        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = TimeProvider.System },
            new FixedSubjectValidator("alice"),
            new TestItemsCatalog()
        );
        server.Start();

        await HandshakeAsync(pair.Client, codec, "member");

        await using var groupsA = new GroupManager<ItemsHub>(serverAContext);
        groupsA.BindSession(server);
        await groupsA.AddToGroupAsync("redis-room-1");

        var channel = await OpenReadyClientChannelAsync(pair.Client, server, codec);

        await serverBContext
            .Clients.Group("redis-room-1")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "from-server-b"));

        var frame = await ReadFrameAsync(pair.Client, channel);
        Expect.That(frame is not null && frame.Type == FrameType.Push, "received PUSH frame");
        var wireText = Encoding.UTF8.GetString(frame!.Payload.Span);
        Expect.That(
            !wireText.Contains("redis-room-1", StringComparison.Ordinal),
            "group name never appears on wire"
        );
        Expect.That(
            !wireText.Contains("alice", StringComparison.Ordinal),
            "subject never appears on wire"
        );
        Expect.That(
            ReadPushString(codec, frame.Payload.Span) == "from-server-b",
            "payload decoded cleanly"
        );
    }

    [Test]
    public async Task PubSubDisconnectSignalsReconnectedAfterConfirmationAndDeliversSubsequentMessage()
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefix = UniquePrefix(database);
        var adminOptions = CreateServerOptions(database, prefix, allowAdmin: true);
        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(adminOptions);
        await using var backplaneA = new RedisBackplane(multiplexer);
        await using var backplaneB = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );

        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var postReconnectMessage = new TaskCompletionSource<byte>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        await using var sub = await backplaneA.SubscribeAsync(
            "hub:" + HUB_KEY,
            new CallbackSubscriber(
                m =>
                {
                    if (m.Length == 1 && m.Span[0] == 42)
                    {
                        postReconnectMessage.TrySetResult(m.Span[0]);
                    }
                },
                () => reconnected.TrySetResult()
            ),
            CancellationToken.None
        );

        // Terminate only pub/sub connections to force a real subscription disconnect/reconnect.
        var db = multiplexer.GetDatabase();
        _ = await db.ExecuteAsync("CLIENT", "KILL", "TYPE", "pubsub");

        await reconnected.Task.WaitAsync(Bound);

        // A message published immediately after Reconnected must arrive on the restored subscription.
        await backplaneB.PublishAsync("hub:" + HUB_KEY, new byte[] { 42 }, CancellationToken.None);
        var value = await postReconnectMessage.Task.WaitAsync(Bound);
        Expect.That(value == 42, "message sent right after Reconnected arrived");
    }

    [Test]
    public async Task Resp3SharedSubscriptionDisconnectSignalsReconnectedAndDeliversSubsequentMessage()
    {
        var database = ValkeyTestContainerHost.ReserveSharedDatabase();
        var prefix = UniquePrefix(database);
        var sharedOptions = CreateServerOptions(database, prefix);
        sharedOptions.Protocol = RedisProtocol.Resp3;
        sharedOptions.SharedSubscriptionConnection = true;

        await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(sharedOptions);
        await using var admin = await ConnectionMultiplexer.ConnectAsync(
            CreateServerOptions(database, prefix, allowAdmin: true)
        );
        await using var backplaneA = new RedisBackplane(multiplexer);
        await using var backplaneB = new RedisBackplane(
            new RedisOptions { Configuration = CreateServerOptions(database, prefix) }
        );

        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var postReconnectMessage = new TaskCompletionSource<byte>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        await using var sub = await backplaneA.SubscribeAsync(
            "hub:" + HUB_KEY,
            new CallbackSubscriber(
                m =>
                {
                    if (m.Length == 1 && m.Span[0] == 43)
                    {
                        postReconnectMessage.TrySetResult(m.Span[0]);
                    }
                },
                () => reconnected.TrySetResult()
            ),
            CancellationToken.None
        );

        // Under RESP3 with SharedSubscriptionConnection, interactive and pub/sub share one socket.
        var clientId = (long)await multiplexer.GetDatabase().ExecuteAsync("CLIENT", "ID");
        var subscribers = (string?)
            await admin.GetDatabase().ExecuteAsync("CLIENT", "LIST", "TYPE", "pubsub");
        Expect.That(
            subscribers?.Contains($"id={clientId} ", StringComparison.Ordinal) == true,
            "the connection about to be killed carries the subscription"
        );
        var killed = (long)await admin.GetDatabase().ExecuteAsync("CLIENT", "KILL", "ID", clientId);
        Expect.That(killed == 1, "exactly the subscribing connection was killed");

        await reconnected.Task.WaitAsync(Bound);

        await backplaneB.PublishAsync("hub:" + HUB_KEY, new byte[] { 43 }, CancellationToken.None);
        var value = await postReconnectMessage.Task.WaitAsync(Bound);
        Expect.That(value == 43, "message sent right after RESP3 Reconnected arrived");
    }

    private static async Task HandshakeAsync(
        IDuplexSession client,
        SessionCodecKind codec,
        string token
    )
    {
        await client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Hello,
                codec,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            ),
            CancellationToken.None
        );
        await client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Authenticate,
                codec,
                (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate(token))
            ),
            CancellationToken.None
        );
        using var cts = new CancellationTokenSource(Bound);
        var raw = await client.Control.ReadAsync(cts.Token);
        Expect.That(raw.Length > 0, "received AUTHENTICATED frame");
    }

    private static async Task<IDuplexStream> OpenReadyClientChannelAsync(
        IDuplexSession client,
        SessionServer server,
        SessionCodecKind codec
    )
    {
        using var cts = new CancellationTokenSource(Bound);
        var channel = await client.OpenStreamAsync(cts.Token);
        await channel.WriteAsync(
            FrameBytes.Encode(
                FrameType.Open,
                codec,
                (c, o) => ProtocolCodec.WriteOpen(c, o, new Open(CLIENT_CHANNEL_KEY, []))
            ),
            cts.Token
        );
        await channel.WriteAsync(FrameBytes.Encode(SessionFrame.End), cts.Token);
        var ready = await server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token);
        Expect.That(ready, "client channel ready");
        return channel;
    }

    private static async Task<SessionFrame?> ReadFrameAsync(
        IDuplexSession client,
        IDuplexStream stream
    )
    {
        using var cts = new CancellationTokenSource(Bound);
        var raw = await stream.ReadAsync(cts.Token);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        Expect.That(
            reason == FrameReason.None && frame is not null && consumed == raw.Length,
            $"FrameCodec.TryRead: {reason}"
        );
        return frame;
    }

    private static WireReason WriteString(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? new MessagePackWriter(output).WriteString(value)
            : new JsonWriter(output).WriteString(value);

    private static string ReadPushString(SessionCodecKind codec, ReadOnlySpan<byte> payload)
    {
        var reason = ProtocolCodec.ReadPush(codec, payload, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"ReadPush: {reason}");
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(push!.ValuePayload.Span);
            Expect.That(
                ProtocolText.ReadString(ref reader, out var text) == WireReason.None
                    && text is not null
                    && reader.Finish() == WireReason.None,
                "MP string decoded"
            );
            return text!;
        }

        var json = new JsonReader(push!.ValuePayload.Span);
        Expect.That(
            ProtocolText.ReadString(ref json, out var jsonText) == WireReason.None
                && jsonText is not null
                && json.Finish() == WireReason.None,
            "JSON string decoded"
        );
        return jsonText!;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "Hub type parameter for HubContext and GroupManager; never constructed."
    )]
    private sealed class ItemsHub;

    private sealed class ItemsGroupDescriptor : IOpenTransportHubGroupDescriptor<ItemsHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        )
        {
            if (!string.Equals(operationKey, NOTIFY_KEY, StringComparison.Ordinal))
            {
                return false;
            }

            return delivery.Deliver<string>(
                operationKey,
                messagePackValue,
                ReadString,
                WriteString
            );
        }

        private static WireReason ReadString(
            SessionCodecKind codec,
            ReadOnlySpan<byte> input,
            out string value
        )
        {
            if (codec == SessionCodecKind.MessagePack)
            {
                var reader = new MessagePackReader(input);
                var reason = ProtocolText.ReadString(ref reader, out var text);
                if (reason != WireReason.None || text is null)
                {
                    value = string.Empty;
                    return reason == WireReason.None ? WireReason.WrongType : reason;
                }

                reason = reader.Finish();
                if (reason != WireReason.None)
                {
                    value = string.Empty;
                    return reason;
                }

                value = text;
                return WireReason.None;
            }

            value = string.Empty;
            return WireReason.WrongType;
        }
    }

    private sealed class TestItemsCatalog : IOperationCatalog
    {
        public string Version => "2.1";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            operation = key switch
            {
                CLIENT_CHANNEL_KEY => new OperationDescriptor(
                    CLIENT_CHANNEL_KEY,
                    CallShape.ClientChannel,
                    [],
                    ["member"],
                    HUB_KEY
                ),
                NOTIFY_KEY => new OperationDescriptor(
                    NOTIFY_KEY,
                    CallShape.Push,
                    [],
                    ["member"],
                    HUB_KEY
                ),
                _ => null,
            };
            return operation is not null;
        }
    }

    private sealed class FixedSubjectValidator(string subject) : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal(subject, "https://issuer.example", ["member"], now),
                    now.AddHours(1)
                )
            );
    }

    private sealed class CallbackSubscriber(
        Action<ReadOnlyMemory<byte>> onMessage,
        Action onReconnected
    ) : IOpenTransportBackplaneSubscriber
    {
        public void OnMessage(ReadOnlyMemory<byte> message) => onMessage(message);

        public void OnReconnected() => onReconnected();
    }
}
