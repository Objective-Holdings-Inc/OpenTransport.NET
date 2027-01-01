// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The one ending of a stream and the walk of the re-judge over the streams (OT-SES-253, OT-SES-259, OT-SES-330,
/// OT-SES-501): what the gate does after a terminal or a reset the handler wrote, what becomes of a stream whose
/// terminal write failed, and that the failure of one stream's ending does not skip the streams after it. Every wait is
/// a gate the test owns or a bound that fails.
/// </summary>
internal sealed class SessionEndingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// After a late join swapped the principal the stream runs with, the open-time read check of a created record does
    /// not run again against the version of the <c>OPEN</c>: the hub was already given that principal (#165).
    /// </summary>
    [Test]
    public async Task OtSes253_ALateJoinThatSwappedThePrincipalRunsNoSecondReadCheckForACreatedRecord()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var join = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () =>
        {
            entered.TrySetResult();
            join.Task.GetAwaiter().GetResult();
        };
        try
        {
            var create = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);
            join.TrySetResult();

            var first = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(first is { Type: FrameType.Message }, $"got {first?.Type}");
            Expect.That(hub.MayReadCalls == 0, $"MayRead ran {hub.MayReadCalls} times");
        }
        finally
        {
            join.TrySetResult();
        }
    }

    /// <summary>
    /// The 403 that follows a denied read check at the open of a created record is written inside the one deadline of
    /// the re-judge (OT-SES-259): a peer that never reads gets the reset <c>internal-error</c> when it passes, and the
    /// open does not hold its slot until the session ends (#163).
    /// </summary>
    [Test]
    public async Task OtSes259_TheProblemAfterADeniedReadCheckOfACreatedRecordIsBoundedByTheRejudgeDeadline()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
            DenyRead = true,
        };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var create = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await hub.OpenEntered!.Task.WaitAsync(Wait).ConfigureAwait(false);
        await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);

        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.OpenGate.SetResult();
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds));

        await harness
            .WaitPeerResetAsync(create, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// A write, a finish or a second terminal after the handler's own terminal frame is refused by the gate with the one
    /// <see cref="OperationCanceledException"/>, whatever the transport would have thrown, and a reset after it reaches
    /// no transport (#164).
    /// </summary>
    [Test]
    public async Task OtSes330_AnythingAfterTheHandlersOwnEndIsRefusedByTheGate()
    {
        var handler = new BodyHandler(
            async (call, token) =>
            {
                await call.WriteEndAsync(token).ConfigureAwait(false);
                var write = await FailureOfAsync(() =>
                        call.Stream.WriteAsync(
                            FrameBytes.Encode(SessionFrame.End),
                            CancellationToken.None
                        )
                    )
                    .ConfigureAwait(false);
                var finish = await FailureOfAsync(() =>
                        call.Stream.FinishAsync(CancellationToken.None)
                    )
                    .ConfigureAwait(false);
                var second = await FailureOfAsync(() => call.WriteEndAsync(CancellationToken.None))
                    .ConfigureAwait(false);
                var reset = await FailureOfAsync(() =>
                        call.Stream.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                    )
                    .ConfigureAwait(false);
                return [write, finish, second, reset];
            }
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        var thrown = await handler.Result.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(thrown[0] is OperationCanceledException, $"write {thrown[0]?.GetType().Name}");
        Expect.That(thrown[1] is OperationCanceledException, $"finish {thrown[1]?.GetType().Name}");
        Expect.That(thrown[2] is OperationCanceledException, $"end {thrown[2]?.GetType().Name}");
        Expect.That(thrown[3] is null, $"reset {thrown[3]?.GetType().Name}");
        Expect.That(harness.OperationResetCount == 0, $"resets {harness.OperationResetCount}");
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    /// <summary>
    /// A handler that resets its own stream has ended it: a demote that lands after writes no <c>PROBLEM</c> and no
    /// second reset (OT-SES-330, OT-SES-501, #164).
    /// </summary>
    [Test]
    public async Task OtSes330_ADemoteAfterTheHandlersOwnResetWritesNothingMore()
    {
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BodyHandler(
            async (call, token) =>
            {
                await call.Stream.ResetAsync(StreamResetCode.Cancel, token).ConfigureAwait(false);
                reset.TrySetResult();
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                return [];
            }
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/alerts/watch").ConfigureAwait(false);
        await reset.Task.WaitAsync(Wait).ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);

        // The re-judge visits the streams in the order they joined: when the channel opened after the stream has been
        // judged, it has passed the stream of the handler that reset itself.
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");
        await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(channel).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        Expect.That(harness.OperationResetCount == 1, $"resets {harness.OperationResetCount}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// A terminal frame of a handler that the transport failed leaves the stream no ending: it ends with the reset
    /// <c>internal-error</c> of OT-SES-259, and the call's failure is the handler's (#166).
    /// </summary>
    [Test]
    public async Task OtSes259_ATerminalWriteOfAHandlerThatFailsEndsTheStreamWithAReset()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        harness.FailFirstAcceptedOperationWrite = new InvalidOperationException(
            "the transport failed"
        );

        // The handler of this call writes its END and nothing before it.
        var stream = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);

        await harness
            .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>The same for the terminal frame of a client channel (#166).</summary>
    [Test]
    public async Task OtSes259_ATerminalWriteOfAClientChannelThatFailsEndsTheStreamWithAReset()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");

        harness.FailFirstAcceptedOperationWrite = new InvalidOperationException(
            "the transport failed"
        );
        harness.Server.EndClientChannel("v1/alerts");

        await harness
            .WaitPeerResetAsync(channel, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// A reset that fails inside the re-judge of one stream does not skip the streams after it: each is judged with the
    /// demoted principal (OT-SES-253), and the session ends <c>internal-error</c>, since the stream whose ending the
    /// transport refused may still be open (#162).
    /// </summary>
    [Test]
    public async Task OtSes253_AFailedResetInTheRejudgeOfOneStreamDoesNotSkipTheStreamsAfterIt()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");
        var board = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        var snapshot = await harness.ReadStreamAsync(board).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(snapshot is { Type: FrameType.Message }, $"got {snapshot?.Type}");

        // The channel is judged first: its PROBLEM write fails, and so does the reset that ends it.
        harness.FailFirstAcceptedOperationWrite = new InvalidOperationException(
            "the transport failed"
        );
        harness.FailFirstAcceptedOperationReset = new InvalidOperationException(
            "the transport failed"
        );
        await RefreshAsync(harness, "member-demoted").ConfigureAwait(false);

        var problem = await harness.ReadStreamAsync(board).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
    }

    /// <summary>
    /// A cancellation that no owner of the ending caused (the handler's own token, here) during a terminal write leaves
    /// the stream no ending: it is reset <c>internal-error</c> when the handler returns (#166).
    /// </summary>
    [Test]
    public async Task OtSes259_ATerminalWriteThatTheHandlersOwnTokenCancelsEndsTheStreamWithAReset()
    {
        using var own = new CancellationTokenSource();
        var handler = new BodyHandler(
            async (call, _) =>
            {
                var failure = await FailureOfAsync(() => call.WriteEndAsync(own.Token))
                    .ConfigureAwait(false);
                return [failure];
            }
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await own.CancelAsync().ConfigureAwait(false);

        var thrown = await handler.Result.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(thrown[0] is OperationCanceledException, $"thrown {thrown[0]?.GetType().Name}");
        await harness
            .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>The write of a queued call of a client channel fails: the stream ends with the reset (#166).</summary>
    [Test]
    public async Task OtSes259_AFailedWriteOfAQueuedCallOfAClientChannelEndsTheStreamWithAReset()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");

        harness.FailFirstAcceptedOperationWrite = new InvalidOperationException(
            "the transport failed"
        );
        var pushed = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 3),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());

        await harness
            .WaitPeerResetAsync(channel, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// The end of the session ends every stream (OT-SES-241): a terminal write that the closing session cancels is not
    /// followed by a reset on a transport that is closing (#166).
    /// </summary>
    [Test]
    public async Task OtSes241_ATerminalWriteThatTheClosingSessionCancelsIsNotFollowedByAReset()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        await harness.Handler.HandleReturned.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(harness.OperationResetCount == 0, $"resets {harness.OperationResetCount}");
    }

    /// <summary>The same for a queued call of a client channel (#166).</summary>
    [Test]
    public async Task OtSes241_AChannelWriteThatTheClosingSessionCancelsIsNotFollowedByAReset()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");

        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pushed = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 3),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.ChannelEnded = ended;
        await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        await ended.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(harness.OperationResetCount == 0, $"resets {harness.OperationResetCount}");
    }

    /// <summary>
    /// The host cancels the token it gave <c>RunAsync</c>: the session ends, and a terminal write that this cancels is
    /// not followed by a reset (OT-SES-241, #166).
    /// </summary>
    [Test]
    public async Task OtSes241_ATerminalWriteThatTheHostsCancelOfTheRunCancelsIsNotFollowedByAReset()
    {
        await using var harness = SessionHarness.Create();
        using var host = new CancellationTokenSource();
        var run = harness.Server.RunAsync(host.Token);
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await host.CancelAsync().ConfigureAwait(false);
        await harness.Handler.HandleReturned.Task.WaitAsync(Wait).ConfigureAwait(false);
        await run.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(harness.OperationResetCount == 0, $"resets {harness.OperationResetCount}");
    }

    /// <summary>
    /// A close that was started and whose transport close failed (its token was cancelled) still ends the run: the
    /// session is marked closing, and must not go on serving streams that nobody ends.
    /// </summary>
    [Test]
    public async Task OtSes241_ACloseWhoseTransportCloseFailsStillEndsTheRun()
    {
        await using var harness = SessionHarness.Create();
        using var host = new CancellationTokenSource();
        var run = harness.Server.RunAsync(host.Token);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var closing = new CancellationTokenSource();
        var close = harness.Server.RevokeAsync(closing.Token).AsTask();
        await harness.ServerCloseEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await closing.CancelAsync().ConfigureAwait(false);

        var failure = await FailureOfAsync(() => new ValueTask(close)).ConfigureAwait(false);
        Expect.That(failure is OperationCanceledException, $"close {failure?.GetType().Name}");
        await run.WaitAsync(Wait).ConfigureAwait(false);
    }

    private static async Task RefreshAsync(SessionHarness harness, string token)
    {
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync(token).ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test reports whichever exception the gate throws."
    )]
    private static async Task<Exception?> FailureOfAsync(Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>A handler whose body the test supplies; it reports what the body returned.</summary>
    private sealed class BodyHandler(
        Func<OperationCall, CancellationToken, ValueTask<Exception?[]>> body
    ) : IOperationHandler
    {
        internal TaskCompletionSource<Exception?[]> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                Result.TrySetResult(await body(operation, cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                Result.TrySetCanceled(cancellationToken);
                throw;
            }
        }
    }
}
