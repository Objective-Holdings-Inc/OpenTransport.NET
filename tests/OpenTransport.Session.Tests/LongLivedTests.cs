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
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class LongLivedTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private const int UnreadRecordMessages = 40;

    [Test]
    public async Task OtSes700_701_704_OpenUpdateDelete()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);

        await WriteMessageAsync(stream, Patch("Plan B", null)).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan B", 0).ConfigureAwait(false);

        hub.Seed(BoardHub.PlanId, "Plan B", 3);
        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            Board(BoardHub.PlanId, "Plan B", 3)
        );
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan B", 3).ConfigureAwait(false);

        await WriteMessageAsync(stream, Delete()).ConfigureAwait(false);
        var deleted = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(deleted is { Type: FrameType.Message }, $"got {deleted?.Type}");
        Expect.That(deleted!.Payload.Span.SequenceEqual(Deleted(BoardHub.PlanId)), "deleted");
        var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes700_706_OpenCreateAssignsTheServerId()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.CreatedId, "", 0).ConfigureAwait(false);
        await WriteMessageAsync(stream, Patch("New", null)).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.CreatedId, "New", 0).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes700_UnknownIdIsRecordNotFound()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.UnknownId).ConfigureAwait(false);
        await ExpectProblemAsync(harness, stream, 404, "record-not-found").ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes312_700_OutsiderOpenIsForbidden()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync("outsider").ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await ExpectProblemAsync(harness, stream, 403, "forbidden").ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes705_ClientEndKeepsTheServerDirection()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        hub.Seed(BoardHub.PlanId, "Plan", 2);
        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            Board(BoardHub.PlanId, "Plan", 2)
        );
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_702_RecordStreamSurvivesRefreshPastTheOldExpiry()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        Expect.That(
            harness.ReadRefreshed(refreshed!).ExpiresInMicroseconds == 300_000_000,
            "lifetime"
        );
        // REFRESHED is written before the re-judge of the live record stream. The re-judge runs its
        // record read check under a deadline on this clock, so it finishes before the clock moves on.
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(200_000));
        Expect.That(harness.Duplex.Server.CloseCode is null, "the renewed session stayed up");
        await WriteMessageAsync(stream, Patch(null, 1)).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 1).ConfigureAwait(false);
        Expect.That(hub.LastPrincipal?.Subject == "s1", hub.LastPrincipal?.Subject ?? "null");
        Expect.That(
            Enumerable.Contains(hub.LastPrincipal!.Roles, "member"),
            "the new principal authorizes the patch"
        );
    }

    [Test]
    public async Task OtSes253_312_DemoteEndsTheRecordAndKeepsTheClientChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var alerts = await OpenReadyChannelAsync(harness, "v1/alerts/client").ConfigureAwait(false);
        var items = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await ExpectProblemAsync(harness, alerts, 403, "forbidden").ConfigureAwait(false);
        var pushed = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 3),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
        await ExpectPushAsync(harness, items, "v1/items/notify", 3).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>refresh.json::refresh-demotes-keeps-null-roles-stream</c> (OT-SES-253, OT-SES-316).</summary>
    [Test]
    public async Task OtSes253_316_DemoteEndsMemberChannelAndKeepsNullRolesStream()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/public/feed"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        var items = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var feed = await harness.OpenOperationAsync("v1/public/feed").ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var feedRead = harness.ReadStreamAsync(feed);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        await ExpectProblemAsync(harness, items, 403, "forbidden").ConfigureAwait(false);
        Expect.That(!feedRead.IsCompleted, "the null-roles server-stream was ended on refresh");
        harness.Handler.Holds["v1/public/feed"].TrySetResult();
        var end = await feedRead.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    /// <summary>
    /// Scenario <c>refresh.json::refresh-demotes-keeps-inherited-null-roles-stream</c>: a server stream that inherits
    /// <c>roles: null</c> from its hub survives demotion.
    /// </summary>
    [Test]
    public async Task OtSes253_316_DemoteEndsMemberChannelAndKeepsInheritedNullRolesStream()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/lounge/feed"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        var items = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var feed = await harness.OpenOperationAsync("v1/lounge/feed").ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var feedRead = harness.ReadStreamAsync(feed);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        await ExpectProblemAsync(harness, items, 403, "forbidden").ConfigureAwait(false);
        Expect.That(
            !feedRead.IsCompleted,
            "the inherited null-roles server-stream was ended on refresh"
        );
        harness.Handler.Holds["v1/lounge/feed"].TrySetResult();
        var end = await feedRead.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes253_RecordReadCheckOnRefreshEndsForbidden()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        hub.DenyRead = true;
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await ExpectProblemAsync(harness, stream, 403, "forbidden").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_PublishAfterTheRecordEndsDoesNotCharge()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0).ConfigureAwait(false);
        var allowOffer = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => allowOffer.TrySetResult();
        harness.Server.AfterRecordPublishScan = () =>
        {
            scanned.TrySetResult();
            allowOffer.Task.GetAwaiter().GetResult();
        };
        var publishing = Task.Run(() =>
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                Board(BoardHub.PlanId, "After", 1)
            )
        );
        try
        {
            await scanned.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                harness.Server.QueuedBytes == 0,
                $"before end {harness.Server.QueuedBytes}"
            );
            await WriteMessageAsync(stream, Delete()).ConfigureAwait(false);
            var deleted = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(deleted is { Type: FrameType.Message }, $"got {deleted?.Type}");
            var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
            await publishing.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"after end {harness.Server.QueuedBytes}");
        }
        finally
        {
            allowOffer.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes253_DemoteDuringRecordOpenEndsForbidden()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        hub.OpenEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
        try
        {
            await hub.OpenEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            var problem = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        }
        finally
        {
            hub.OpenGate.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes701_InBandStaysBehindAnUnsentSnapshot()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        hub.SignalAfter = 1;
        hub.AppliedSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        harness.BlockOperationWrite = blocked;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
            await harness.OperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await WriteMessageAsync(stream, Patch("Next", null)).ConfigureAwait(false);
            await hub.AppliedSignal.Task.WaitAsync(Wait).ConfigureAwait(false);
            hub.InBand = [1, 2, 3, 4];
            hub.AppliedSignal = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            hub.SignalAfter = 2;
            await WriteMessageAsync(stream, Patch("Later", null)).ConfigureAwait(false);
            await hub.AppliedSignal.Task.WaitAsync(Wait).ConfigureAwait(false);
            blocked.TrySetResult();
            await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
                .ConfigureAwait(false);
            await ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Next", 0)
                .ConfigureAwait(false);
            var refusal = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(refusal is { Type: FrameType.Message }, $"got {refusal?.Type}");
            Expect.That(refusal!.Payload.Span.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "in-band");
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes253_DemotedUnaryFinishesOnTheStartPrincipal()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/echo"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/echo").ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var payload = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(harness.Duplex.Client.Codec, payload, 1) == WireReason.None,
            "tick"
        );
        await WriteMessageAsync(stream, payload.WrittenSpan.ToArray()).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        harness.Handler.Holds["v1/echo"].TrySetResult();
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(message!.Payload.Span.SequenceEqual(payload.WrittenSpan), "echo");
        var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        var again = await harness.OpenOperationAsync("v1/echo").ConfigureAwait(false);
        await ExpectProblemAsync(harness, again, 403, "forbidden").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes701_UnreadRecordStreamDoesNotStallRefresh()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        hub.InBand = [1, 2, 3, 4];
        hub.SignalAfter = UnreadRecordMessages;
        hub.AppliedSignal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = blocked;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await OpenBoardAsync(harness, BoardHub.PlanId).ConfigureAwait(false);
            await harness.OperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            var message = FrameBytes.Encode(
                new SessionFrame(FrameType.Message, new byte[] { 0xc0 })
            );
            for (var i = 0; i < UnreadRecordMessages; i++)
            {
                await stream.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
            }

            await hub.AppliedSignal.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                harness.Server.QueuedBytes > 0
                    && harness.Server.QueuedBytes < SessionLimits.SessionBufferedBytes,
                $"queued {harness.Server.QueuedBytes}"
            );
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            Expect.That(harness.Duplex.Server.CloseCode is null, "the control loop stayed up");
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes610_611_ClientChannelPush()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/items/notify", 1).ConfigureAwait(false);
        await PushTickAsync(harness, "v1/items/notify", 2).ConfigureAwait(false);
        await ExpectPushAsync(harness, stream, "v1/items/notify", 1).ConfigureAwait(false);
        await ExpectPushAsync(harness, stream, "v1/items/notify", 2).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>hubs.json::client-channel-push-before-ready</c> (OT-SES-613).</summary>
    [Test]
    public async Task OtSes613_ClientChannelPushBeforeReadyIsNeverQueuedNorSent()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var early = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(early == ClientPushResult.Closed, early.ToString());
        var stream = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/items/notify", 2).ConfigureAwait(false);

        // The first call on the channel is the one sent after the END: the earlier call was never queued.
        await ExpectPushAsync(harness, stream, "v1/items/notify", 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes313_612_SecondClientChannelIsAlreadyOpen()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var second = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(second).ConfigureAwait(false);
        await ExpectProblemAsync(harness, second, 409, "client-already-open").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes612_CancelThenReopenCarriesOnlyLaterCalls()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.ChannelEnded = ended;
        var first = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        await first
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await ended.Task.WaitAsync(Wait).ConfigureAwait(false);
        var second = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/items/notify", 5).ConfigureAwait(false);
        await ExpectPushAsync(harness, second, "v1/items/notify", 5).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes312_ClientChannelWithoutTheRoleIsForbidden()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await ExpectProblemAsync(harness, stream, 403, "forbidden").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes312_611_ClientChannelWithTheRoleCarriesPushes()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("admin").ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness, "v1/alerts/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/alerts/alert", 9).ConfigureAwait(false);
        await ExpectPushAsync(harness, stream, "v1/alerts/alert", 9).ConfigureAwait(false);
    }

    /// <summary>Scenarios <c>hubs.json::client-channel-empty-roles-forbidden</c> and <c>client-channel-empty-roles-unauthenticated</c>.</summary>
    [Test]
    public async Task OtSes312_316_612_ClientChannelEmptyRolesIs401Then403()
    {
        await using (var authed = SessionHarness.StartReady())
        {
            await authed.HandshakeAsync("admin").ConfigureAwait(false);
            var stream = await authed.OpenOperationAsync("v1/public/client").ConfigureAwait(false);
            await ExpectProblemAsync(authed, stream, 403, "forbidden").ConfigureAwait(false);
        }

        await using var anon = SessionHarness.StartReady(allowAnonymous: true);
        await anon.HandshakeAsync(null).ConfigureAwait(false);
        var denied = await anon.OpenOperationAsync("v1/public/client").ConfigureAwait(false);
        await ExpectProblemAsync(anon, denied, 401, "unauthenticated").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_312_PromotedRolesOpenTheClientChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var refused = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(refused).ConfigureAwait(false);
        await ExpectProblemAsync(harness, refused, 403, "forbidden").ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromMilliseconds(60_000));
        await harness.WriteRefreshAsync("member-promoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var stream = await OpenReadyChannelAsync(harness, "v1/alerts/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/alerts/alert", 1).ConfigureAwait(false);
        await ExpectPushAsync(harness, stream, "v1/alerts/alert", 1).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes310_HubWithoutAPushHasNoClientChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/boards/client").ConfigureAwait(false);
        await ExpectProblemAsync(harness, stream, 404, "unknown-operation").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes320_ClientChannelMessageResetsFrameError()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, ReadOnlyMemory<byte>.Empty)),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.FrameError).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes613_CallCapEndsTheChannelAfterTheQueuedCalls()
    {
        await using var harness = SessionHarness.StartReady();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.ChannelEnded = ended;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = blocked;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var first = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(first == ClientPushResult.Queued, first.ToString());
        await harness.OperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        for (var i = 1; i < SessionLimits.ClientChannelQueueCalls; i++)
        {
            var queued = await harness
                .Server.PushAsync(
                    "v1/items/notify",
                    (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            Expect.That(queued == ClientPushResult.Queued, $"{i} {queued}");
        }

        var crossed = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(crossed == ClientPushResult.Closed, crossed.ToString());
        blocked.TrySetResult();
        for (var i = 0; i < SessionLimits.ClientChannelQueueCalls; i++)
        {
            await ExpectPushAsync(harness, stream, "v1/items/notify", 1).ConfigureAwait(false);
        }

        await ExpectProblemAsync(harness, stream, 503, "client-too-slow").ConfigureAwait(false);
        // The channel is open until the server has finished it, after the client read the PROBLEM; an OPEN before
        // that is 409 client-already-open (OT-SES-612: the client opens it again once it has fully ended).
        await ended.Task.WaitAsync(Wait).ConfigureAwait(false);
        var again = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        await PushTickAsync(harness, "v1/items/notify", 2).ConfigureAwait(false);
        await ExpectPushAsync(harness, again, "v1/items/notify", 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes613_PayloadCapEndsTheChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var value = PushValueOfPayload(SessionLimits.MessagePayload);
        var queued = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (_, output) =>
                {
                    value.CopyTo(output.GetSpan(value.Length));
                    output.Advance(value.Length);
                    return WireReason.None;
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(queued == ClientPushResult.Queued, queued.ToString());
        var crossed = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(crossed == ClientPushResult.Closed, crossed.ToString());
        var frame = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        Expect.That(
            frame!.Payload.Length == SessionLimits.MessagePayload,
            $"{frame.Payload.Length}"
        );
        await ExpectProblemAsync(harness, stream, 503, "client-too-slow").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes613_OversizeAndDepthAreRefusedWithoutEndingTheChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness, "v1/items/client").ConfigureAwait(false);
        var oversize = PushValueOfPayload(SessionLimits.MessagePayload + 1);
        var refused = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (_, output) =>
                {
                    oversize.CopyTo(output.GetSpan(oversize.Length));
                    output.Advance(oversize.Length);
                    return WireReason.None;
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(refused == ClientPushResult.Refused, refused.ToString());
        var deep = await harness
            .Server.PushAsync("v1/items/notify", (_, _) => WireReason.Depth, CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(deep == ClientPushResult.Refused, deep.ToString());
        await PushTickAsync(harness, "v1/items/notify", 4).ConfigureAwait(false);
        await ExpectPushAsync(harness, stream, "v1/items/notify", 4).ConfigureAwait(false);
        harness.Server.EndClientChannel("v1/items");
        var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes611_PushOfAnotherOperationResetsFrameError()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var client = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await using var accepted = pair
            .Server.AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator();
        Expect.That(await accepted.MoveNextAsync().ConfigureAwait(false), "the server accepted");
        var server = accepted.Current;
        var value = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(pair.Client.Codec, value, 1) == WireReason.None,
            "tick"
        );
        await server
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Push,
                    pair.Client.Codec,
                    (codec, output) =>
                        ProtocolCodec.WritePush(
                            codec,
                            output,
                            "v1/items/get/{id}",
                            value.WrittenSpan
                        )
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var channel = new SessionClientChannel(
            client,
            pair.Client.Codec,
            pair.Client.Transport,
            new HashSet<string>(StringComparer.Ordinal) { "v1/items/notify" }
        );
        var frame = await channel.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(frame is null, "the client refused the push");
        Expect.That(server.PeerReset == StreamResetCode.FrameError, "frame-error");
    }

    [Test]
    public async Task OtSes240_241_ClientCloseCancelsTheCall()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/items/watch/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            harness.Duplex.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = harness.Time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string>("member")
        );
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        var stream = await client
            .OpenCallAsync(
                new Open(
                    "v1/items/watch/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, ReadOnlyMemory<byte>.Empty)),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await client.CloseAsync().ConfigureAwait(false);
        await harness.Handler.HandleReturned.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Duplex.Server.CloseCode == SessionCloseCode.Done,
            harness.Duplex.Server.CloseCode?.ToReason() ?? "null"
        );
    }

    internal static async Task<IDuplexStream> OpenBoardAsync(SessionHarness harness, Guid id) =>
        await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", new SlotValue.UuidValue(id)))
            .ConfigureAwait(false);

    private static async Task<IDuplexStream> OpenReadyChannelAsync(
        SessionHarness harness,
        string key
    )
    {
        var ready = harness
            .Server.WhenClientChannelReadyAsync(key[..^"/client".Length], CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync(key).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel is not ready");
        return stream;
    }

    internal static Task WriteMessageAsync(IDuplexStream stream, byte[] payload) =>
        stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                CancellationToken.None
            )
            .AsTask();

    internal static async Task ExpectBoardAsync(
        SessionHarness harness,
        IDuplexStream stream,
        Guid id,
        string title,
        int votes
    )
    {
        var frame = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Message }, $"got {frame?.Type}");
        Expect.That(
            frame!.Payload.Span.SequenceEqual(Board(id, title, votes)),
            $"expected {title}/{votes}, got {Convert.ToHexString(frame.Payload.Span)}"
        );
    }

    private static async Task ExpectProblemAsync(
        SessionHarness harness,
        IDuplexStream stream,
        int status,
        string title
    )
    {
        var frame = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        var body = harness.ReadProblem(frame!);
        Expect.That(body.Status == status && body.Title == title, body.Title);
    }

    private static async Task ExpectPushAsync(
        SessionHarness harness,
        IDuplexStream stream,
        string operation,
        long count
    )
    {
        var frame = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        var reason = ProtocolCodec.ReadPush(
            harness.Duplex.Client.Codec,
            frame!.Payload.Span,
            out var push
        );
        Expect.That(reason == WireReason.None && push is not null, reason.ToString());
        Expect.That(push!.Operation == operation, push.Operation);
        var expected = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(harness.Duplex.Client.Codec, expected, count)
                == WireReason.None,
            "tick"
        );
        Expect.That(push.ValuePayload.Span.SequenceEqual(expected.WrittenSpan), "value");
    }

    private static async Task PushTickAsync(SessionHarness harness, string operation, long count)
    {
        var result = await harness
            .Server.PushAsync(
                operation,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, count),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(result == ClientPushResult.Queued, result.ToString());
    }

    internal static byte[] Board(Guid id, string title, int votes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(
            SessionCodecKind.MessagePack,
            buffer,
            id,
            title,
            votes
        );
        Expect.That(reason == WireReason.None, reason.ToString());
        return buffer.WrittenSpan.ToArray();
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

    internal static byte[] Delete()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = writer.WriteUnionBegin(ProtocolShapes.BoardInput, 0, ProtocolShapes.Empty);
        Expect.That(reason == WireReason.None, reason.ToString());
        writer.EndContainer();
        return buffer.WrittenSpan.ToArray();
    }

    internal static byte[] Deleted(Guid id)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = writer.WriteUnionBegin(ProtocolShapes.BoardOutput, 1, new ObjectShape("id"));
        Expect.That(reason == WireReason.None, reason.ToString());
        writer.WriteUuid(id);
        writer.EndContainer();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] PushValueOfPayload(int payloadLength)
    {
        const int sampleLength = 65_536;
        var sample = StringValue(sampleLength);
        var samplePayload = MeasurePush(sample);
        var length = sampleLength + (payloadLength - samplePayload);
        var value = StringValue(length);
        var measured = MeasurePush(value);
        Expect.That(measured == payloadLength, $"push payload {measured}");
        return value;
    }

    private static int MeasurePush(byte[] value)
    {
        var output = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WritePush(
            SessionCodecKind.MessagePack,
            output,
            "v1/items/notify",
            value
        );
        Expect.That(reason == WireReason.None, reason.ToString());
        return output.WrittenCount;
    }

    private static byte[] StringValue(int length)
    {
        var payload = new byte[5 + length];
        payload[0] = 0xdb;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1), (uint)length);
        return payload;
    }
}
