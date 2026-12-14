// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;
using Live = OpenTransport.Session.WebTransport.Tests.LongLivedLoopbackTests;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The record-hub scenarios of <c>record-hub.json</c> that refuse, end or stop a record stream (OT-SES-703 to 705),
/// <c>hubs.json::hub-state-per-session</c>, and two writers, over a real WebTransport loopback.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class RecordScenarioTests
{
    private static readonly Guid UnknownId = Guid.Parse("c3d4e5f6-a7b8-4c9d-8e0f-112233445566");

    private static readonly Problem BoardClosed = new(
        null,
        [],
        409,
        "Board is closed",
        "https://app.example/problems/board-closed"
    );

    private static readonly Problem NegativeVotes = ProblemCodes.Create(
        422,
        "validation",
        errors: [new ProblemError("Votes cannot be negative.", "/votes")]
    );

    /// <summary>Scenario <c>record-hub.json::stale-patch-conflict</c>.</summary>
    [Test]
    public async Task OtSes703_332_StalePatchConflict()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        var first = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(first).ConfigureAwait(false);
        hub.Fault = BoardClosed;
        await Live.WriteMessageAsync(first, Live.Patch(null, 1)).ConfigureAwait(false);
        ExpectSame(await ReadProblemAsync(first).ConfigureAwait(false), BoardClosed);
        await ExpectStoppedAsync(connected, released, first).ConfigureAwait(false);

        var second = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(second).ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>Scenario <c>record-hub.json::refused-patch-kept-open</c>.</summary>
    [Test]
    public async Task OtSes703_RefusedPatchKeptOpen()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(stream).ConfigureAwait(false);
        var rejected = Rejected(BoardHub.PlanId, "title too long");
        hub.InBand = rejected;
        await Live.WriteMessageAsync(stream, Live.Patch("A very long title", null))
            .ConfigureAwait(false);
        var refusal = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(refusal.Type == FrameType.Message, $"got {refusal.Type}");
        Expect.That(refusal.Payload.Span.SequenceEqual(rejected), "boardRejected");

        // The refusal was read, so the apply that used InBand has returned.
        hub.InBand = null;
        await Live.WriteMessageAsync(stream, Live.Patch("Short", null)).ConfigureAwait(false);
        await Live.ExpectBoardAsync(stream, BoardHub.PlanId, "Short", 0).ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>Scenario <c>record-hub.json::patch-validation</c>; the hub remains for a new open.</summary>
    [Test]
    public async Task OtSes703_400_PatchValidation()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(stream).ConfigureAwait(false);
        hub.Fault = NegativeVotes;
        await Live.WriteMessageAsync(stream, Live.Patch(null, -1)).ConfigureAwait(false);
        ExpectSame(await ReadProblemAsync(stream).ConfigureAwait(false), NegativeVotes);
        await ExpectStoppedAsync(connected, released, stream).ConfigureAwait(false);

        hub.Fault = null;
        var again = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(again).ConfigureAwait(false);
        ExpectOpen(connected);
    }

    /// <summary>Scenario <c>record-hub.json::deleted-by-another-writer</c>.</summary>
    [Test]
    public async Task OtSes704_DeletedByAnotherWriter()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(stream).ConfigureAwait(false);
        connected.Server.Server.PublishRecordGone(
            BoardHub.Key,
            BoardHub.PlanId,
            hub.Remove(BoardHub.PlanId)
        );
        await ExpectDeletedThenEndAsync(stream).ConfigureAwait(false);
        await released.Task.Bound().ConfigureAwait(false);
        Expect.That(connected.Server.Server.LiveCount == 0, "the record stream is released");

        // A later patch is refused: the server stopped reading the record, so the write fails or is dropped.
        try
        {
            await Live.WriteMessageAsync(stream, Live.Patch("Late", null)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The server's STOP_SENDING already reached the client.
        }

        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        Expect.That(hub.Applied == 0, $"applied {hub.Applied}");
        ExpectOpen(connected);
    }

    /// <summary>Scenario <c>record-hub.json::stop-watching</c>: a client <c>cancel</c> drops the watch (OT-SES-705).</summary>
    [Test]
    public async Task OtSes705_501_StopWatching()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(stream).ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await released.Task.Bound().ConfigureAwait(false);
        hub.Seed(BoardHub.PlanId, "Plan", 2);
        ExpectPublishNotCharged(connected);
        Expect.That(connected.Server.Server.LiveCount == 0, "the watch is dropped");
        ExpectOpen(connected);
    }

    /// <summary>
    /// A client <c>cancel</c> while a patch is being applied stops the apply at once: the hub's gate is never
    /// released, the stream is released with nothing held, and the session stays up (OT-SES-501, OT-SES-705).
    /// </summary>
    [Test]
    public async Task OtSes705_501_StopWatchingCancelsTheApplyInFlight()
    {
        var hub = SeededHub();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.ApplyGate = gate;
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        try
        {
            var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectPlanAsync(stream).ConfigureAwait(false);
            await Live.WriteMessageAsync(stream, Live.Patch(null, 1)).ConfigureAwait(false);
            await hub.ApplyEntered.Task.Bound().ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await hub.ApplyCancelled.Task.Bound().ConfigureAwait(false);
            await released.Task.Bound().ConfigureAwait(false);
            Expect.That(!gate.Task.IsCompleted, "the gate was released");
            Expect.That(connected.Server.Server.LiveCount == 0, "the record stream is released");
            await CancelLoopbackTests
                .WaitAtRestAsync(connected.Server.Server)
                .Bound()
                .ConfigureAwait(false);
            ExpectPublishNotCharged(connected);
            ExpectOpen(connected);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// Another writer deletes the record after the hub's open read it and before the open returns: the record,
    /// then the deletion case and <c>END</c> (OT-SES-700, OT-SES-704).
    /// </summary>
    [Test]
    public async Task OtSes700_704_DeletionWhileTheOpenRuns()
    {
        var hub = SeededHub();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = gate;
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        try
        {
            var stream = await Live.OpenBoardAsync(connected.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.Bound().ConfigureAwait(false);
            connected.Server.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                hub.Remove(BoardHub.PlanId)
            );
            gate.TrySetResult();
            await ExpectPlanAsync(stream).ConfigureAwait(false);
            await ExpectDeletedThenEndAsync(stream).ConfigureAwait(false);
            await released.Task.Bound().ConfigureAwait(false);
            ExpectOpen(connected);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// A refused open reveals nothing (OT-SES-700): an oversized change to that id published while the open runs
    /// does not reset the stream; the client gets the one 404 and the session holds nothing for it.
    /// </summary>
    [Test]
    public async Task OtSes700_RefusedOpenIgnoresAnOversizedChangeDuringTheOpen()
    {
        var hub = SeededHub();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = gate;
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var released = Released(connected);
        try
        {
            var stream = await Live.OpenBoardAsync(connected.Client.Client, UnknownId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.Bound().ConfigureAwait(false);
            var before = connected.Server.Server.QueuedBytes;
            connected.Server.Server.PublishRecord(
                BoardHub.Key,
                UnknownId,
                new byte[SessionLimits.MessagePayload + 1]
            );
            Expect.That(
                connected.Server.Server.QueuedBytes == before,
                $"queued {connected.Server.Server.QueuedBytes}, was {before}"
            );
            gate.TrySetResult();
            var problem = await ReadProblemAsync(stream).ConfigureAwait(false);
            Expect.That(
                problem.Status == 404 && problem.Title == "record-not-found",
                $"{problem.Status} {problem.Title}"
            );
            Expect.That(stream.PeerReset != StreamResetCode.TooLarge, "reset too-large");
            await released.Task.Bound().ConfigureAwait(false);
            ExpectOpen(connected);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// Two writers on two sessions: the second deletes the record while the first one's patch is in flight. Each
    /// stream gets the deletion case and <c>END</c> once, and the first one's apply is cancelled (OT-SES-702, 704).
    /// </summary>
    [Test]
    public async Task OtSes702_704_SecondWriterDeletesDuringTheFirstWritersPatch()
    {
        var hub = SeededHub();
        await using var loop = await Loopback.StartAsync(recordHubs: [hub]).ConfigureAwait(false);
        await using var first = await loop.OpenAsync().ConfigureAwait(false);
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        var firstReleased = Released(first);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.ApplyGate = gate;
        try
        {
            var patching = await Live.OpenBoardAsync(first.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectPlanAsync(patching).ConfigureAwait(false);
            var deleting = await Live.OpenBoardAsync(second.Client.Client, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectPlanAsync(deleting).ConfigureAwait(false);

            await Live.WriteMessageAsync(patching, Live.Patch(null, 1)).ConfigureAwait(false);
            await hub.ApplyEntered.Task.Bound().ConfigureAwait(false);
            await Live.WriteMessageAsync(deleting, Delete()).ConfigureAwait(false);
            await ExpectDeletedThenEndAsync(deleting).ConfigureAwait(false);

            // The application tells every other session that the record ceased to exist.
            first.Server.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                BoardHub.Deleted(BoardHub.PlanId)
            );
            await ExpectDeletedThenEndAsync(patching).ConfigureAwait(false);
            await hub.ApplyCancelled.Task.Bound().ConfigureAwait(false);
            await firstReleased.Task.Bound().ConfigureAwait(false);
            Expect.That(hub.Applied == 1, $"applied {hub.Applied}");
            ExpectPublishNotCharged(first);
            ExpectOpen(first);
            ExpectOpen(second);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// Scenario <c>hubs.json::hub-state-per-session</c>: a channel opened on a new session is a new channel of a new
    /// hub, and it carries the calls of that session (OT-SES-600, OT-SES-612).
    /// </summary>
    [Test]
    public async Task OtSes600_612_HubStatePerSession()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var before = await loop.OpenAsync().ConfigureAwait(false);
        await using (before.ConfigureAwait(false))
        {
            await Live.OpenItemsChannelAsync(before).ConfigureAwait(false);
            await before
                .Client.Client.CloseAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await before.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
            Expect.That(
                before.Server.Server.CloseCode == SessionCloseCode.Done,
                before.Server.Server.CloseCode?.ToReason() ?? "null"
            );
        }

        await using var after = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            !ReferenceEquals(before.Server.Server, after.Server.Server),
            "the new session has its own server"
        );
        var channel = await Live.OpenItemsChannelAsync(after).ConfigureAwait(false);
        var pushed = await after
            .Server.Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 4),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
        await Live.ExpectPushAsync(channel, "v1/items/notify", 4).ConfigureAwait(false);
        ExpectOpen(after);
    }

    private static BoardHub SeededHub()
    {
        var hub = new BoardHub();
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        return hub;
    }

    private static TaskCompletionSource Released(Connected connected)
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.RecordStreamReleased = () => released.TrySetResult();
        return released;
    }

    /// <summary>
    /// A change published after the watch ended is not charged: the session holds what it held before. The
    /// transport's own pending reads hold bytes too, so the check compares with that rest (OT-SES-950).
    /// </summary>
    private static void ExpectPublishNotCharged(Connected connected)
    {
        var before = connected.Server.Server.QueuedBytes;
        connected.Server.Server.PublishRecord(BoardHub.Key, BoardHub.PlanId, Board("Plan", 2));
        var after = connected.Server.Server.QueuedBytes;
        Expect.That(after == before, $"queued {after}, was {before}");
    }

    private static void ExpectOpen(Connected connected)
    {
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    private static Task ExpectPlanAsync(IDuplexStream stream) =>
        Live.ExpectBoardAsync(stream, BoardHub.PlanId, "Plan", 0);

    /// <summary>
    /// On WebTransport the server stops reading with <c>STOP_SENDING</c> <c>cancel</c> before it releases the
    /// stream (OT-SES-332). The client sees it only on a later write, so the release is the observation.
    /// </summary>
    // OT-SES-332: the server stops the client's sending after the PROBLEM. The client stream sees the peer's
    // STOP_SENDING as a reset with its code (OpenTransport.NET-archive#174): the watch starts with the subscription and reports a side that
    // already closed at once.
    private static async Task ExpectStoppedAsync(
        Connected connected,
        TaskCompletionSource released,
        IDuplexStream stream
    )
    {
        await released.Task.Bound().ConfigureAwait(false);
        Expect.That(connected.Server.Server.LiveCount == 0, "the record stream is released");
        var stopped = new TaskCompletionSource<StreamResetCode>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ((IResetObservable)stream).ResetObserved += code => stopped.TrySetResult(code);
        var code = await stopped.Task.Bound().ConfigureAwait(false);
        Expect.That(code == StreamResetCode.Cancel, $"STOP_SENDING {code}");
    }

    private static async Task ExpectDeletedThenEndAsync(IDuplexStream stream)
    {
        var deleted = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(deleted.Type == FrameType.Message, $"got {deleted.Type}");
        Expect.That(
            deleted.Payload.Span.SequenceEqual(BoardHub.Deleted(BoardHub.PlanId)),
            "boardDeleted"
        );
        var end = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"got {end.Type}");
    }

    private static async Task<Problem> ReadProblemAsync(IDuplexStream stream)
    {
        var frame = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(frame.Type == FrameType.Problem, $"got {frame.Type}");
        return Frames.ReadProblem(frame);
    }

    private static void ExpectSame(Problem actual, Problem expected)
    {
        Expect.That(actual.Status == expected.Status, $"status {actual.Status}");
        Expect.That(actual.Title == expected.Title, $"title {actual.Title}");
        Expect.That(actual.Type == expected.Type, $"type {actual.Type}");
        Expect.That(actual.Detail == expected.Detail, $"detail {actual.Detail}");
        Expect.That(actual.Errors.Count == expected.Errors.Count, $"errors {actual.Errors.Count}");
        for (var i = 0; i < expected.Errors.Count; i++)
        {
            Expect.That(
                actual.Errors[i].Message == expected.Errors[i].Message
                    && actual.Errors[i].Path == expected.Errors[i].Path,
                $"error {i}: {actual.Errors[i].Path}"
            );
        }
    }

    private static byte[] Board(string title, int votes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(
            SessionCodecKind.MessagePack,
            buffer,
            BoardHub.PlanId,
            title,
            votes
        );
        Expect.That(reason == WireReason.None, reason.ToString());
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Delete()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var reason = writer.WriteUnionBegin(ProtocolShapes.BoardInput, 0, ProtocolShapes.Empty);
        Expect.That(reason == WireReason.None, reason.ToString());
        writer.EndContainer();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Rejected(Guid id, string reason)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var result = writer.WriteUnionBegin(
            ProtocolShapes.BoardOutput,
            2,
            new ObjectShape("id", "reason")
        );
        Expect.That(result == WireReason.None, result.ToString());
        writer.WriteUuid(id);
        result = writer.WriteString(reason);
        Expect.That(result == WireReason.None, result.ToString());
        writer.EndContainer();
        return buffer.WrittenSpan.ToArray();
    }
}
