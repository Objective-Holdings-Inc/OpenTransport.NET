// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>Record hubs and client channels over a real WebTransport loopback.</summary>
[NotInParallel("session-webtransport")]
internal sealed class LongLivedLoopbackTests
{
    private const string ItemsHub = "v1/items";

    private const string ItemsClient = "v1/items/client";

    private const string ItemsNotify = "v1/items/notify";

    private const int CallCap = SessionLimits.ClientChannelQueueCalls;

    /// <summary>
    /// Just under the 4 MiB message limit, and far above the transport's initial stream window, so the
    /// record write cannot finish while the client does not read.
    /// </summary>
    private const int RecordLargerThanStreamWindow = SessionLimits.MessagePayload - 4096;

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
        var stream = await OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectBoardAsync(stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        loop.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        // The server answers REFRESHED before it re-judges the record stream, and the re-judge has its own deadline on
        // this clock: the clock moves on only when the re-judge has finished, or the deadline resets the stream.
        await rejudged.Task.Bound().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(200_000));
        Expect.That(connected.Server.Server.CloseCode is null, "the renewed session stayed up");
        await WriteMessageAsync(stream, Patch(null, 1)).ConfigureAwait(false);
        await ExpectBoardAsync(stream, BoardHub.PlanId, "Plan", 1).ConfigureAwait(false);
        Expect.That(hub.LastPrincipal?.Subject == "s1", hub.LastPrincipal?.Subject ?? "null");
        Expect.That(Enumerable.Contains(hub.LastPrincipal!.Roles, "member"), "member");
    }

    [Test]
    public async Task OtSes253_312_DemoteEndsTheAdminChannelAndKeepsTheMemberChannel()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Tokens.Next = "member-promoted";
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var alertsReady = connected
            .Server.Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var alerts = await connected
            .Client.Client.OpenClientChannelAsync(
                "v1/alerts/client",
                new HashSet<string>(StringComparer.Ordinal) { "v1/alerts/alert" },
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(await alertsReady.Bound().ConfigureAwait(false), "alerts channel is not ready");
        var channel = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        await ExpectProblemAsync(alerts.Stream, 403, "forbidden").ConfigureAwait(false);
        var pushed = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 3),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
        await ExpectPushAsync(channel, ItemsNotify, 3).ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes253_312_DemoteEndsTheRecordAndKeepsNullRolesStream()
    {
        var hub = new BoardHub();
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        var handler = new GateHandler();
        await using var loop = await Loopback
            .StartAsync(handler, recordHubs: [hub])
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var board = await OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectBoardAsync(board, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
            var feed = await connected
                .Client.Client.OpenCallAsync(new Open("v1/public/feed", []), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Entered.Task.Bound().ConfigureAwait(false);
            var feedRead = feed.ReadAsync(CancellationToken.None).AsTask();
            var rejudged = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            connected.Server.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
            loop.Time.Advance(TimeSpan.FromMilliseconds(150_000));
            loop.Tokens.Next = "member-demoted";
            var lifetime = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
            await rejudged.Task.Bound().ConfigureAwait(false);
            await ExpectProblemAsync(board, 403, "forbidden").ConfigureAwait(false);
            Expect.That(!feedRead.IsCompleted, "the null-roles stream was ended on refresh");
            Expect.That(
                !handler.Cancelled.Task.IsCompleted,
                "the null-roles handler was cancelled on refresh"
            );
            handler.Gate.TrySetResult();
            var end = Frames.Read(await feedRead.Bound().ConfigureAwait(false));
            Expect.That(end.Type == FrameType.End, $"got {end.Type}");
            await handler.Completed.Task.Bound().ConfigureAwait(false);
            Expect.That(connected.Client.Client.CloseCode is null, "client closed");
            Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        }
        finally
        {
            handler.Gate.TrySetResult();
        }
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
    public async Task OtSes610_613_ClientChannelCallAndCallCap()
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
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.ChannelEnded = ended;
        await channel
            .Stream.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await ended.Task.Bound().ConfigureAwait(false);

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.BlockNextOperationWrite = blocked;
        connected.Server.Server.OperationWriteEntered = entered;
        SessionClientChannel? capped = null;
        try
        {
            capped = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
            for (var i = 0; i < CallCap; i++)
            {
                var queued = await connected
                    .Server.Server.PushAsync(
                        ItemsNotify,
                        (codec, output) => ProtocolCodec.WriteTick(codec, output, i),
                        CancellationToken.None
                    )
                    .Bound()
                    .ConfigureAwait(false);
                Expect.That(queued == ClientPushResult.Queued, $"{i} {queued}");
            }

            await entered.Task.Bound().ConfigureAwait(false);
            var crossing = await connected
                .Server.Server.PushAsync(
                    ItemsNotify,
                    (codec, output) => ProtocolCodec.WriteTick(codec, output, CallCap),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            Expect.That(crossing == ClientPushResult.Closed, crossing.ToString());
        }
        finally
        {
            blocked.TrySetResult();
        }

        for (var i = 0; i < CallCap; i++)
        {
            await ExpectPushAsync(capped!, ItemsNotify, i).ConfigureAwait(false);
        }

        await ExpectProblemAsync(capped!.Stream, 503, "client-too-slow").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes613_ByteCapEndsAtFourMebibytesAndRefusesOversize()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var channel = await OpenItemsChannelAsync(connected).ConfigureAwait(false);
        var oversize = ValueForPushPayload(SessionLimits.MessagePayload + 1);
        var refused = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (_, output) =>
                {
                    oversize.Span.CopyTo(output.GetSpan(oversize.Length));
                    output.Advance(oversize.Length);
                    return WireReason.None;
                },
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(refused == ClientPushResult.Refused, refused.ToString());
        var still = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 2),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(still == ClientPushResult.Queued, still.ToString());
        await ExpectPushAsync(channel, ItemsNotify, 2).ConfigureAwait(false);

        var exact = ValueForPushPayload(SessionLimits.MessagePayload);
        var queued = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (_, output) =>
                {
                    exact.Span.CopyTo(output.GetSpan(exact.Length));
                    output.Advance(exact.Length);
                    return WireReason.None;
                },
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(queued == ClientPushResult.Queued, queued.ToString());
        var crossing = await connected
            .Server.Server.PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 3),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(crossing == ClientPushResult.Closed, crossing.ToString());
        var frame = await channel.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        await ExpectProblemAsync(channel.Stream, 503, "client-too-slow").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes701_UnreadRecordStreamDoesNotStallRefresh()
    {
        var hub = new BoardHub();
        hub.Seed(BoardHub.PlanId, new string('x', RecordLargerThanStreamWindow), 0);
        hub.InBand = [1, 2, 3, 4];
        const int unread = 8;
        hub.SignalAfter = unread;
        hub.AppliedSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OperationWriteEntered = entered;
        // Hold the snapshot write before the transport takes it. The bytes stay on the one session
        // cap for that whole wait (OT-SES-950); a stream window that sometimes accepts the frame is not a gate.
        connected.Server.Server.BlockNextOperationWrite = blocked;
        try
        {
            var stream = await OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await entered.Task.Bound().ConfigureAwait(false);
            var message = FrameBytes.Encode(
                new SessionFrame(FrameType.Message, new byte[] { 0xc0 })
            );
            for (var i = 0; i < unread; i++)
            {
                await stream
                    .WriteAsync(message, CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
            }

            await hub.AppliedSignal.Task.Bound().ConfigureAwait(false);
            Expect.That(
                connected.Server.BufferedBytes >= RecordLargerThanStreamWindow
                    && connected.Server.BufferedBytes < SessionLimits.SessionBufferedBytes,
                $"buffered {connected.Server.BufferedBytes}"
            );
            loop.Time.Advance(TimeSpan.FromSeconds(150));
            loop.Tokens.Next = "member-renewed";
            var lifetime = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
            Expect.That(connected.Server.Server.CloseCode is null, "the control loop stayed up");
            Expect.That(
                connected.Server.BufferedBytes >= RecordLargerThanStreamWindow
                    && connected.Server.BufferedBytes < SessionLimits.SessionBufferedBytes,
                $"buffered after refresh {connected.Server.BufferedBytes}"
            );
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes240_241_ClientCloseCancelsTheOpenCall()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    BoardHub.Key,
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Entered.Task.Bound().ConfigureAwait(false);
        await connected
            .Client.Client.CloseAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await hold.Returned.Task.Bound().ConfigureAwait(false);
        await connected.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode == SessionCloseCode.Done,
            connected.Server.Server.CloseCode?.ToReason() ?? "null"
        );
    }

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

    private static async Task ExpectProblemAsync(IDuplexStream stream, int status, string title)
    {
        var frame = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(frame.Type == FrameType.Problem, $"got {frame.Type}");
        var body = Frames.ReadProblem(frame);
        Expect.That(body.Status == status && body.Title == title, body.Title);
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

    /// <summary>
    /// A MessagePack string whose <c>PUSH</c> payload is <paramref name="payloadLength"/> bytes.
    /// </summary>
    private static ReadOnlyMemory<byte> ValueForPushPayload(int payloadLength)
    {
        var empty = PushPayloadLength(Str32(0));
        var chars = payloadLength - empty;
        if (chars < 0)
        {
            throw new InvalidOperationException($"The push envelope is already {empty} bytes.");
        }

        var value = Str32(chars);
        var written = PushPayloadLength(value);
        if (written != payloadLength)
        {
            throw new InvalidOperationException(
                $"The push payload is {written}, not {payloadLength}."
            );
        }

        return value;
    }

    private static byte[] Str32(int chars)
    {
        var value = new byte[5 + chars];
        value[0] = 0xdb;
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(1), (uint)chars);
        return value;
    }

    private static int PushPayloadLength(ReadOnlySpan<byte> value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WritePush(
            SessionCodecKind.MessagePack,
            buffer,
            ItemsNotify,
            value
        );
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException($"The push did not encode: {reason}.");
        }

        return buffer.WrittenCount;
    }

    /// <summary>Waits until the call token is cancelled. Closing the session is that cancel.</summary>
    private sealed class HoldHandler : IOperationHandler
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Returned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = operation;
            Entered.TrySetResult();
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() =>
                hold.TrySetCanceled(cancellationToken)
            );
            try
            {
                await hold.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The session close cancelled the call.
            }

            Returned.TrySetResult();
        }
    }
}
