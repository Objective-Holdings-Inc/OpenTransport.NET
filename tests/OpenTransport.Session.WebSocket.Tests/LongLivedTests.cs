// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>Record hubs and client channels over a real WebSocket loopback (OT-SES-253, 610, 900).</summary>
[NotInParallel("session-websocket")]
internal sealed class LongLivedTests
{
    private const string ItemsHub = "v1/items";

    private const string ItemsClient = "v1/items/client";

    private const string ItemsNotify = "v1/items/notify";

    private static readonly HashSet<string> ItemPushes = new(StringComparer.Ordinal)
    {
        ItemsNotify,
    };

    [Test]
    public async Task OtSes253_702_RecordStreamSurvivesRefreshPastTheOldExpiry()
    {
        var hub = new BoardHub();
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        var stream = await OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectBoardAsync(stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        await ServerWritesEndedAsync(connected).ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        // REFRESHED is written before the re-judge of the live record stream. The re-judge runs its
        // record read check under a deadline on this clock, so it finishes before the clock moves on.
        await rejudged.Task.Bound().ConfigureAwait(false);
        await ServerWritesEndedAsync(connected).ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(200_000));
        Expect.That(connected.Server.Server.CloseCode is null, "the renewed session stayed up");
        await WriteMessageAsync(stream, Patch(null, 1)).ConfigureAwait(false);
        await ExpectBoardAsync(stream, BoardHub.PlanId, "Plan", 1).ConfigureAwait(false);
        Expect.That(hub.LastPrincipal?.Subject == "s1", hub.LastPrincipal?.Subject ?? "null");
        Expect.That(Enumerable.Contains(hub.LastPrincipal!.Roles, "member"), "member");
    }

    [Test]
    public async Task OtSes610_ClientChannelCall()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var channel = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
        var once = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(once == ClientPushResult.Queued, once.ToString());
        await ExpectPushAsync(channel, ItemsNotify, 1).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>hubs.json::client-channel-push-before-ready</c> (OT-SES-613).</summary>
    [Test]
    public async Task OtSes613_ClientChannelPushBeforeReadyIsNeverQueuedNorSent()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var early = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(early == ClientPushResult.Closed, early.ToString());
        var channel = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
        var queued = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 2),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(queued == ClientPushResult.Queued, queued.ToString());

        // The first call on the channel is the one sent after the END: the earlier call was never queued.
        await ExpectPushAsync(channel, ItemsNotify, 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_900_RefreshKeepsTheClientChannel()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var channel = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
        await ServerWritesEndedAsync(connected).ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(240_000));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        await ServerWritesEndedAsync(connected).ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(120_000));
        var pushed = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 2),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
        await ExpectPushAsync(channel, ItemsNotify, 2).ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    // The 30 s bound of a frame write (OT-SES-943) runs on the manual clock until the write ends on the server, which
    // can be after the client has read the frame: the clock moves only when no server write is left.
    private static Task ServerWritesEndedAsync(Connected connected) =>
        BudgetTests.WaitUntil(
            () => ((WebSocketDuplex)connected.Server.Transport).WriteUsers == 0,
            "the server's writes ended"
        );

    internal static async Task<IDuplexStream> OpenBoardAsync(SessionClient client, Guid id)
    {
        return await client
            .OpenCallAsync(
                new Open(BoardHub.Key, [new OpenParameter("id", new SlotValue.UuidValue(id))]),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
    }

    internal static async Task<SessionClientChannel> OpenItemsChannelAsync(Connected connected)
    {
        var ready = connected
            .Server.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var channel = await connected
            .Client.Client.OpenClientChannelAsync(ItemsClient, ItemPushes, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(await ready.Bound().ConfigureAwait(false), "the channel is not ready");
        return channel;
    }

    internal static Task WriteMessageAsync(IDuplexStream stream, byte[] payload) =>
        stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                CancellationToken.None
            )
            .Bound();

    internal static async Task ExpectBoardAsync(
        IDuplexStream stream,
        Guid id,
        string title,
        int votes
    )
    {
        var frame = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(frame.Type == FrameType.Message, $"got {frame.Type}");
        var expected = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteBoard(SessionCodecKind.MessagePack, expected, id, title, votes)
                == WireReason.None,
            "board"
        );
        Expect.That(frame.Payload.Span.SequenceEqual(expected.WrittenSpan), $"{title}/{votes}");
    }

    internal static async Task ExpectPushAsync(
        SessionClientChannel channel,
        string operation,
        long count
    )
    {
        var frame = await channel.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        var reason = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            frame!.Payload.Span,
            out var push
        );
        Expect.That(reason == WireReason.None && push is not null, reason.ToString());
        Expect.That(push!.Operation == operation, push.Operation);
        var expected = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(SessionCodecKind.MessagePack, expected, count)
                == WireReason.None,
            "tick"
        );
        Expect.That(push.ValuePayload.Span.SequenceEqual(expected.WrittenSpan), "value");
    }

    internal static byte[] Patch(string? title, int? votes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoardPatch(
            SessionCodecKind.MessagePack,
            buffer,
            title,
            votes
        );
        Expect.That(reason == WireReason.None, reason.ToString());
        return buffer.WrittenSpan.ToArray();
    }
}
