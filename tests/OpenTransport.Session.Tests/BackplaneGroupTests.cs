// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class BackplaneGroupTests
{
    private const string HUB_KEY = "v1/items";
    private const string CLIENT_CHANNEL_KEY = "v1/items/client";
    private const string NOTIFY_KEY = "v1/items/notify";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task InMemoryBackplaneDeliversMessagesInOrderPerChannel()
    {
        var backplane = new InMemoryBackplane();
        var receivedA = new List<byte>();
        var receivedB = new List<byte>();
        var other = new List<byte>();

        await using var subA = await backplane.SubscribeAsync(
            "ch-1",
            new RecordingSubscriber(m => receivedA.Add(m.Span[0])),
            CancellationToken.None
        );
        await using var subB = await backplane.SubscribeAsync(
            "ch-1",
            new RecordingSubscriber(m => receivedB.Add(m.Span[0])),
            CancellationToken.None
        );
        await using var subOther = await backplane.SubscribeAsync(
            "ch-2",
            new RecordingSubscriber(m => other.Add(m.Span[0])),
            CancellationToken.None
        );

        var source = new byte[] { 1 };
        await backplane.PublishAsync("ch-1", source, CancellationToken.None);
        source[0] = 99;
        await backplane.PublishAsync("ch-1", new byte[] { 2 }, CancellationToken.None);
        await backplane.PublishAsync("ch-1", new byte[] { 3 }, CancellationToken.None);

        Expect.That(
            receivedA.Count == 3 && receivedA[0] == 1 && receivedA[1] == 2 && receivedA[2] == 3,
            "subscriber A received copied bytes in FIFO order"
        );
        Expect.That(
            receivedB.Count == 3 && receivedB[0] == 1 && receivedB[1] == 2 && receivedB[2] == 3,
            "subscriber B received copied bytes in FIFO order"
        );
        Expect.That(other.Count == 0, "other channel stayed isolated");
    }

    [Test]
    public async Task InMemoryBackplaneReentrantPublishPreservesOrderWithoutDeadlock()
    {
        var backplane = new InMemoryBackplane();
        var received = new List<byte>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var republished = false;

        await using var sub = await backplane.SubscribeAsync(
            "ch-re",
            new RecordingSubscriber(m =>
            {
                var value = m.Span[0];
                lock (received)
                {
                    received.Add(value);
                    if (received.Count == 3)
                    {
                        done.TrySetResult();
                    }
                }

                if (!republished && value == 1)
                {
                    republished = true;
                    backplane
                        .PublishAsync("ch-re", new byte[] { 3 }, CancellationToken.None)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
                }
            }),
            CancellationToken.None
        );

        await backplane.PublishAsync("ch-re", new byte[] { 1 }, CancellationToken.None);
        await backplane.PublishAsync("ch-re", new byte[] { 2 }, CancellationToken.None);
        await done.Task.WaitAsync(Bound);

        Expect.That(
            received.Count == 3 && received[0] == 1 && received[1] == 3 && received[2] == 2,
            "re-entrant publish drained before next outer publish"
        );
    }

    [Test]
    public async Task InMemoryBackplaneUnsubscribeStopsDeliveryAndEmptyPublishSucceeds()
    {
        var backplane = new InMemoryBackplane();
        await backplane.PublishAsync("empty", new byte[] { 7 }, CancellationToken.None);

        var count = 0;
        var sub = await backplane.SubscribeAsync(
            "ch-u",
            new RecordingSubscriber(_ => count++),
            CancellationToken.None
        );
        await backplane.PublishAsync("ch-u", new byte[] { 1 }, CancellationToken.None);
        await sub.DisposeAsync();
        await backplane.PublishAsync("ch-u", new byte[] { 2 }, CancellationToken.None);

        Expect.That(count == 1, "no delivery after unsubscribe");
    }

    [Test]
    public async Task InMemoryBackplaneThrowingSubscriberDoesNotSkipOtherSubscribersOrStrandQueue()
    {
        var backplane = new InMemoryBackplane();
        var received = new List<byte>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var throwing = await backplane.SubscribeAsync(
            "ch-throw",
            new RecordingSubscriber(m =>
            {
                if (m.Span[0] == 1)
                {
                    throw new InvalidOperationException("subscriber boom");
                }
            }),
            CancellationToken.None
        );
        await using var healthy = await backplane.SubscribeAsync(
            "ch-throw",
            new RecordingSubscriber(m =>
            {
                lock (received)
                {
                    received.Add(m.Span[0]);
                    if (received.Count == 2)
                    {
                        done.TrySetResult();
                    }
                }
            }),
            CancellationToken.None
        );

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            backplane.PublishAsync("ch-throw", new byte[] { 1 }, CancellationToken.None).AsTask()
        );
        await backplane.PublishAsync("ch-throw", new byte[] { 2 }, CancellationToken.None);
        await done.Task.WaitAsync(Bound);

        Expect.That(
            received.Count == 2 && received[0] == 1 && received[1] == 2,
            "healthy subscriber received both messages despite throwing sibling"
        );
    }

    [Test]
    public void BackplaneCodecRoundTripsAndRefusesMalformedEnvelopes()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var value = new byte[] { 0x01, 0x02, 0x03 };
        var reason = BackplaneCodec.WritePushEnvelope(buffer, "room-1", NOTIFY_KEY, value);
        Expect.That(reason == WireReason.None, $"WritePushEnvelope: {reason}");

        var ok = BackplaneCodec.TryReadPushEnvelope(
            buffer.WrittenSpan,
            out var groupName,
            out var operationKey,
            out var decodedValue
        );
        Expect.That(ok, "valid envelope decoded");
        Expect.That(groupName == "room-1", "group matched");
        Expect.That(operationKey == NOTIFY_KEY, "operation matched");
        Expect.That(decodedValue.SequenceEqual(value), "value bytes matched");

        // Truncated
        Expect.That(
            !BackplaneCodec.TryReadPushEnvelope(buffer.WrittenSpan[..^1], out _, out _, out _),
            "truncated envelope refused"
        );

        // Trailing byte
        var withTrailing = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(withTrailing);
        Expect.That(
            !BackplaneCodec.TryReadPushEnvelope(withTrailing, out _, out _, out _),
            "trailing byte refused"
        );

        // Empty group name
        var emptyGroup = new ArrayBufferWriter<byte>();
        Expect.That(
            BackplaneCodec.WritePushEnvelope(emptyGroup, string.Empty, NOTIFY_KEY, value)
                == WireReason.None,
            "write empty group"
        );
        Expect.That(
            !BackplaneCodec.TryReadPushEnvelope(emptyGroup.WrittenSpan, out _, out _, out _),
            "empty group refused"
        );

        // Empty operation key
        var emptyOp = new ArrayBufferWriter<byte>();
        Expect.That(
            BackplaneCodec.WritePushEnvelope(emptyOp, "room-1", string.Empty, value)
                == WireReason.None,
            "write empty op"
        );
        Expect.That(
            !BackplaneCodec.TryReadPushEnvelope(emptyOp.WrittenSpan, out _, out _, out _),
            "empty operation refused"
        );

        // Wrong array length
        var wrongLength = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(wrongLength);
        Expect.That(writer.WriteArrayHeader(2) == WireReason.None, "write header");
        Expect.That(writer.WriteString("room-1") == WireReason.None, "write string");
        writer.WriteBytes(value);
        writer.EndContainer();
        Expect.That(
            !BackplaneCodec.TryReadPushEnvelope(wrongLength.WrittenSpan, out _, out _, out _),
            "wrong array length refused"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task GroupPushCrossesTwoServersAndCarriesNoGroupOrSubjectOnWire(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        var backplane = new InMemoryBackplane();
        var descriptor = new ItemsGroupDescriptor();
        await using var serverAContext = new HubContext<ItemsHub>(backplane, descriptor);
        await using var serverBContext = new HubContext<ItemsHub>(backplane, descriptor);

        await using var harnessA = SessionHarness.StartReady(transport: transport, codec: codec);
        await harnessA.HandshakeAsync("member");
        await using var groupsA = new GroupManager<ItemsHub>(serverAContext);
        // Simulate joining inside IOpenTransportSessionScopeInitializer before BindSession runs.
        await groupsA.AddToGroupAsync("secret-room-42");
        await groupsA.AddToGroupAsync("secret-room-42");
        groupsA.BindSession(harnessA.Server);

        var channel = await OpenReadyClientChannelAsync(harnessA);

        await serverBContext
            .Clients.Group("secret-room-42")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "hello-cross-server"));

        var frame = await ReadWithTimeoutAsync(harnessA, channel);
        Expect.That(frame is not null && frame.Type == FrameType.Push, "received PUSH frame");
        var wireText = Encoding.UTF8.GetString(frame!.Payload.Span);
        Expect.That(
            !wireText.Contains("secret-room-42", StringComparison.Ordinal),
            "group name never appears on wire"
        );
        Expect.That(
            !wireText.Contains("member", StringComparison.Ordinal),
            "subject never appears on wire"
        );
        Expect.That(
            ReadPushString(codec, frame.Payload.Span) == "hello-cross-server",
            "payload decoded cleanly"
        );

        await groupsA.RemoveFromGroupAsync("secret-room-42");
        await serverBContext
            .Clients.Group("secret-room-42")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "after-leave"));
        await serverBContext
            .Clients.Group("other-room")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "other-room"));

        // Rejoin and send a marker to prove neither earlier message was delivered.
        await groupsA.AddToGroupAsync("secret-room-42");
        await serverBContext
            .Clients.Group("secret-room-42")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "marker"));

        var markerFrame = await ReadWithTimeoutAsync(harnessA, channel);
        Expect.That(markerFrame is not null && markerFrame.Type == FrameType.Push, "marker push");
        Expect.That(
            ReadPushString(codec, markerFrame!.Payload.Span) == "marker",
            "no message delivered after leave or to other group"
        );

        // Dispose ends membership automatically: prove no message published after dispose arrives.
        await groupsA.DisposeAsync();
        await ExpectThrowsAsync<ObjectDisposedException>(() =>
            groupsA.AddToGroupAsync("secret-room-42").AsTask()
        );
        await serverBContext
            .Clients.Group("secret-room-42")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "after-dispose"));

        await using var rejoined = new GroupManager<ItemsHub>(serverAContext);
        rejoined.BindSession(harnessA.Server);
        await rejoined.AddToGroupAsync("secret-room-42");
        await serverBContext
            .Clients.Group("secret-room-42")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "dispose-marker"));
        var disposeMarkerFrame = await ReadWithTimeoutAsync(harnessA, channel);
        Expect.That(
            disposeMarkerFrame is not null
                && disposeMarkerFrame.Type == FrameType.Push
                && ReadPushString(codec, disposeMarkerFrame.Payload.Span) == "dispose-marker",
            "no message delivered after DisposeAsync"
        );
    }

    [Test]
    public async Task HubContextDisposeCompletesWhenConcurrentSubscriptionDisposeThrows()
    {
        var disposeFault = new InvalidOperationException("subscription dispose failed");
        var backplane = new DisposeThrowsOnSubscriptionBackplane(disposeFault);
        var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);

        // Start subscribe so HubContext has an in-flight SubscribeCoreAsync, then dispose the
        // context while the subscription is held so disposeNow takes the throwing DisposeAsync path.
        var join = groups.AddToGroupAsync("room-dispose");
        await backplane.SubscribeStarted.Task.WaitAsync(Bound);
        var disposing = context.DisposeAsync().AsTask();
        backplane.ReleaseSubscribe.TrySetResult();
        await ExpectThrowsAsync<InvalidOperationException>(() => join.AsTask());
        await disposing.WaitAsync(Bound);
        Expect.That(
            disposing.IsCompletedSuccessfully,
            "DisposeAsync completed after subscription dispose fault"
        );
    }

    [Test]
    public async Task InMemoryBackplaneOverflowGapFiresBeforePostGapMessagesUnderSustainedPublish()
    {
        var backplane = new InMemoryBackplane();
        var order = new ConcurrentQueue<string>();
        using var holdFirst = new ManualResetEventSlim(initialState: false);
        using var holdThird = new ManualResetEventSlim(initialState: false);
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var thirdEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var delivered = 0;
        await using var sub = await backplane.SubscribeAsync(
            "ch-gap-order",
            new RecordingSubscriber(
                m =>
                {
                    var n = Interlocked.Increment(ref delivered);
                    order.Enqueue("msg:" + m.Span[0]);
                    if (n == 1)
                    {
                        firstEntered.TrySetResult();
                        holdFirst.Wait();
                    }
                    else if (n == 3)
                    {
                        // After msg:1 + two msg:2 deliveries, the reconnect sentinel is still queued
                        // and there is room for a post-gap publish.
                        thirdEntered.TrySetResult();
                        holdThird.Wait();
                    }
                },
                () => order.Enqueue("gap")
            ),
            CancellationToken.None
        );

        var firstPublish = Task.Run(() =>
            backplane
                .PublishAsync("ch-gap-order", new byte[] { 1 }, CancellationToken.None)
                .AsTask()
        );
        await firstEntered.Task.WaitAsync(Bound);

        var overflowed = false;
        try
        {
            for (var i = 0; i < InMemoryBackplane.MAX_PENDING_MESSAGES; i++)
            {
                await backplane.PublishAsync(
                    "ch-gap-order",
                    new byte[] { 2 },
                    CancellationToken.None
                );
            }

            await backplane.PublishAsync("ch-gap-order", new byte[] { 3 }, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            overflowed = true;
        }

        Expect.That(overflowed, "overflow threw");

        holdFirst.Set();
        await firstPublish.WaitAsync(Bound);
        await thirdEntered.Task.WaitAsync(Bound);

        await backplane.PublishAsync("ch-gap-order", new byte[] { 9 }, CancellationToken.None);

        holdThird.Set();

        using var cts = new CancellationTokenSource(Bound);
        while (!order.Contains("gap") || !order.Contains("msg:9"))
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(1, cts.Token);
        }

        var items = order.ToArray();
        var gapIndex = Array.IndexOf(items, "gap");
        var postGapIndex = Array.IndexOf(items, "msg:9");
        Expect.That(gapIndex >= 0, "gap signalled");
        Expect.That(
            postGapIndex > gapIndex,
            "post-gap message is delivered after the reconnect sentinel"
        );
        for (var i = 0; i < gapIndex; i++)
        {
            Expect.That(
                items[i] != "msg:9",
                "no post-gap message appears before the reconnect sentinel"
            );
        }
    }

    [Test]
    public async Task InMemoryBackplaneSecondOverflowBehindUndrainedSentinelEmitsSecondGap()
    {
        var backplane = new InMemoryBackplane();
        var order = new ConcurrentQueue<string>();
        using var holdFirst = new ManualResetEventSlim(initialState: false);
        using var holdThird = new ManualResetEventSlim(initialState: false);
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var thirdEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var delivered = 0;
        await using var sub = await backplane.SubscribeAsync(
            "ch-gap-second",
            new RecordingSubscriber(
                m =>
                {
                    var n = Interlocked.Increment(ref delivered);
                    order.Enqueue("msg:" + m.Span[0]);
                    if (n == 1)
                    {
                        firstEntered.TrySetResult();
                        holdFirst.Wait();
                    }
                    else if (n == 3)
                    {
                        thirdEntered.TrySetResult();
                        holdThird.Wait();
                    }
                },
                () => order.Enqueue("gap")
            ),
            CancellationToken.None
        );

        var firstPublish = Task.Run(() =>
            backplane
                .PublishAsync("ch-gap-second", new byte[] { 1 }, CancellationToken.None)
                .AsTask()
        );
        await firstEntered.Task.WaitAsync(Bound);

        try
        {
            for (var i = 0; i < InMemoryBackplane.MAX_PENDING_MESSAGES; i++)
            {
                await backplane.PublishAsync(
                    "ch-gap-second",
                    new byte[] { 2 },
                    CancellationToken.None
                );
            }

            await backplane.PublishAsync("ch-gap-second", new byte[] { 3 }, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // First overflow enqueued the first reconnect sentinel at the tail.
        }

        holdFirst.Set();
        await firstPublish.WaitAsync(Bound);
        await thirdEntered.Task.WaitAsync(Bound);

        // One post-gap message behind the undrained first sentinel clears GapAtTail (Pending was
        // 4095 after two head deliveries). The next publish must overflow with a second sentinel.
        await backplane.PublishAsync("ch-gap-second", new byte[] { 8 }, CancellationToken.None);
        var secondOverflow = false;
        try
        {
            await backplane.PublishAsync("ch-gap-second", new byte[] { 8 }, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            secondOverflow = true;
        }

        Expect.That(secondOverflow, "second overflow threw behind undrained first sentinel");

        holdThird.Set();

        using var cts = new CancellationTokenSource(Bound);
        while (order.Count(x => x == "gap") < 2)
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(1, cts.Token);
        }

        var items = order.ToArray();
        var firstGap = Array.IndexOf(items, "gap");
        var secondGap = Array.IndexOf(items, "gap", firstGap + 1);
        Expect.That(
            firstGap >= 0 && secondGap > firstGap,
            "two reconnect sentinels were delivered"
        );
        Expect.That(
            items
                .Skip(firstGap + 1)
                .Take(secondGap - firstGap - 1)
                .Any(x => x.StartsWith("msg:", StringComparison.Ordinal)),
            "post-gap batch sits between the two reconnect sentinels"
        );
    }

    [Test]
    public async Task ThrowingHubGroupDescriptorResetsRecipientsFailClosed()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(
            backplane,
            new ThrowingItemsGroupDescriptor()
        );
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        context.DeliveryFailed += ex => reported.TrySetResult(ex);
        await using var harness = SessionHarness.StartReady(codec: SessionCodecKind.MessagePack);
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);
        await groups.AddToGroupAsync("room-throw");
        var channel = await OpenReadyClientChannelAsync(harness);

        await context
            .Clients.Group("room-throw")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "boom"));

        await harness.WaitPeerResetAsync(channel, StreamResetCode.InternalError);
        var failure = await reported.Task.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            failure is InvalidOperationException,
            "descriptor throw is reported via DeliveryFailed"
        );
    }

    [Test]
    public async Task FailingBackplaneThrowsOnSend()
    {
        var backplane = new FailingBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            context
                .Clients.Group("room-1")
                .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "boom"))
                .AsTask()
        );
    }

    [Test]
    public async Task SynchronousSubscribeFailureIsNotCachedAndSubsequentAttemptSucceeds()
    {
        var backplane = new FailOnceSyncBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);

        await ExpectThrowsAsync<InvalidOperationException>(() =>
            groups.AddToGroupAsync("room-retry").AsTask()
        );

        await groups.AddToGroupAsync("room-retry");
        var channel = await OpenReadyClientChannelAsync(harness);
        await context
            .Clients.Group("room-retry")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "recovered"));
        var frame = await ReadWithTimeoutAsync(harness, channel);
        Expect.That(
            frame is not null
                && frame.Type == FrameType.Push
                && ReadPushString(SessionCodecKind.MessagePack, frame.Payload.Span) == "recovered",
            "retry succeeded after synchronous SubscribeAsync throw"
        );
    }

    [Test]
    public async Task OversizedMessagePackPushIsRefusedAtPublishWithoutResettingGroup()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());
        await using var harness = SessionHarness.StartReady(codec: SessionCodecKind.MessagePack);
        await harness.HandshakeAsync("member");
        await using var groups = new GroupManager<ItemsHub>(context);
        groups.BindSession(harness.Server);
        await groups.AddToGroupAsync("room-limit");
        var channel = await OpenReadyClientChannelAsync(harness);

        var tooLarge = new string('a', SessionLimits.MessagePayload + 1);
        await ExpectThrowsAsync<InvalidOperationException>(() =>
            context
                .Clients.Group("room-limit")
                .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, tooLarge))
                .AsTask()
        );

        Expect.That(channel.PeerReset is null, "group member channel was not reset");
        await context
            .Clients.Group("room-limit")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "still-open"));
        var frame = await ReadWithTimeoutAsync(harness, channel);
        Expect.That(
            frame is not null
                && frame.Type == FrameType.Push
                && ReadPushString(SessionCodecKind.MessagePack, frame.Payload.Span) == "still-open",
            "group member still receives pushes after refused oversized publish"
        );
    }

    [Test]
    public async Task DistinctHubTypesWithSameHubKeyUseDistinctBackplaneChannels()
    {
        var backplane = new InMemoryBackplane();
        await using var contextA = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());
        await using var contextB = new HubContext<OtherItemsHub>(
            backplane,
            new OtherItemsGroupDescriptor()
        );
        Expect.That(
            !string.Equals(contextA.Channel, contextB.Channel, StringComparison.Ordinal),
            "different hub types sharing the same HubKey use distinct channels"
        );
    }

    [Test]
    public async Task InMemoryBackplaneOverflowThrowsAndSignalsGap()
    {
        var backplane = new InMemoryBackplane();
        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enteredFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var first = 1;
        await using var sub = await backplane.SubscribeAsync(
            "ch-overflow",
            new RecordingSubscriber(
                _ =>
                {
                    if (Interlocked.Exchange(ref first, 0) == 1)
                    {
                        enteredFirst.TrySetResult();
                        releaseFirst.Task.GetAwaiter().GetResult();
                    }
                },
                () => reconnected.TrySetResult()
            ),
            CancellationToken.None
        );

        var firstPublish = Task.Run(() =>
            backplane.PublishAsync("ch-overflow", new byte[] { 1 }, CancellationToken.None).AsTask()
        );
        await enteredFirst.Task.WaitAsync(Bound);

        var overflowed = false;
        try
        {
            for (var i = 0; i <= InMemoryBackplane.MAX_PENDING_MESSAGES + 1; i++)
            {
                await backplane.PublishAsync(
                    "ch-overflow",
                    new byte[] { 2 },
                    CancellationToken.None
                );
            }
        }
        catch (InvalidOperationException)
        {
            overflowed = true;
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        await firstPublish.WaitAsync(Bound);
        Expect.That(overflowed, "queue overflow threw InvalidOperationException");
        await reconnected.Task.WaitAsync(Bound);
    }

    [Test]
    public async Task InMemoryBackplaneOversizedPublishOnIdleChannelSignalsGapAndCleansUp()
    {
        var backplane = new InMemoryBackplane();
        var reconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var sub = await backplane.SubscribeAsync(
            "ch-idle-overflow",
            new RecordingSubscriber(_ => { }, () => reconnected.TrySetResult()),
            CancellationToken.None
        );

        var oversized = new byte[(int)InMemoryBackplane.MAX_PENDING_BYTES + 1];
        await ExpectThrowsAsync<InvalidOperationException>(() =>
            backplane.PublishAsync("ch-idle-overflow", oversized, CancellationToken.None).AsTask()
        );
        await reconnected.Task.WaitAsync(Bound);
        await sub.DisposeAsync();
    }

    [Test]
    public async Task OversizedJsonEncodingResetsJsonClientChannelAndDeliversToMessagePack()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        await using var mpHarness = SessionHarness.StartReady(codec: SessionCodecKind.MessagePack);
        await mpHarness.HandshakeAsync("member");
        await using var mpGroups = new GroupManager<ItemsHub>(context);
        mpGroups.BindSession(mpHarness.Server);
        await mpGroups.AddToGroupAsync("room-big");
        var mpChannel = await OpenReadyClientChannelAsync(mpHarness);

        await using var jsonHarness = SessionHarness.StartReady(codec: SessionCodecKind.Json);
        await jsonHarness.HandshakeAsync("member");
        await using var jsonGroups = new GroupManager<ItemsHub>(context);
        jsonGroups.BindSession(jsonHarness.Server);
        await jsonGroups.AddToGroupAsync("room-big");
        var jsonChannel = await OpenReadyClientChannelAsync(jsonHarness);

        // 750,000 U+0001 chars: ~750 KB in MessagePack (allowed), ~4.5 MB escaped in JSON (> 4 MiB limit).
        var payload = new string('\u0001', 750_000);
        await context
            .Clients.Group("room-big")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, payload));

        var mpFrame = await ReadWithTimeoutAsync(mpHarness, mpChannel);
        Expect.That(mpFrame is not null && mpFrame.Type == FrameType.Push, "MP received push");
        Expect.That(
            ReadPushString(SessionCodecKind.MessagePack, mpFrame!.Payload.Span) == payload,
            "MP payload intact"
        );

        await jsonHarness.WaitPeerResetAsync(jsonChannel, StreamResetCode.InternalError);
    }

    [Test]
    public async Task SlowClientGets503WithoutBlockingOtherGroupMember()
    {
        var backplane = new InMemoryBackplane();
        await using var context = new HubContext<ItemsHub>(backplane, new ItemsGroupDescriptor());

        await using var fastHarness = SessionHarness.StartReady(
            codec: SessionCodecKind.MessagePack
        );
        await fastHarness.HandshakeAsync("member");
        await using var fastGroups = new GroupManager<ItemsHub>(context);
        fastGroups.BindSession(fastHarness.Server);
        await fastGroups.AddToGroupAsync("room-slow");
        var fastChannel = await OpenReadyClientChannelAsync(fastHarness);

        await using var slowHarness = SessionHarness.StartReady(
            codec: SessionCodecKind.MessagePack
        );
        await slowHarness.HandshakeAsync("member");
        await using var slowGroups = new GroupManager<ItemsHub>(context);
        slowGroups.BindSession(slowHarness.Server);
        await slowGroups.AddToGroupAsync("room-slow");
        var slowChannel = await OpenReadyClientChannelAsync(slowHarness);

        // Hold the slow client's first write so its channel queue fills past the 1,024-call limit.
        var holdWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enteredWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        slowHarness.HoldNextOperationWrite = holdWrite;
        slowHarness.HeldOperationWriteEntered = enteredWrite;

        await context
            .Clients.Group("room-slow")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "msg-0"));
        await enteredWrite.Task.WaitAsync(Bound);

        for (var i = 1; i <= SessionLimits.ClientChannelQueueCalls + 2; i++)
        {
            await context
                .Clients.Group("room-slow")
                .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, $"msg-{i}"));
        }

        // Fast client receives messages immediately while slow client's write is still held.
        var first = await ReadWithTimeoutAsync(fastHarness, fastChannel);
        Expect.That(first is not null && first.Type == FrameType.Push, "fast client got first");

        // Release the held write so the slow client drains queued calls and observes PROBLEM 503 client-too-slow.
        holdWrite.TrySetResult();
        var sawTooSlow = false;
        for (var i = 0; i < SessionLimits.ClientChannelQueueCalls + 10; i++)
        {
            var frame = await ReadWithTimeoutAsync(slowHarness, slowChannel);
            if (frame is null)
            {
                break;
            }

            if (frame.Type == FrameType.Problem)
            {
                Expect.That(
                    ProtocolCodec.ReadProblem(
                        SessionCodecKind.MessagePack,
                        frame.Payload.Span,
                        out var problem
                    ) == WireReason.None
                        && problem is not null
                        && problem.Status == ProblemCodes.ClientTooSlow.Status,
                    "slow client ended with 503 client-too-slow"
                );
                sawTooSlow = true;
                break;
            }
        }

        Expect.That(sawTooSlow, "slow client received PROBLEM 503 client-too-slow");
    }

    private static async Task<IDuplexStream> OpenReadyClientChannelAsync(SessionHarness harness)
    {
        var channel = await harness.OpenOperationAsync(CLIENT_CHANNEL_KEY);
        await harness.WriteEndAsync(channel);
        using var cts = new CancellationTokenSource(Bound);
        var ready = await harness.Server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token);
        Expect.That(ready, "client channel became ready");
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

    private static string ReadPushString(SessionCodecKind codec, ReadOnlySpan<byte> payload)
    {
        var reason = ProtocolCodec.ReadPush(codec, payload, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"ReadPush: {reason}");
        Expect.That(push!.Operation == NOTIFY_KEY, "push operation key matched");
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(push.ValuePayload.Span);
            Expect.That(
                ProtocolText.ReadString(ref reader, out var text) == WireReason.None
                    && text is not null
                    && reader.Finish() == WireReason.None,
                "MP push string decoded"
            );
            return text!;
        }

        var json = new JsonReader(push.ValuePayload.Span);
        Expect.That(
            ProtocolText.ReadString(ref json, out var jsonText) == WireReason.None
                && jsonText is not null
                && json.Finish() == WireReason.None,
            "JSON push string decoded"
        );
        return jsonText!;
    }

    private static async Task ExpectThrowsAsync<T>(Func<Task> action)
        where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(T).Name} was not thrown");
    }

    private sealed class ItemsHub
    {
        internal static readonly ItemsHub Instance = new();
    }

    private sealed class OtherItemsHub
    {
        internal static readonly OtherItemsHub Instance = new();
    }

    private sealed class OtherItemsGroupDescriptor : IOpenTransportHubGroupDescriptor<OtherItemsHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        ) => false;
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

    private sealed class RecordingSubscriber(
        Action<ReadOnlyMemory<byte>> onMessage,
        Action? onReconnected = null
    ) : IOpenTransportBackplaneSubscriber
    {
        public void OnMessage(ReadOnlyMemory<byte> message) => onMessage(message);

        public void OnReconnected() => onReconnected?.Invoke();
    }

    private sealed class FailOnceSyncBackplane : IOpenTransportBackplane
    {
        private readonly InMemoryBackplane _inner = new();
        private int _failed;

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => _inner.PublishAsync(channel, message, cancellationToken);

        public ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                throw new InvalidOperationException("sync subscribe failure");
            }

            return _inner.SubscribeAsync(channel, subscriber, cancellationToken);
        }
    }

    private sealed class ThrowingItemsGroupDescriptor : IOpenTransportHubGroupDescriptor<ItemsHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        ) => throw new InvalidOperationException("descriptor failed");
    }

    private sealed class DisposeThrowsOnSubscriptionBackplane(Exception disposeFault)
        : IOpenTransportBackplane
    {
        private readonly InMemoryBackplane _inner = new();

        internal TaskCompletionSource SubscribeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseSubscribe { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => _inner.PublishAsync(channel, message, cancellationToken);

        public async ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        )
        {
            SubscribeStarted.TrySetResult();
            await ReleaseSubscribe.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var inner = await _inner
                .SubscribeAsync(channel, subscriber, cancellationToken)
                .ConfigureAwait(false);
            return new ThrowingDisposeSubscription(inner, disposeFault);
        }

        private sealed class ThrowingDisposeSubscription(
            IAsyncDisposable inner,
            Exception disposeFault
        ) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                throw disposeFault;
            }
        }
    }

    private sealed class FailingBackplane : IOpenTransportBackplane
    {
        public ValueTask PublishAsync(
            string channel,
            ReadOnlyMemory<byte> message,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("backplane down");

        public ValueTask<IAsyncDisposable> SubscribeAsync(
            string channel,
            IOpenTransportBackplaneSubscriber subscriber,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("backplane down");
    }
}
