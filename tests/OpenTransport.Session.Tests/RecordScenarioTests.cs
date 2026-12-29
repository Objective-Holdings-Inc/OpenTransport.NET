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
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The record-hub scenarios of <c>record-hub.json</c> that refuse, end or stop a record stream (OT-SES-703 to 705),
/// step by step, and the races of a deletion and a stop against a change in flight.
/// </summary>
internal sealed class RecordScenarioTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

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

    /// <summary>Scenario <c>record-hub.json::stale-patch-conflict</c>: 409 ends the stream, a new open resynchronises.</summary>
    [Test]
    public async Task OtSes703_332_StalePatchConflict()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var first = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, first).ConfigureAwait(false);
        hub.Fault = BoardClosed;
        await LongLivedTests
            .WriteMessageAsync(first, LongLivedTests.Patch(null, 1))
            .ConfigureAwait(false);
        var problem = await ReadProblemAsync(harness, first).ConfigureAwait(false);
        ExpectSame(problem, BoardClosed);
        await ExpectStoppedAsync(released, first).ConfigureAwait(false);

        var second = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, second).ConfigureAwait(false);
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>
    /// OT-SES-353, OT-SES-354: a patch is charged from its bytes before the hub decodes it; one whose charge passes the budget
    /// closes the session <c>overloaded</c> and the hub never sees it.
    /// </summary>
    [Test]
    public async Task OtSes353_APatchWhoseChargePassesTheBudgetClosesOverloadedBeforeTheHubSeesIt()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);

        // An array of 70 ones: 73 bytes and 71 values, 73 + 71 x 64 = 4,617 bytes against a budget of 4,096.
        var patch = new List<byte> { 0xdc, 0x00, 0x46 };
        patch.AddRange(Enumerable.Repeat((byte)1, 70));
        await LongLivedTests.WriteMessageAsync(stream, patch.ToArray()).ConfigureAwait(false);

        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        Expect.That(hub.Applied == 0, $"the hub applied {hub.Applied}");
    }

    /// <summary>
    /// A patch that fits is released once the hub has answered: patches of about 770 bytes of charge, one after the other,
    /// stay under a budget of 2,000 only if each is released (a leak of three would pass it).
    /// </summary>
    [Test]
    public async Task OtSes353_APatchThatFitsIsReleasedOnceTheHubHasAnswered()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            sessionBufferBytes: 2000
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);

        var title = new string('t', 500);
        for (var i = 0; i < 4; i++)
        {
            await LongLivedTests
                .WriteMessageAsync(stream, LongLivedTests.Patch(title, i))
                .ConfigureAwait(false);
            await LongLivedTests
                .ExpectBoardAsync(harness, stream, BoardHub.PlanId, title, i)
                .ConfigureAwait(false);
        }

        Expect.That(
            harness.Duplex.Server.CloseCode is null,
            $"closed {harness.Duplex.Server.CloseCode}"
        );
        Expect.That(hub.Applied == 4, $"the hub applied {hub.Applied}");
    }

    /// <summary>Scenario <c>record-hub.json::refused-patch-kept-open</c>: an in-band refusal keeps the stream.</summary>
    [Test]
    public async Task OtSes703_RefusedPatchKeptOpen()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        var rejected = Rejected(BoardHub.PlanId, "title too long");
        hub.InBand = rejected;
        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("A very long title", null))
            .ConfigureAwait(false);
        var refusal = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refusal is { Type: FrameType.Message }, $"got {refusal?.Type}");
        Expect.That(refusal!.Payload.Span.SequenceEqual(rejected), "boardRejected");

        // The refusal was read, so the apply that used InBand has returned.
        hub.InBand = null;
        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("Short", null))
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Short", 0)
            .ConfigureAwait(false);
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>Scenario <c>record-hub.json::patch-validation</c>: 422 with the member path ends the stream only.</summary>
    [Test]
    public async Task OtSes703_400_PatchValidation()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        hub.Fault = NegativeVotes;
        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch(null, -1))
            .ConfigureAwait(false);
        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        ExpectSame(problem, NegativeVotes);
        await ExpectStoppedAsync(released, stream).ConfigureAwait(false);

        // The hub remains: the same session opens the record again.
        hub.Fault = null;
        var again = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, again).ConfigureAwait(false);
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    private static TaskCompletionSource Gate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Scenario <c>record-hub.json::open-race-change-during-the-open</c>: the first message is the record as the hub read
    /// it for this <c>OPEN</c>, the change published while the hub was still opening follows it, in order, and neither is
    /// lost (OT-SES-700, OT-SES-701).
    /// </summary>
    [Test]
    public async Task OtSes700_AChangePublishedDuringTheOpenFollowsTheRecordTheHubRead()
    {
        var hub = SeededHub();
        hub.OpenRead = Gate();
        hub.OpenReadGate = Gate();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            LongLivedTests.Board(BoardHub.PlanId, "Plan", 1)
        );
        hub.OpenReadGate.SetResult();

        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 1)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>
    /// Scenario <c>record-hub.json::open-race-delete-during-the-open</c>: the record is deleted by another writer after the
    /// hub read it: the first message is the record as read, then the deletion case and <c>END</c> (OT-SES-700,
    /// OT-SES-704).
    /// </summary>
    [Test]
    public async Task OtSes700_ADeletionPublishedDuringTheOpenFollowsTheRecordTheHubRead()
    {
        var hub = SeededHub();
        hub.OpenRead = Gate();
        hub.OpenReadGate = Gate();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Server.PublishRecordGone(
            BoardHub.Key,
            BoardHub.PlanId,
            hub.Remove(BoardHub.PlanId)
        );
        hub.OpenReadGate.SetResult();

        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>
    /// Scenario <c>record-hub.json::open-race-refused-open-reveals-nothing</c>: an open the hub refuses ends with its
    /// <c>PROBLEM</c> and nothing before it, though the record was created while the hub was refusing: a refusal reveals
    /// nothing about the record (OT-SES-700).
    /// </summary>
    [Test]
    public async Task OtSes700_ARefusedOpenCarriesNothingThatWasPublishedDuringIt()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenRefusing = Gate(),
            OpenRefusalGate = Gate(),
        };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await hub.OpenRefusing.Task.WaitAsync(Wait).ConfigureAwait(false);

        hub.Seed(BoardHub.PlanId, "Plan", 0);
        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            LongLivedTests.Board(BoardHub.PlanId, "Plan", 0)
        );
        hub.OpenRefusalGate.SetResult();

        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        Expect.That(
            problem is { Status: 404, Title: "record-not-found" },
            $"{problem.Status} {problem.Title}"
        );
        var after = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(after is null, $"a frame followed the PROBLEM: {after?.Type}");
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>
    /// A fault whose type OT-SES-412 reserves for the problems a client builds itself, with a status a record fault may have,
    /// is answered with 500 <c>internal-error</c>, as any handler's problem of such a type is (OT-SES-410).
    /// </summary>
    [Test]
    public async Task OtSes412_ARecordFaultOfAReservedTypeIsAnsweredWithInternalError()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        hub.Fault = new Problem(
            null,
            [],
            422,
            "connection-lost",
            "https://opentransport.dev/problems/connection-lost"
        );
        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch(null, -1))
            .ConfigureAwait(false);
        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        Expect.That(
            problem is { Status: 500, Title: "internal-error", Detail: null },
            $"{problem.Status} {problem.Title}"
        );
        await ExpectStoppedAsync(released, stream).ConfigureAwait(false);
    }

    /// <summary>
    /// Scenario <c>record-hub.json::deleted-by-another-writer</c>: the deletion case, <c>END</c>, and the server stops
    /// reading, so a later patch is not applied (OT-SES-704, OT-SES-332).
    /// </summary>
    [Test]
    public async Task OtSes704_DeletedByAnotherWriter()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        harness.Server.PublishRecordGone(
            BoardHub.Key,
            BoardHub.PlanId,
            hub.Remove(BoardHub.PlanId)
        );
        await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
        await ExpectStoppedAsync(released, stream).ConfigureAwait(false);
        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("Late", null))
            .ConfigureAwait(false);
        Expect.That(hub.Applied == 0, $"applied {hub.Applied}");
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>
    /// A deletion whose response union declares no case for it ends the stream with <c>END</c> alone (OT-SES-704
    /// "if it declares one", OpenTransport.NET-archive#174): an empty payload, which no encoded value is.
    /// </summary>
    [Test]
    public async Task OtSes704_ADeletionWithNoUnionCaseEndsWithEndAlone()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        _ = hub.Remove(BoardHub.PlanId);
        harness.Server.PublishRecordGone(BoardHub.Key, BoardHub.PlanId, ReadOnlyMemory<byte>.Empty);
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    /// <summary>
    /// Scenario <c>record-hub.json::stop-watching</c>: a client <c>cancel</c> drops the watch, and a later change is
    /// neither sent nor charged (OT-SES-705, OT-SES-501).
    /// </summary>
    [Test]
    public async Task OtSes705_501_StopWatching()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await released.Task.WaitAsync(Wait).ConfigureAwait(false);
        hub.Seed(BoardHub.PlanId, "Plan", 2);
        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            LongLivedTests.Board(BoardHub.PlanId, "Plan", 2)
        );
        Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        Expect.That(harness.Server.LiveCount == 0, $"live {harness.Server.LiveCount}");
        Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
    }

    /// <summary>The <c>expect-cancelled</c> step of <c>stop-watching</c>: a client cancel stops the apply in flight.</summary>
    [Test]
    public async Task OtSes705_501_StopWatchingCancelsTheApplyInFlight()
    {
        var hub = SeededHub();
        hub.ApplyEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.ApplyGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await LongLivedTests
                .WriteMessageAsync(stream, LongLivedTests.Patch(null, 1))
                .ConfigureAwait(false);
            await hub.ApplyEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
            await hub.ApplyCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
            Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
        }
        finally
        {
            hub.ApplyGate.TrySetResult();
        }
    }

    /// <summary>A change whose publish found the stream before the client's cancel is not charged after it.</summary>
    [Test]
    public async Task OtSes705_950_StopWatchingRacingAChange()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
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
                LongLivedTests.Board(BoardHub.PlanId, "After", 1)
            )
        );
        try
        {
            await scanned.Task.WaitAsync(Wait).ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
            await publishing.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
            Expect.That(harness.Server.LiveCount == 0, $"live {harness.Server.LiveCount}");
        }
        finally
        {
            allowOffer.TrySetResult();
        }
    }

    /// <summary>
    /// A patch in flight when another writer deletes the record: the deletion ends the stream once, and the
    /// apply in flight is cancelled with it (OT-SES-704, OT-SES-330).
    /// </summary>
    [Test]
    public async Task OtSes704_PatchRacingADeletion()
    {
        var hub = SeededHub();
        hub.ApplyEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.ApplyGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await LongLivedTests
                .WriteMessageAsync(stream, LongLivedTests.Patch(null, 1))
                .ConfigureAwait(false);
            await hub.ApplyEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                hub.Remove(BoardHub.PlanId)
            );
            await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
            await hub.ApplyCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        }
        finally
        {
            hub.ApplyGate.TrySetResult();
        }
    }

    /// <summary>
    /// A change published after the deletion is queued is neither charged nor sent: the deletion and <c>END</c> are
    /// the last frames (OT-SES-704, OT-SES-330, OT-SES-950).
    /// </summary>
    [Test]
    public async Task OtSes704_950_ChangeAfterTheDeletionIsNotCharged()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = blocked;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await harness.OperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                hub.Remove(BoardHub.PlanId)
            );
            var queued = harness.Server.QueuedBytes;
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                LongLivedTests.Board(BoardHub.PlanId, "After", 1)
            );
            Expect.That(
                harness.Server.QueuedBytes == queued,
                $"queued {harness.Server.QueuedBytes}, was {queued}"
            );
            blocked.TrySetResult();
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    /// <summary>
    /// A change above the message limit after the deletion is queued does not replace the deletion with a
    /// <c>too-large</c> reset: the stream keeps its one ending (OT-SES-704, OT-SES-330).
    /// </summary>
    [Test]
    public async Task OtSes704_330_OversizeChangeAfterTheDeletionKeepsTheDeletion()
    {
        var hub = SeededHub();
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = blocked;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await harness.OperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                hub.Remove(BoardHub.PlanId)
            );
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                new byte[SessionLimits.MessagePayload + 1]
            );
            blocked.TrySetResult();
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
            Expect.That(stream.PeerReset != StreamResetCode.TooLarge, "reset too-large");
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    /// <summary>
    /// Another writer deletes the record after the hub's open read it and before the open returns. The stream
    /// gets the record first (OT-SES-700), then the deletion case and <c>END</c> (OT-SES-704).
    /// </summary>
    [Test]
    public async Task OtSes700_704_DeletionWhileTheOpenRuns()
    {
        var hub = SeededHub();
        hub.OpenRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecordGone(
                BoardHub.Key,
                BoardHub.PlanId,
                hub.Remove(BoardHub.PlanId)
            );
            hub.OpenReadGate.TrySetResult();
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await ExpectDeletedThenEndAsync(harness, stream).ConfigureAwait(false);
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        }
        finally
        {
            hub.OpenReadGate.TrySetResult();
        }
    }

    /// <summary>
    /// Another writer changes the record after the hub's open read it and before the open returns. The stream
    /// gets the record it opened, then the change (OT-SES-700, OT-SES-701).
    /// </summary>
    [Test]
    public async Task OtSes700_701_ChangeWhileTheOpenRuns()
    {
        var hub = SeededHub();
        hub.OpenRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);
            hub.Seed(BoardHub.PlanId, "Plan", 5);
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                LongLivedTests.Board(BoardHub.PlanId, "Plan", 5)
            );
            hub.OpenReadGate.TrySetResult();
            await ExpectPlanAsync(harness, stream).ConfigureAwait(false);
            await LongLivedTests
                .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 5)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        finally
        {
            hub.OpenReadGate.TrySetResult();
        }
    }

    /// <summary>
    /// OpenTransport.NET-archive#175: a hub that opens another record than the one asked for broke its contract: the open ends with 500
    /// <c>internal-error</c> (OT-SES-410), and a change published for the asked id while the open ran is dropped.
    /// </summary>
    [Test]
    public async Task OtSes410_AHubThatOpensAnotherRecordIsAnInternalError()
    {
        var hub = SeededHub();
        hub.OpenAs = BoardHub.CreatedId;
        hub.OpenRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                LongLivedTests.Board(BoardHub.PlanId, "Plan", 5)
            );
            hub.OpenReadGate.TrySetResult();
            var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
            var problem = harness.ReadProblem(first!);
            Expect.That(
                problem.Status == 500 && problem.Title == "internal-error",
                $"{problem.Status} {problem.Title}"
            );
            var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(next is null, $"a frame followed the problem: {next?.Type}");
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        }
        finally
        {
            hub.OpenReadGate.TrySetResult();
        }
    }

    /// <summary>
    /// A refused open reveals nothing (OT-SES-700): an oversized change to that id published while the open runs
    /// neither resets the stream nor charges the session; the client gets the one 404.
    /// </summary>
    [Test]
    public async Task OtSes700_RefusedOpenIgnoresAnOversizedChangeDuringTheOpen()
    {
        var hub = SeededHub();
        hub.OpenEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.UnknownId)
                .ConfigureAwait(false);
            await hub.OpenEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.UnknownId,
                new byte[SessionLimits.MessagePayload + 1]
            );
            hub.OpenGate.TrySetResult();
            await ExpectRecordNotFoundAsync(harness, stream).ConfigureAwait(false);
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
            Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
        }
        finally
        {
            hub.OpenGate.TrySetResult();
        }
    }

    /// <summary>
    /// A refused open reveals nothing (OT-SES-700): a change to that id that does not fit the session budget,
    /// published while the open runs, does not close the session <c>overloaded</c>; the client gets the one 404.
    /// </summary>
    [Test]
    public async Task OtSes700_950_RefusedOpenDoesNotChargeAChangeDuringTheOpen()
    {
        // The room holds the OPEN, charged from its bytes before it is decoded (OT-SES-353: about 300 bytes), and not the
        // change, which is twice the room.
        const int Room = 512;
        var budget = new LocalSessionBuffer(SessionLimits.SessionBufferedBytes);
        Expect.That(budget.TryHold(SessionLimits.SessionBufferedBytes - Room), "fill the budget");
        var hub = SeededHub();
        hub.OpenEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub], buffer: budget);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var held = budget.Held;
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.UnknownId)
                .ConfigureAwait(false);
            await hub.OpenEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecord(BoardHub.Key, BoardHub.UnknownId, new byte[Room * 2]);
            hub.OpenGate.TrySetResult();
            await ExpectRecordNotFoundAsync(harness, stream).ConfigureAwait(false);
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
            Expect.That(budget.Held == held, $"held {budget.Held}, was {held}");
        }
        finally
        {
            hub.OpenGate.TrySetResult();
        }
    }

    /// <summary>
    /// An oversized change published while an authorized open runs resets the stream <c>too-large</c> once, after
    /// the hub returned the record, and nothing else is written (OT-SES-501).
    /// </summary>
    [Test]
    public async Task OtSes700_501_OversizedChangeDuringAnAuthorizedOpenResetsOnce()
    {
        var hub = SeededHub();
        hub.OpenRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OpenReadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.RecordStreamReleased = () => released.TrySetResult();
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await LongLivedTests
                .OpenBoardAsync(harness, BoardHub.PlanId)
                .ConfigureAwait(false);
            await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);
            harness.Server.PublishRecord(
                BoardHub.Key,
                BoardHub.PlanId,
                new byte[SessionLimits.MessagePayload + 1]
            );
            Expect.That(stream.PeerReset is null, "reset before the open returned");
            hub.OpenReadGate.TrySetResult();
            var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is null, $"got {frame?.Type}");
            Expect.That(
                stream.PeerReset == StreamResetCode.TooLarge,
                $"reset {stream.PeerReset?.ToReason() ?? "null"}"
            );
            await released.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(stream.PeerReset == StreamResetCode.TooLarge, "a second reset");
            Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
            Expect.That(harness.Duplex.Server.CloseCode is null, "the session stayed up");
        }
        finally
        {
            hub.OpenReadGate.TrySetResult();
        }
    }

    private static async Task ExpectRecordNotFoundAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        Expect.That(
            problem.Status == 404 && problem.Title == "record-not-found",
            $"{problem.Status} {problem.Title}"
        );
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);
    }

    private static BoardHub SeededHub()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        return hub;
    }

    private static Task ExpectPlanAsync(SessionHarness harness, IDuplexStream stream) =>
        LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .WaitAsync(Wait);

    private static async Task ExpectDeletedThenEndAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var deleted = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(deleted is { Type: FrameType.Message }, $"got {deleted?.Type}");
        Expect.That(
            deleted!.Payload.Span.SequenceEqual(LongLivedTests.Deleted(BoardHub.PlanId)),
            "boardDeleted"
        );
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        var after = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(after is null, $"after END got {after?.Type}");
    }

    /// <summary>
    /// The server stops reading after its terminal frame (OT-SES-332). It sends <c>STOP_SENDING</c> before it
    /// releases the stream, so the release orders the check.
    /// </summary>
    private static async Task ExpectStoppedAsync(
        TaskCompletionSource released,
        IDuplexStream stream
    )
    {
        await released.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            stream.PeerReset == StreamResetCode.Cancel,
            $"stop-sending {stream.PeerReset?.ToReason() ?? "null"}"
        );
    }

    private static async Task<Problem> ReadProblemAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        return harness.ReadProblem(frame!);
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
