using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-266: a call the server had not started when its session ended delivering still runs, with its cancellation
/// signalled, unless an open session would have refused it, the deadline passed or the credential lapsed; a record hub
/// gets the patches that had arrived.
/// </summary>
internal sealed class HeldCallTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private enum Cause
    {
        None,
        Deadline,
        BeforeDeadline,
        Revoked,
        CredentialExpired,
        Refused,
        OwnClose,
    }

    [Test]
    [Arguments("None", true)]
    [Arguments("BeforeDeadline", true)]
    [Arguments("Deadline", false)]
    [Arguments("Revoked", false)]
    [Arguments("CredentialExpired", false)]
    [Arguments("Refused", false)]
    [Arguments("OwnClose", false)]
    public async Task OtSes266_AnUnstartedCallRunsOrNot(string name, bool runs)
    {
        var cause = Enum.Parse<Cause>(name);
        var authorizer = new HeldAuthorizer { Allow = cause != Cause.Refused };
        var handler = new RecordingHandler();
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            authorizer: authorizer,
            maximumCredentialLifetime: cause == Cause.CredentialExpired
                ? TimeSpan.FromSeconds(30)
                : null,
            heldInputDeadline: cause == Cause.CredentialExpired ? TimeSpan.FromSeconds(30) : null
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await authorizer.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
        if (cause == Cause.CredentialExpired)
        {
            // The credential lapses 35 s after the handshake: its 30 s lifetime and the 5 s grace.
            harness.Time.Advance(TimeSpan.FromSeconds(10));
        }

        if (cause == Cause.OwnClose)
        {
            await harness
                .Duplex.Server.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                .ConfigureAwait(false);
            await harness.Server.WhenHeldSettled.WaitAsync(Bound).ConfigureAwait(false);
        }
        else
        {
            await harness
                .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                .ConfigureAwait(false);
            await UntilAsync(() => harness.Server.Holding, "the server holds")
                .ConfigureAwait(false);
        }

        switch (cause)
        {
            case Cause.Deadline:
                harness.Time.Advance(TimeSpan.FromSeconds(5));
                break;
            case Cause.BeforeDeadline:
                harness.Time.Advance(TimeSpan.FromMilliseconds(4999));
                break;
            case Cause.CredentialExpired:
                harness.Time.Advance(TimeSpan.FromSeconds(26));
                break;
            case Cause.Revoked:
                await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
                break;
        }

        authorizer.Release.TrySetResult();
        if (runs)
        {
            var (cancelled, ended) = await handler.Ran.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(cancelled, "the cancellation was not signalled");
            Expect.That(ended, "the handler did not get the END");
            return;
        }

        await UntilAsync(() => harness.Server.OpenOperations == 0, "the call is over")
            .ConfigureAwait(false);
        Expect.That(!handler.Ran.Task.IsCompleted, $"{cause}: the handler ran");
    }

    [Test]
    public async Task OtSes266_AnUnopenedRecordCallIsOpenedAndGetsTheArrivedPatches()
    {
        var authorizer = new HeldAuthorizer();
        var hub = new CountingHub();
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        await WritePatchAsync(stream).ConfigureAwait(false);
        await WritePatchAsync(stream).ConfigureAwait(false);
        await authorizer.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        await UntilAsync(() => harness.Server.Holding, "the server holds").ConfigureAwait(false);
        authorizer.Release.TrySetResult();

        await UntilAsync(() => hub.Applied == 2, "both patches reach the hub")
            .ConfigureAwait(false);
        Expect.That(hub.OpenedCancelled, "the hub was opened without its cancellation signalled");
    }

    [Test]
    public async Task OtSes266_ARunningRecordHubIsCancelledAtOnceAndStillGetsTheArrivedPatches()
    {
        var hub = new CountingHub { HoldFirstApply = true };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
        var record = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(record.Length > 0, "no record");
        await WritePatchAsync(stream).ConfigureAwait(false);
        await WritePatchAsync(stream).ConfigureAwait(false);
        var token = await hub.FirstApply.Task.WaitAsync(Bound).ConfigureAwait(false);

        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        await UntilAsync(() => token.IsCancellationRequested, "the hub is cancelled")
            .ConfigureAwait(false);
        hub.Release.TrySetResult();

        await UntilAsync(() => hub.Applied == 2, "both patches reach the hub")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes266_AServerRunWithRunAsyncKeepsHeldInputThroughDispose()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.Create(handler: handler);
        var run = harness.Server.RunAsync(CancellationToken.None);
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        await ClientClosesAsync(harness, handler).ConfigureAwait(false);
        await run.WaitAsync(Bound).ConfigureAwait(false);

        await harness.Server.DisposeAsync().ConfigureAwait(false);
        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 2, $"the handler got {read.Messages} messages");
        Expect.That(read.Ended && read.Failure is null, $"the stream failed: {read.Failure}");
    }

    // Scenarios ws-close-during-a-re-judge-gives-the-handler-nothing.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes266_ADemotedCallGetsNothingOfWhatItHadNotTaken(bool end)
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await HoldChatAsync(harness, handler, end).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await handler.Cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
        await ClientClosesAsync(harness, handler).ConfigureAwait(false);

        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    /// <summary>
    /// Peer <c>done</c> close racing a concurrent role demote: Stopping is marked before
    /// <c>Task.Run</c> (B1), so <c>InputWithheld</c> still drops unread client input when the
    /// delivering close arrives while re-judge branches are held at entry (OT-SES-266, #345).
    /// </summary>
    [Test]
    public async Task OtSes266_PeerDoneCloseRacingConcurrentDemoteWithholdsUnreadInput()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await HoldChatAsync(harness, handler, end: false).ConfigureAwait(false);

        var entryHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEntry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeRejudgeEntry = () =>
        {
            entryHit.TrySetResult();
            releaseEntry.Task.GetAwaiter().GetResult();
        };

        harness.Time.Advance(TimeSpan.FromSeconds(150));
        var refresh = harness.WriteRefreshAsync("member-demoted");
        await entryHit.Task.WaitAsync(Bound).ConfigureAwait(false);

        // Delivering close while demote branches are still parked at BeforeRejudgeEntry.
        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        await UntilAsync(() => harness.Server.Holding, "the server holds").ConfigureAwait(false);

        releaseEntry.TrySetResult();
        try
        {
            await refresh.WaitAsync(Bound).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Control loop may end with the peer close before REFRESHED is observed.
        }

        await handler.Cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(
            read.Messages == 0,
            $"the handler got {read.Messages} messages after demote+done race"
        );
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    [Test]
    [Arguments("revoked")]
    [Arguments("expired")]
    public async Task OtSes266_ARunningCallWithItsEndFailsOnceTheCredentialNoLongerHolds(
        string cause
    )
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            maximumCredentialLifetime: TimeSpan.FromSeconds(30),
            heldInputDeadline: TimeSpan.FromSeconds(30)
        );
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        if (cause == "expired")
        {
            harness.Time.Advance(TimeSpan.FromSeconds(25));
        }

        await ClientClosesAsync(harness, handler).ConfigureAwait(false);
        if (cause == "expired")
        {
            harness.Time.Advance(TimeSpan.FromSeconds(11));
        }
        else
        {
            await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    [Test]
    public async Task OtSes266_WhatIsHeldIsDroppedWhenTheCredentialExpires()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            maximumCredentialLifetime: TimeSpan.FromSeconds(30),
            heldInputDeadline: TimeSpan.FromSeconds(30)
        );
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        // The credential holds for 35 s: its 30 s lifetime and the 5 s grace.
        harness.Time.Advance(TimeSpan.FromSeconds(25));
        await ClientClosesAsync(harness, handler).ConfigureAwait(false);
        Expect.That(!harness.Server.WhenHeldSettled.IsCompleted, "nothing was held");

        harness.Time.Advance(TimeSpan.FromSeconds(10));

        Expect.That(
            harness.Server.WhenHeldSettled.IsCompleted,
            "the input was still held after the credential expired"
        );
    }

    [Test]
    public async Task OtSes266_ARevocationThatRacesTheCloseReachesTheSession()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        var tracked = new List<SessionServer> { harness.Server };
        var held = new HeldSessions();
        // What the host does between the two scans when the transport closes: keep the session, then forget it.
        held.BetweenScans = () =>
        {
            harness
                .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();
            Expect.That(
                SpinWait.SpinUntil(() => harness.Server.Holding, Bound),
                "the server holds nothing"
            );
            held.Keep(harness.Server);
            lock (tracked)
            {
                tracked.Remove(harness.Server);
            }
        };

        await SubjectRevocation
            .RevokeAsync(
                tracked,
                held,
                static server => server,
                "s1",
                FixtureValidator.ISSUER,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
    }

    [Test]
    public async Task OtSes266_ASessionMarkedRevokedGivesNothingWhenItsPeerClosesFirst()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        Expect.That(
            harness.Server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER),
            "the session did not match"
        );

        // The revocation's own close has not been written yet.
        await ClientClosesAsync(harness, handler).ConfigureAwait(false);
        var read = await handler.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
    }

    [Test]
    public async Task OtSes266_ARevocationOfASessionAlreadyClosingItselfStillGivesNothing()
    {
        var handler = new LateReader();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await HoldChatAsync(harness, handler, end: true).ConfigureAwait(false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HoldServerClose = release;
        harness.ServerCloseEntered = entered;
        // A control frame the client may not send: the server is closing, and its close is not yet on the transport.
        await harness.WriteControlFrameAsync(SessionFrame.End).ConfigureAwait(false);
        await entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        bool marked;
        Delivery read;
        try
        {
            marked = harness.Server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER);
            await ClientClosesAsync(harness, handler).ConfigureAwait(false);
            release.TrySetResult();
            read = await handler.ReadAsync().ConfigureAwait(false);
        }
        finally
        {
            release.TrySetResult();
        }

        Expect.That(!marked, "a closing session is not one to close again");
        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
    }

    private static async Task HoldChatAsync(SessionHarness harness, LateReader handler, bool end)
    {
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                "v1/items/chat/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await WritePatchAsync(stream).ConfigureAwait(false);
        await WritePatchAsync(stream).ConfigureAwait(false);
        if (end)
        {
            await harness.WriteEndAsync(stream).ConfigureAwait(false);
        }

        await handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
    }

    private static async Task ClientClosesAsync(SessionHarness harness, LateReader handler)
    {
        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        await handler.Cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
        await UntilAsync(() => harness.Server.Holding, "the server holds").ConfigureAwait(false);
    }

    private sealed record Delivery(int Messages, bool Ended, OperationCanceledException? Failure);

    /// <summary>A handler that reads nothing until it is told to.</summary>
    private sealed class LateReader : IOperationHandler
    {
        private readonly TaskCompletionSource _read = New();
        private readonly TaskCompletionSource<Delivery> _delivered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal TaskCompletionSource Entered { get; } = New();

        internal TaskCompletionSource Cancelled { get; } = New();

        internal async Task<Delivery> ReadAsync()
        {
            _read.TrySetResult();
            return await _delivered.Task.WaitAsync(Bound).ConfigureAwait(false);
        }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await using var registration = cancellationToken.Register(() =>
                Cancelled.TrySetResult()
            );
            Entered.TrySetResult();
            await _read.Task.ConfigureAwait(false);

            var messages = 0;
            var ended = false;
            OperationCanceledException? failure = null;
            try
            {
                while (!ended)
                {
                    var raw = await operation
                        .Stream.ReadAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                    if (raw.Length == 0)
                    {
                        break;
                    }

                    ended = raw.Span[0] == (byte)FrameType.End;
                    messages += raw.Span[0] == (byte)FrameType.Message ? 1 : 0;
                }
            }
            catch (OperationCanceledException ex)
            {
                failure = ex;
            }

            _delivered.TrySetResult(new Delivery(messages, ended, failure));
        }

        private static TaskCompletionSource New() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Task<IDuplexStream> OpenBoardAsync(SessionHarness harness) =>
        harness.OpenOperationAsync(
            BoardHub.Key,
            new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))
        );

    private static ValueTask WritePatchAsync(IDuplexStream stream) =>
        stream.WriteAsync(
            FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 1 })),
            CancellationToken.None
        );

    // Waits for a state of the server that has no signal of its own.
    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (!condition())
        {
            Expect.That(!bound.IsCancellationRequested, "timed out: " + what);
            await Task.Delay(TimeSpan.FromMilliseconds(5)).ConfigureAwait(false);
        }
    }

    /// <summary>Holds the judgement of an <c>OPEN</c>, so the call has not started when the session ends.</summary>
    private sealed class HeldAuthorizer : IOpenTransportAuthorizer
    {
        internal bool Allow { get; init; } = true;

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return Allow;
        }
    }

    private sealed class RecordingHandler : IOperationHandler
    {
        internal TaskCompletionSource<(bool Cancelled, bool Ended)> Ran { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            var request = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            var reason = FrameCodec.TryRead(
                request.Span,
                operation.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out _
            );
            Ran.TrySetResult(
                (cancelled, reason == FrameReason.None && frame is { Type: FrameType.End })
            );
        }
    }

    private sealed class CountingHub : IRecordHub
    {
        private int _applied;

        internal bool HoldFirstApply { get; init; }

        internal bool OpenedCancelled { get; private set; }

        internal int Applied => Volatile.Read(ref _applied);

        internal TaskCompletionSource<CancellationToken> FirstApply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string OperationKey => BoardHub.Key;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            OpenedCancelled = cancellationToken.IsCancellationRequested;
            return ValueTask.FromResult(
                RecordOpenResult.Opened(id ?? BoardHub.CreatedId, new byte[] { 1 })
            );
        }

        public async ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            if (HoldFirstApply && FirstApply.TrySetResult(cancellationToken))
            {
                await Release.Task.ConfigureAwait(false);
            }

            Interlocked.Increment(ref _applied);
            return RecordApplyResult.Snapshot(new byte[] { 1 });
        }

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }
}
