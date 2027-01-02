// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class BackplaneReconnectTests
{
    private const string HUB_KEY = "v1/items";
    private const string CLIENT_CHANNEL_KEY = "v1/items/client";
    private const string NOTIFY_KEY = "v1/items/notify";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task GapResetsAffectedGroupChannelsLeavesUngroupedWorkingAndRaisesReconnected()
    {
        var backplane = new InMemoryBackplane();
        var descriptor = new ItemsGroupDescriptor();
        await using var serverAContext = new HubContext<ItemsHub>(backplane, descriptor);
        await using var serverBContext = new HubContext<ItemsHub>(backplane, descriptor);

        var reconnectedCount = 0;
        var reconnectedSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        serverAContext.Reconnected += () =>
        {
            Interlocked.Increment(ref reconnectedCount);
            reconnectedSignal.TrySetResult();
        };

        await using var grouped = SessionHarness.StartReady();
        await grouped.HandshakeAsync("member");
        await using var groupedManager = new GroupManager<ItemsHub>(serverAContext);
        groupedManager.BindSession(grouped.Server);
        await groupedManager.AddToGroupAsync("room-1");
        await groupedManager.AddToGroupAsync("room-2");
        var groupedChannel = await OpenReadyClientChannelAsync(grouped);

        await using var ungrouped = SessionHarness.StartReady();
        await ungrouped.HandshakeAsync("member");
        var ungroupedChannel = await OpenReadyClientChannelAsync(ungrouped);

        // Cut the subscription, publish (lost during gap), then restore.
        backplane.Cut(serverAContext.Channel);
        await serverBContext
            .Clients.Group("room-1")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "lost-during-gap"));
        backplane.Restore(serverAContext.Channel);

        await reconnectedSignal.Task.WaitAsync(Bound);
        Expect.That(Volatile.Read(ref reconnectedCount) == 1, "Reconnected raised once");
        await grouped.WaitPeerResetAsync(groupedChannel, StreamResetCode.InternalError);

        // Prove the ungrouped channel is still open and delivering with a direct marker push.
        var markerResult = await ungrouped.Server.PushAsync(
            NOTIFY_KEY,
            (c, o) => WriteString(c, o, "ungrouped-still-open"),
            CancellationToken.None
        );
        Expect.That(markerResult == ClientPushResult.Queued, "marker queued on ungrouped channel");
        var ungroupedFrame = await ReadWithTimeoutAsync(ungrouped, ungroupedChannel);
        Expect.That(
            ungroupedFrame is not null
                && ungroupedFrame.Type == FrameType.Push
                && ReadPushString(ungroupedFrame.Payload.Span) == "ungrouped-still-open",
            "ungrouped channel still works after recovery"
        );

        // Reopen client channel on the same session (OT-SES-612); next push arrives.
        var reopened = await OpenReadyClientChannelAsync(grouped);
        await serverBContext
            .Clients.Group("room-1")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "after-recovery"));

        var frame = await ReadWithTimeoutAsync(grouped, reopened);
        Expect.That(frame is not null && frame.Type == FrameType.Push, "post-recovery push");
        Expect.That(
            ReadPushString(frame!.Payload.Span) == "after-recovery",
            "post-recovery payload arrived"
        );
    }

    [Test]
    public async Task CorruptBackplaneEnvelopeResetsAllGroupedChannelsAndRaisesReconnected()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        context.Reconnected += () => reconnected.TrySetResult();

        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);
        await groups.AddToGroupAsync("room-1");
        var channel = await OpenReadyClientChannelAsync(harness);

        await backplane.PublishAsync(
            context.Channel,
            new byte[] { 0xff, 0xfe },
            CancellationToken.None
        );

        await reconnected.Task.WaitAsync(Bound);
        await harness.WaitPeerResetAsync(channel, StreamResetCode.InternalError);
    }

    [Test]
    public async Task UnknownOperationResetsOnlyTargetGroupAndLeavesOtherGroupOpen()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        var reconnectedCount = 0;
        context.Reconnected += () => Interlocked.Increment(ref reconnectedCount);

        await using var target = SessionHarness.StartReady();
        await target.HandshakeAsync("member");
        await using var targetGroups = new GroupManager<ItemsHub>(context);
        targetGroups.BindSession(target.Server);
        await targetGroups.AddToGroupAsync("room-target");
        var targetChannel = await OpenReadyClientChannelAsync(target);

        await using var bystander = SessionHarness.StartReady();
        await bystander.HandshakeAsync("member");
        await using var bystanderGroups = new GroupManager<ItemsHub>(context);
        bystanderGroups.BindSession(bystander.Server);
        await bystanderGroups.AddToGroupAsync("room-other");
        var bystanderChannel = await OpenReadyClientChannelAsync(bystander);

        await context
            .Clients.Group("room-target")
            .SendAsync("v1/items/unknown", (c, o) => WriteString(c, o, "ignored"));

        await target.WaitPeerResetAsync(targetChannel, StreamResetCode.InternalError);
        Expect.That(Volatile.Read(ref reconnectedCount) == 0, "no hub-wide Reconnected signal");

        // Prove the bystander group channel stayed open and receives subsequent pushes.
        await context
            .Clients.Group("room-other")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "bystander-marker"));
        var bystanderFrame = await ReadWithTimeoutAsync(bystander, bystanderChannel);
        Expect.That(
            bystanderFrame is not null
                && bystanderFrame.Type == FrameType.Push
                && ReadPushString(bystanderFrame.Payload.Span) == "bystander-marker",
            "second group stayed open and received marker"
        );
    }

    [Test]
    public async Task UnknownOperationWithNoLocalMembersIsDroppedWithoutReset()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        var reconnectedCount = 0;
        context.Reconnected += () => Interlocked.Increment(ref reconnectedCount);

        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);
        await groups.AddToGroupAsync("room-1");
        var channel = await OpenReadyClientChannelAsync(harness);

        await context
            .Clients.Group("other-room")
            .SendAsync("v1/items/unknown", (c, o) => WriteString(c, o, "ignored"));

        await context
            .Clients.Group("room-1")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "still-here"));
        var frame = await ReadWithTimeoutAsync(harness, channel);
        Expect.That(Volatile.Read(ref reconnectedCount) == 0, "no signal for unsubscribed group");
        Expect.That(
            frame is not null
                && frame.Type == FrameType.Push
                && ReadPushString(frame.Payload.Span) == "still-here",
            "channel stayed open and delivered marker"
        );
    }

    [Test]
    public async Task ThrowingAndBlockingReconnectedHandlersRunOffLoopAndReportFailures()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        var releaseBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blockerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondRan = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        context.Reconnected += () =>
        {
            blockerEntered.TrySetResult();
            releaseBlocker.Task.GetAwaiter().GetResult();
            throw new InvalidOperationException("reconnected handler boom");
        };
        context.Reconnected += () => secondRan.TrySetResult();
        context.DeliveryFailed += ex => reported.TrySetResult(ex);

        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);
        await groups.AddToGroupAsync("room-1");
        var channel = await OpenReadyClientChannelAsync(harness);

        backplane.Cut(context.Channel);
        backplane.Restore(context.Channel);

        // Channel reset and subsequent delivery do not block on the Reconnected handler.
        await blockerEntered.Task.WaitAsync(Bound);
        await harness.WaitPeerResetAsync(channel, StreamResetCode.InternalError);
        var reopened = await OpenReadyClientChannelAsync(harness);
        await context
            .Clients.Group("room-1")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "while-blocked"));
        var frame = await ReadWithTimeoutAsync(harness, reopened);
        Expect.That(
            frame is not null
                && frame.Type == FrameType.Push
                && ReadPushString(frame.Payload.Span) == "while-blocked",
            "delivery loop kept running while Reconnected handler blocked"
        );

        releaseBlocker.TrySetResult();
        await secondRan.Task.WaitAsync(Bound);
        var failure = await reported.Task.WaitAsync(Bound);
        Expect.That(failure is InvalidOperationException, "throwing handler reported");
    }

    [Test]
    public async Task ResetClientChannelEntersInternalErrorResetBeforeCancellingCallToken()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var wrappedServer = new ResetOrderSession(pair.Server);
        await using var server = new SessionServer(
            wrappedServer,
            new SessionOptions { TimeProvider = new ManualTimeProvider(SessionHarness.Start) },
            new FixedSubjectValidator("alice"),
            new TestItemsCatalog()
        );
        server.Start();

        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Hello,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            ),
            CancellationToken.None
        );
        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Authenticate,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
            ),
            CancellationToken.None
        );
        using var cts = new CancellationTokenSource(Bound);
        var authRaw = await pair.Client.Control.ReadAsync(cts.Token);
        Expect.That(authRaw.Length > 0, "authenticated");

        var clientChannel = await pair.Client.OpenStreamAsync(cts.Token);
        await clientChannel.WriteAsync(
            FrameBytes.Encode(
                FrameType.Open,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteOpen(c, o, new Open(CLIENT_CHANNEL_KEY, []))
            ),
            cts.Token
        );
        await clientChannel.WriteAsync(FrameBytes.Encode(SessionFrame.End), cts.Token);
        Expect.That(
            await server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token),
            "client channel ready"
        );

        var stream = await wrappedServer.FirstStream.Task.WaitAsync(Bound);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var resetEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseReset = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var callCancelledWhenResetEntered = true;
        StreamResetCode? observedCode = null;
        CancellationToken activeWriteToken = default;

        stream.OnWrite = (ct) =>
        {
            activeWriteToken = ct;
            writeEntered.TrySetResult();
            return releaseWrite.Task;
        };
        stream.OnReset = (code) =>
        {
            observedCode = code;
            callCancelledWhenResetEntered = activeWriteToken.IsCancellationRequested;
            resetEntered.TrySetResult();
            return releaseReset.Task;
        };

        Expect.That(
            await server.PushAsync(
                NOTIFY_KEY,
                (c, o) => WriteString(c, o, "hold"),
                CancellationToken.None
            ) == ClientPushResult.Queued,
            "queued push to hold writer"
        );
        await writeEntered.Task.WaitAsync(Bound);

        server.ResetClientChannel(HUB_KEY);
        await resetEntered.Task.WaitAsync(Bound);

        Expect.That(
            observedCode == StreamResetCode.InternalError,
            "ResetAsync entered with internal-error"
        );
        Expect.That(
            !callCancelledWhenResetEntered,
            "ResetAsync(InternalError) was entered before CallCts was cancelled"
        );

        releaseReset.TrySetResult();
        releaseWrite.TrySetResult();
        var waitCancel = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var reg = activeWriteToken.Register(() => waitCancel.TrySetResult());
        await waitCancel.Task.WaitAsync(Bound);
    }

    [Test]
    public async Task ResetClientChannelReturnsWhileBlockingCancelCallbackAndStillEntersInternalError()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var wrappedServer = new ResetOrderSession(pair.Server);
        await using var server = new SessionServer(
            wrappedServer,
            new SessionOptions { TimeProvider = new ManualTimeProvider(SessionHarness.Start) },
            new FixedSubjectValidator("alice"),
            new TestItemsCatalog()
        );
        server.Start();

        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Hello,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            ),
            CancellationToken.None
        );
        await pair.Client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Authenticate,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
            ),
            CancellationToken.None
        );
        using var cts = new CancellationTokenSource(Bound);
        var authRaw = await pair.Client.Control.ReadAsync(cts.Token);
        Expect.That(authRaw.Length > 0, "authenticated");

        var clientChannel = await pair.Client.OpenStreamAsync(cts.Token);
        await clientChannel.WriteAsync(
            FrameBytes.Encode(
                FrameType.Open,
                SessionCodecKind.MessagePack,
                (c, o) => ProtocolCodec.WriteOpen(c, o, new Open(CLIENT_CHANNEL_KEY, []))
            ),
            cts.Token
        );
        await clientChannel.WriteAsync(FrameBytes.Encode(SessionFrame.End), cts.Token);
        Expect.That(
            await server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token),
            "client channel ready"
        );

        var stream = await wrappedServer.FirstStream.Task.WaitAsync(Bound);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var resetEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseReset = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        StreamResetCode? observedCode = null;
        CancellationToken activeWriteToken = default;

        stream.OnWrite = (ct) =>
        {
            activeWriteToken = ct;
            writeEntered.TrySetResult();
            return releaseWrite.Task;
        };
        stream.OnReset = (code) =>
        {
            observedCode = code;
            resetEntered.TrySetResult();
            return releaseReset.Task;
        };

        Expect.That(
            await server.PushAsync(
                NOTIFY_KEY,
                (c, o) => WriteString(c, o, "hold"),
                CancellationToken.None
            ) == ClientPushResult.Queued,
            "queued push to hold writer"
        );
        await writeEntered.Task.WaitAsync(Bound);

        using var blockCancel = new ManualResetEventSlim(initialState: false);
        var blockingCallbackEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var blockingReg = activeWriteToken.Register(() =>
        {
            blockingCallbackEntered.TrySetResult();
            blockCancel.Wait();
        });
        using var throwingReg = activeWriteToken.Register(() =>
            throw new InvalidOperationException("cancel callback fault")
        );

        try
        {
            var resetReturned = Task.Run(() => server.ResetClientChannel(HUB_KEY));
            await resetReturned.WaitAsync(Bound);
            await resetEntered.Task.WaitAsync(Bound);
            Expect.That(
                observedCode == StreamResetCode.InternalError,
                "ResetAsync(InternalError) fired while cancel callback was still blocked"
            );
            Expect.That(!blockCancel.IsSet, "blocking cancel callback was not released yet");
            await blockingCallbackEntered.Task.WaitAsync(Bound);
        }
        finally
        {
            blockCancel.Set();
            releaseReset.TrySetResult();
            releaseWrite.TrySetResult();
        }
    }

    private static async Task<IDuplexStream> OpenReadyClientChannelAsync(SessionHarness harness)
    {
        var channel = await harness.OpenOperationAsync(CLIENT_CHANNEL_KEY);
        await harness.WriteEndAsync(channel);
        using var cts = new CancellationTokenSource(Bound);
        var ready = await harness.Server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token);
        Expect.That(ready, "client channel ready");
        return channel;
    }

    private static async Task<SessionFrame?> ReadWithTimeoutAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        using var cts = new CancellationTokenSource(Bound);
        return await harness.ReadStreamAsync(stream).WaitAsync(cts.Token);
    }

    private static WireReason WriteString(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? new MessagePackWriter(output).WriteString(value)
            : new JsonWriter(output).WriteString(value);

    private static string ReadPushString(ReadOnlySpan<byte> payload)
    {
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, payload, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"ReadPush: {reason}");
        var reader = new MessagePackReader(push!.ValuePayload.Span);
        Expect.That(
            ProtocolText.ReadString(ref reader, out var text) == WireReason.None
                && text is not null
                && reader.Finish() == WireReason.None,
            "MP string decoded"
        );
        return text!;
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

    private sealed class ItemsHub
    {
        internal static readonly ItemsHub Instance = new();
    }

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

    private sealed class ResetOrderSession(IDuplexSession inner) : IDuplexSession
    {
        internal readonly TaskCompletionSource<ResetOrderStream> FirstStream = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IDuplexStream Control => inner.Control;
        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;
        public System.Net.IPAddress? RemoteAddress => inner.RemoteAddress;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (var stream in inner.AcceptStreamsAsync(cancellationToken))
            {
                var wrapped = new ResetOrderStream(stream);
                FirstStream.TrySetResult(wrapped);
                yield return wrapped;
            }
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);
    }

    private sealed class ResetOrderStream(IDuplexStream inner) : IDuplexStream
    {
        internal Func<CancellationToken, Task>? OnWrite;
        internal Func<StreamResetCode, Task>? OnReset;

        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (OnWrite is { } hook)
            {
                await hook(cancellationToken);
            }

            await inner.WriteAsync(frame, cancellationToken);
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public async ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            if (OnReset is { } hook)
            {
                await hook(code);
            }

            await inner.ResetAsync(code, cancellationToken);
        }

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }
}
