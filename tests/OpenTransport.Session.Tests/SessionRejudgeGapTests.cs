using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The gaps between a stream's judging, its entry into the re-judge's set and its one ending (OT-SES-253, OT-SES-259,
/// OT-SES-330, OT-SES-700, OT-SES-410). Every wait is a gate the test owns or a bound that fails; nothing sleeps.
/// </summary>
internal sealed class SessionRejudgeGapTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A refresh stores between the principal read of an open and the stream's entry into the re-judge's set, so the
    /// re-judge's snapshot does not hold the stream. The stream is judged by the principal that holds the session
    /// when it joins: one that lost the role gets the one 403 and no handler (OT-SES-253, OT-SES-310).
    /// </summary>
    [Test]
    [Arguments("v1/boards/open/{id}", "member", "member-demoted")]
    [Arguments("v1/alerts/client", "member-promoted", "member-renewed")]
    public async Task OtSes253_AStreamThatJoinsAfterARefreshTookItsSnapshotIsJudgedByTheNewPrincipal(
        string operation,
        string first,
        string next
    )
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync(first).ConfigureAwait(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var join = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () =>
        {
            entered.TrySetResult();
            join.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream =
                operation == "v1/boards/open/{id}"
                    ? await harness
                        .OpenOperationAsync(
                            operation,
                            new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                        )
                        .ConfigureAwait(false)
                    : await harness.OpenOperationAsync(operation).ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await RefreshAsync(harness, next).ConfigureAwait(false);
            join.TrySetResult();

            var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
            var body = harness.ReadProblem(frame!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
            var after = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(after is null, $"a frame followed the PROBLEM: {after?.Type}");
            Expect.That(harness.Handler.EnteredCount == 0, "the handler ran");
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            join.TrySetResult();
        }
    }

    /// <summary>
    /// A stream that joins after a refresh that left its role in place runs its handler as before.
    /// </summary>
    [Test]
    public async Task OtSes253_AStreamThatJoinsAfterARefreshThatKeptItsRoleStillRuns()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var join = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () =>
        {
            entered.TrySetResult();
            join.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                )
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);
            join.TrySetResult();

            var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.End }, $"got {frame?.Type}");
            Expect.That(harness.Handler.EnteredCount == 1, "the handler did not run");
        }
        finally
        {
            join.TrySetResult();
        }
    }

    /// <summary>
    /// A record open joins the set before the hub runs. When a refresh took the role away in between, the open is
    /// refused with the one 403 and the hub creates nothing for the principal that lost the role (OT-SES-253).
    /// </summary>
    [Test]
    public async Task OtSes253_ARecordOpenThatJoinsAfterARefreshIsRefusedBeforeTheHubRuns()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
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
            await RefreshAsync(harness, "member-demoted").ConfigureAwait(false);
            join.TrySetResult();

            var frame = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
            var body = harness.ReadProblem(frame!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
            Expect.That(!hub.OpenEntered.Task.IsCompleted, "the hub ran");
        }
        finally
        {
            join.TrySetResult();
        }
    }

    /// <summary>
    /// A unary call is never re-judged: it keeps the principal it was opened with across a refresh, so one that joins
    /// after a refresh took the role away still runs (OT-SES-253).
    /// </summary>
    [Test]
    public async Task OtSes253_AUnaryCallThatJoinsAfterARefreshKeepsThePrincipalItWasOpenedWith()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var join = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeLiveJoin = () =>
        {
            entered.TrySetResult();
            join.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
            await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
            await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);
            join.TrySetResult();

            var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.End }, $"got {frame?.Type}");
            Expect.That(harness.Handler.EnteredCount == 1, "the handler did not run");
        }
        finally
        {
            join.TrySetResult();
        }
    }

    /// <summary>
    /// The read check of a create runs while the open is still opening: an oversized change another writer publishes
    /// meanwhile resets nothing before the open is authorized (OT-SES-700). A principal that may not read gets the one
    /// 403, and one that may read gets the reset the change earned.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes700_AnOversizedChangeWhileTheReadCheckRunsResetsNothingBeforeTheOpenIsAuthorized(
        bool denied
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
            DenyRead = denied,
        };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var create = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await hub.OpenEntered!.Task.WaitAsync(Wait).ConfigureAwait(false);

        // The refresh drops the admin role; the re-judge has passed the create once the admin channel is ended.
        var admin = await OpenReadyAlertsAsync(harness).ConfigureAwait(false);
        await RefreshAsync(harness, "member-renewed").ConfigureAwait(false);
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        var adminEnd = await harness.ReadStreamAsync(admin).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(adminEnd is { Type: FrameType.Problem }, $"got {adminEnd?.Type}");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.MayReadGate = gate;
        hub.MayReadEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.OpenGate.SetResult();
        await hub.MayReadEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.CreatedId,
            new byte[SessionLimits.MessagePayload + 1]
        );
        Expect.That(
            create.PeerReset is null,
            $"reset {create.PeerReset?.ToReason()} before the open was authorized"
        );

        gate.SetResult();
        if (denied)
        {
            var first = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
            var body = harness.ReadProblem(first!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
            var next = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
            // The PROBLEM stops the client's sending (OT-SES-332, cancel); the oversized change earned no reset.
            Expect.That(
                create.PeerReset != StreamResetCode.TooLarge,
                $"reset {create.PeerReset?.ToReason()}"
            );
        }
        else
        {
            await harness
                .WaitPeerResetAsync(create, StreamResetCode.TooLarge)
                .ConfigureAwait(false);
        }

        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// A session ending on a stream that is already in the re-judge's set claims the ending before it writes or
    /// resets, so a demote that lands while the reset is in flight finds the ending owned and writes none of its own
    /// (OT-SES-330, OT-SES-259). The re-judge walks the streams in the order they opened: when it has ended the stream
    /// opened last it has passed the one under test, which waited for nothing.
    /// </summary>
    [Test]
    [Arguments("create-first-message-too-large")]
    [Arguments("change-too-large-while-opening")]
    [Arguments("channel-frame-before-end")]
    [Arguments("channel-frame-after-end")]
    public async Task OtSes330_ADemoteDuringTheSessionsOwnResetWritesNoSecondEnding(string site)
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        var channel = site.StartsWith("channel", StringComparison.Ordinal);
        await using var harness = channel
            ? SessionHarness.StartReady()
            : SessionHarness.StartReady(recordHubs: [hub]);
        harness.OperationStreamsHonorCancellation = true;
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BlockOperationReset = reset;
        harness.OperationResetEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        IDuplexStream stream;
        StreamResetCode expected;
        switch (site)
        {
            case "create-first-message-too-large":
                hub.OversizedCreate = true;
                stream = await harness
                    .OpenOperationAsync(
                        BoardHub.Key,
                        new OpenParameter("id", SlotValue.NullValue.Instance)
                    )
                    .ConfigureAwait(false);
                expected = StreamResetCode.TooLarge;
                break;
            case "change-too-large-while-opening":
                hub.Seed(BoardHub.PlanId, "Plan", 0);
                hub.OpenRead = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                hub.OpenReadGate = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                stream = await LongLivedTests
                    .OpenBoardAsync(harness, BoardHub.PlanId)
                    .ConfigureAwait(false);
                await hub.OpenRead.Task.WaitAsync(Wait).ConfigureAwait(false);
                harness.Server.PublishRecord(
                    BoardHub.Key,
                    BoardHub.PlanId,
                    new byte[SessionLimits.MessagePayload + 1]
                );
                hub.OpenReadGate.SetResult();
                expected = StreamResetCode.TooLarge;
                break;
            case "channel-frame-before-end":
                stream = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
                await WriteMessageAsync(stream).ConfigureAwait(false);
                expected = StreamResetCode.FrameError;
                break;
            default:
                stream = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
                await stream
                    .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                    .ConfigureAwait(false);
                await WriteMessageAsync(stream).ConfigureAwait(false);
                expected = StreamResetCode.FrameError;
                break;
        }

        try
        {
            await harness.OperationResetEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            // A stream opened last that loses its role in the demote: the re-judge ends it after it passed the one
            // under test. A channel under test is followed by a member-level call, any other by the admin channel.
            if (channel)
            {
                _ = await harness
                    .OpenOperationAsync(
                        "v1/boards/open/{id}",
                        new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                    )
                    .ConfigureAwait(false);
                await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
            }
            else
            {
                _ = await OpenReadyAlertsAsync(harness).ConfigureAwait(false);
            }

            await RefreshAsync(harness, "member-demoted").ConfigureAwait(false);
            await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        }
        finally
        {
            reset.TrySetResult();
        }

        var frames = new List<SessionFrame>();
        while (true)
        {
            var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            if (frame is null)
            {
                break;
            }

            frames.Add(frame);
        }

        Expect.That(frames.Count == 0, $"frames {frames.Count}");
        Expect.That(
            stream.PeerReset == expected,
            $"reset {stream.PeerReset?.ToReason() ?? "null"}, expected {expected.ToReason()}"
        );
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    private static async Task WriteMessageAsync(IDuplexStream stream) =>
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 0xc0 })),
                CancellationToken.None
            )
            .ConfigureAwait(false);

    private static async Task RefreshAsync(SessionHarness harness, string token)
    {
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync(token).ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    /// <summary>
    /// Opens the admin client channel and waits until the session has registered it as ready, which is after it joined
    /// the re-judge's set.
    /// </summary>
    private static async Task<IDuplexStream> OpenReadyAlertsAsync(SessionHarness harness)
    {
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "the channel did not open");
        return stream;
    }
}
