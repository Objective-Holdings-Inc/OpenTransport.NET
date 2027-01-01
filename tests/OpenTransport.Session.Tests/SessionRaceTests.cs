// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The expiry commit and the demote gate. Each wait is a gate or a failure bound on
/// <see cref="ManualTimeProvider"/>; nothing here sleeps to make a race pass.
/// </summary>
internal sealed class SessionRaceTests
{
    [Test]
    public async Task OtSes225_RefreshBetweenExpiryReadAndCloseKeepsTheSession()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var release = BlockExpiry(harness);
        var advancing = Task.Run(() => harness.Time.Advance(TimeSpan.FromSeconds(305)));
        await release.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var expiry = harness.Server.Expiry;
        release.Release.TrySetResult();
        await advancing.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Server.BeforeExpiryCommit = null;
        Expect.That(harness.Server.CloseCode is null, "old timer closed the refreshed session");
        Expect.That(harness.Server.Expiry == expiry, "stored expiry did not stay");
        harness.Time.Advance(TimeSpan.FromSeconds(305));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_SecondRefreshThenTheFirstTimerDoesNotClose()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var first = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Refreshed }, $"got {first?.Type}");
        var release = BlockExpiry(harness);
        var advancing = Task.Run(() => harness.Time.Advance(TimeSpan.FromSeconds(305)));
        await release.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var second = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(second is { Type: FrameType.Refreshed }, $"got {second?.Type}");
        release.Release.TrySetResult();
        await advancing.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Server.BeforeExpiryCommit = null;
        Expect.That(
            harness.Server.CloseCode is null,
            "the first refresh's timer closed the second refresh"
        );
        harness.Time.Advance(TimeSpan.FromSeconds(305));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_RefreshDuringExpiryCloseIsRefused()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var expiry = harness.Server.Expiry;
        harness.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stored = new Box<bool> { Value = true };
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.AfterRefreshLocked = value =>
        {
            stored.Value = value;
            decided.TrySetResult();
        };
        harness.Time.Advance(TimeSpan.FromSeconds(305));
        await harness
            .ServerCloseEntered!.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await decided.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(RefreshWasRefused(stored), "refresh stored after the close was committed");
        Expect.That(harness.Server.Expiry == expiry, "expiry changed during close");
        harness.HoldServerClose.TrySetResult();
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        var frame = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(frame is not { Type: FrameType.Refreshed }, $"got {frame?.Type}");
    }

    [Test]
    public async Task OtSes225_RefreshDuringRevokeCloseIsRefused()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        var expiry = harness.Server.Expiry;
        harness.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stored = new Box<bool> { Value = true };
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.AfterRefreshLocked = value =>
        {
            stored.Value = value;
            decided.TrySetResult();
        };
        var revoking = harness.Server.RevokeAsync(CancellationToken.None).AsTask();
        await harness
            .ServerCloseEntered!.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await decided.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(RefreshWasRefused(stored), "refresh stored after revoke was committed");
        Expect.That(harness.Server.Expiry == expiry, "expiry changed during revoke");
        harness.HoldServerClose.TrySetResult();
        await revoking.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        var frame = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(frame is not { Type: FrameType.Refreshed }, $"got {frame?.Type}");
    }

    [Test]
    public async Task OtSes253_DemoteBoundsAWriteThatIgnoresCancellation()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.CatchWriteFault = true;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var blocked = await OpenBlockedBoardAsync(harness).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds));
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var frames = await ReadFramesAsync(harness, blocked.Stream).ConfigureAwait(false);
        Expect.That(frames.Count == 0, $"frames {frames.Count}");
        Expect.That(
            blocked.Stream.PeerReset == StreamResetCode.InternalError,
            $"reset {blocked.Stream.PeerReset?.ToReason() ?? "null"}"
        );
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
        blocked.Block.TrySetResult();
    }

    /// <summary>
    /// Role demote marks <c>Stopping</c> and cancels before re-judge entry (OT-SES-253/266). The handler
    /// cannot claim a terminal after that; the re-judge writes the one <c>403 forbidden</c> PROBLEM when
    /// it enters (OT-SES-259, OT-SES-330).
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes253_RoleDemoteRejudgeWritesForbiddenWhenHandlerEndsAfterStopping(
        bool fails
    )
    {
        await using var harness = SessionHarness.StartReady();
        const string key = "v1/boards/open/{id}";
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.Holds[key] = hold;
        harness.Handler.Cancelled[key] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeRejudgeEntry = () =>
        {
            entering.TrySetResult();
            enter.Task.GetAwaiter().GetResult();
        };
        try
        {
            await DemoteAsync(harness).ConfigureAwait(false);
            await entering.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await harness
                .Handler.Cancelled[key]
                .Task.WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);

            // Early Stopping refuses handler terminals; releasing the hold must not write END/PROBLEM.
            if (fails)
            {
                hold.TrySetException(new InvalidOperationException("The handler failed."));
            }
            else
            {
                hold.TrySetResult();
            }

            // Hold release cannot claim a terminal: Stopping already refuses TryBeginTerminalWrite.
        }
        finally
        {
            enter.TrySetResult();
        }

        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        Expect.That(frames.Count == 1, FrameSummary(frames));
        Expect.That(frames[0].Type == FrameType.Problem, FrameSummary(frames));
        var body = harness.ReadProblem(frames[0]);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
    }

    /// <summary>
    /// The session itself refuses a record open (here 404 <c>record-not-found</c>) on a stream that is already in the
    /// re-judge's set. A demote that arrives while that refusal is being written must not write a second ending on the
    /// finished stream, and must not take the control loop down with it (OT-SES-253, OT-SES-330, OT-SES-501).
    /// </summary>
    [Test]
    public async Task OtSes253_ADemoteDuringTheSessionsOwnRefusalWritesNoSecondEnding()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        harness.OperationStreamsHonorCancellation = true;
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Multi-stream pass: wait for every branch (OnRejudgeLiveFinished), not one stream's finally.
        harness.Server.OnRejudgeLiveFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = block;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await harness
            .OpenOperationAsync(
                BoardHub.Key,
                new OpenParameter("id", new SlotValue.UuidValue(BoardHub.UnknownId))
            )
            .ConfigureAwait(false);
        await harness
            .OperationWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);

        // The admin-only channel opens after the refused open and the demote ends it. The re-judge walks the streams
        // in the order they opened, so when it has finished the channel it has passed the refused open, whose write is
        // still held: it waited for nothing, because the session had claimed the ending.
        // The channel is ready once the session has read its END, which is after it joined the set.
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(
            await ready.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false),
            "the channel did not open"
        );
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudged.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        block.SetResult();
        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        Expect.That(frames.Count == 1 && frames[0].Type == FrameType.Problem, FrameSummary(frames));
        var body = harness.ReadProblem(frames[0]);
        Expect.That(body.Status == 404 && body.Title == "record-not-found", body.Title);
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_DemoteBoundsAHandlerThatIgnoresCancellation()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.IgnoreHoldCancellation = true;
        harness.Handler.CatchWriteFault = true;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.Holds["v1/boards/open/{id}"] = hold;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds));
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        Expect.That(frames.Count == 0, $"frames {frames.Count}");
        Expect.That(
            stream.PeerReset == StreamResetCode.InternalError,
            $"reset {stream.PeerReset?.ToReason() ?? "null"}"
        );
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
        hold.TrySetResult();
    }

    [Test]
    public async Task OtSes253_DemoteWritesProblemWhenTheHandlerThrows()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.ThrowAfterCancel = true;
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        Expect.That(frames.Count == 1 && frames[0].Type == FrameType.Problem, FrameSummary(frames));
        var body = harness.ReadProblem(frames[0]);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_DemoteRacesStreamCompletion()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var blocked = await OpenBlockedBoardAsync(harness).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        blocked.Block.TrySetResult();
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var frames = await ReadFramesAsync(harness, blocked.Stream).ConfigureAwait(false);
        Expect.That(frames.Count == 1 && frames[0].Type == FrameType.End, FrameSummary(frames));
        Expect.That(
            blocked.Stream.PeerReset is null,
            $"reset {blocked.Stream.PeerReset?.ToReason() ?? "null"}"
        );
        Expect.That(harness.Server.CloseCode is null, "session closed");
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_DemoteRacesSessionDispose()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.CatchWriteFault = true;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var blocked = await OpenBlockedBoardAsync(harness).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness
            .Server.DisposeAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        blocked.Block.TrySetResult();
        await harness
            .Handler.HandleReturned.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_DemoteBoundsAProblemThePeerNeverReads()
    {
        await using var harness = SessionHarness.StartReady();
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.UnreadFramesBeforeHold = MemoryInboundBound;
        harness.Handler.UnreadFilled = filled;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await filled.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnTerminalWriteWaiting = () => writing.TrySetResult();
        await DemoteAsync(harness).ConfigureAwait(false);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds));
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(
            stream.PeerReset == StreamResetCode.InternalError,
            $"reset {stream.PeerReset?.ToReason() ?? "null"}"
        );
        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        var problems = 0;
        foreach (var frame in frames)
        {
            if (frame.Type == FrameType.Problem)
            {
                problems++;
            }
        }

        Expect.That(problems == 0, FrameSummary(frames));
        await AssertSessionStillRefreshes(harness).ConfigureAwait(false);
        await harness
            .Server.DisposeAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_DemoteWritesProblemExactlyOnce()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.WriteAfterCancel = true;
        harness.Handler.CatchWriteFault = true;
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var rejudge = ArmRejudge(harness);
        await DemoteAsync(harness).ConfigureAwait(false);
        await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
        var problems = 0;
        foreach (var frame in frames)
        {
            if (frame.Type == FrameType.Problem)
            {
                problems++;
                var body = harness.ReadProblem(frame);
                Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
            }
        }

        Expect.That(problems == 1 && frames.Count == 1, FrameSummary(frames));
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>The memory stream waits once this many frames are unread (<c>MemoryDuplex</c> inbound bound).</summary>
    private const int MemoryInboundBound = 32;

    private static bool RefreshWasRefused(Box<bool> stored) => stored.Value == false;

    private static ExpiryBlock BlockExpiry(SessionHarness harness)
    {
        var block = new ExpiryBlock();
        harness.Server.BeforeExpiryCommit = () =>
        {
            block.Entered.TrySetResult();
            block.Release.Task.GetAwaiter().GetResult();
        };
        return block;
    }

    private static async Task<IDuplexStream> OpenBoardAsync(SessionHarness harness) =>
        await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);

    private static async Task<BlockedBoard> OpenBlockedBoardAsync(SessionHarness harness)
    {
        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationWrite = block;
        harness.OperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await harness
            .OperationWriteEntered!.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        return new BlockedBoard(stream, block);
    }

    private static RejudgeGate ArmRejudge(SessionHarness harness)
    {
        var gate = new RejudgeGate();
        harness.Server.OnRejudgeWaiting = () => gate.Waiting.TrySetResult();
        harness.Server.OnRejudgeFinished = () => gate.Finished.TrySetResult();
        return gate;
    }

    private static async Task DemoteAsync(SessionHarness harness)
    {
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    private static async Task AssertSessionStillRefreshes(SessionHarness harness)
    {
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"control loop {refreshed?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    private static async Task<List<SessionFrame>> ReadFramesAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var frames = new List<SessionFrame>();
        while (true)
        {
            var frame = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
            if (frame is null)
            {
                return frames;
            }

            frames.Add(frame);
        }
    }

    private static string FrameSummary(List<SessionFrame> frames)
    {
        if (frames.Count == 0)
        {
            return "no frames";
        }

        var text = "";
        foreach (var frame in frames)
        {
            text = text.Length == 0 ? frame.Type.ToString() : $"{text},{frame.Type}";
        }

        return text;
    }

    private sealed class ExpiryBlock
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RejudgeGate
    {
        internal TaskCompletionSource Waiting { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct BlockedBoard(IDuplexStream Stream, TaskCompletionSource Block);
}
