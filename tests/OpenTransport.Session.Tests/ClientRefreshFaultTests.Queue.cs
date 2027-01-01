// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// The client's REFRESH entries (OT-SES-262): a caller that cancels while the write is blocked, a server that never
// answers, an answer that comes before the write has begun, and the wait of the timer.
internal sealed partial class ClientRefreshFaultTests
{
    private static readonly TimeSpan QueueWait = TimeSpan.FromSeconds(2);

    // A short wait for something that must not happen. When the code is wrong it happens at once.

    private static SessionClient NewClient(
        IDuplexSession transport,
        ManualTimeProvider time,
        bool autoRefresh,
        out Func<int> tokensIssued,
        List<bool>? forced = null
    )
    {
        var calls = 0;
        tokensIssued = () => Volatile.Read(ref calls);
        return new SessionClient(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = autoRefresh,
            },
            (force, _) =>
            {
                if (forced is not null)
                {
                    lock (forced)
                    {
                        forced.Add(force);
                    }
                }

                return new ValueTask<string?>("member-" + Interlocked.Increment(ref calls));
            }
        );
    }

    /// <summary>
    /// The REFRESH write is blocked (a peer that keeps the connection alive and takes no data on the control stream):
    /// the caller's token ends its wait. The write goes on, and the gate stays held until it ends, so no second REFRESH
    /// is written meanwhile (#133). A write that began and then fails ends the session.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task ACallerThatCancelsWhileTheRefreshWriteIsBlockedReturnsAndTheGateStaysHeld()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );

        // HELLO and AUTHENTICATE are the first two control writes; the third is the REFRESH.
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        await using var client = NewClient(transport, time, autoRefresh: false, out var issued);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        using var cancel = new CancellationTokenSource();
        var first = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        await transport.Holding.WaitAsync(QueueWait).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await first.AsTaskAssertCanceledAsync().ConfigureAwait(false);
        Expect.That(first.IsCanceled, $"the call ended {first.Status}");

        // The write is still blocked, so the gate is held: the second call is not let in, fetches no token and writes
        // nothing.
        var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        Expect.That(!second.IsCompleted, "the second call did not wait for the write");

        // The write fails after it began: the control stream's framing is unknown, so the session ends (going-away) and the
        // second call is told so. No second REFRESH was written.
        transport.FailHeldWrite();
        var ended = await Catch(second).ConfigureAwait(false);
        Expect.That(
            ended is SessionClosedException { CloseCode: SessionCloseCode.GoingAway },
            $"the second call ended with {D(ended)}"
        );

        // The handshake fetched a token and the first call one: the second call, held out by the gate, fetched none.
        Expect.That(issued() == 2, $"tokens issued {issued()}");
        Expect.That(
            pair.Client.CloseCode is null || pair.Client.CloseCode == SessionCloseCode.GoingAway,
            $"closed {pair.Client.CloseCode}"
        );
    }

    /// <summary>
    /// A server that never answers: a caller that cancels leaves its REFRESH due an answer, and the next calls wait for
    /// that answer instead of writing another one, so the queue does not grow with the calls (#170). Every REFRESH
    /// fetches a token, so the count of tokens issued is the count of REFRESH frames written.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task ACallWhileARefreshIsUnansweredWaitsForItAndWritesNoSecondRefresh()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = NewClient(pair.Client, time, autoRefresh: false, out var issued);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        using var cancel = new CancellationTokenSource();
        var first = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await cancel.CancelAsync().ConfigureAwait(false);
        await first.AsTaskAssertCanceledAsync().ConfigureAwait(false);

        // Callers come and go while no answer arrives; each waits for the one REFRESH and fetches no token.
        for (var i = 0; i < 3; i++)
        {
            var parked = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            client.OnWaitingForOutstandingRefresh = () => parked.TrySetResult();
            using var again = new CancellationTokenSource();
            var call = client.RefreshAuthenticationAsync(again.Token).AsTask();
            await parked.Task.WaitAsync(QueueWait).ConfigureAwait(false);
            await again.CancelAsync().ConfigureAwait(false);
            await call.AsTaskAssertCanceledAsync().ConfigureAwait(false);
        }

        var lastParked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        client.OnWaitingForOutstandingRefresh = () => lastParked.TrySetResult();
        var last = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await lastParked.Task.WaitAsync(QueueWait).ConfigureAwait(false);
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        var lifetime = await last.WaitAsync(QueueWait).ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");

        // A call after the answer writes its own REFRESH.
        var next = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var resent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(resent.Type == FrameType.Refresh, $"got {resent.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        _ = await next.WaitAsync(QueueWait).ConfigureAwait(false);

        // The handshake, the first REFRESH and the one after the answer: three tokens, so no other REFRESH was written.
        Expect.That(issued() == 3, $"tokens issued {issued()}");
    }

    /// <summary>
    /// A call that waits for the unanswered REFRESH is told what its answer says: a refusal reaches it, and the force of
    /// a stale credential (409) is honoured by the next call (#170).
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task ACallThatWaitsForAnUnansweredRefreshIsToldItsRefusalAndTheNextOneForcesANewToken()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var forced = new List<bool>();
        await using var client = NewClient(
            pair.Client,
            time,
            autoRefresh: false,
            out var issued,
            forced
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        using var cancel = new CancellationTokenSource();
        var first = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await first.AsTaskAssertCanceledAsync().ConfigureAwait(false);

        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnWaitingForOutstandingRefresh = () => parked.TrySetResult();
        var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await parked.Task.WaitAsync(QueueWait).ConfigureAwait(false);
        await WriteServerControlAsync(
                pair,
                FrameType.Problem,
                (c, o) => ProtocolCodec.WriteProblem(c, o, ProblemCodes.StaleCredential)
            )
            .ConfigureAwait(false);
        var refused = await Catch(second).ConfigureAwait(false);
        Expect.That(
            refused is InvalidOperationException and not SessionClosedException,
            $"the waiting call ended with {D(refused)}"
        );
        Expect.That(issued() == 2, $"tokens issued {issued()}");

        // The 409 asks for a new token: the provider is told to force one.
        var third = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var resent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(resent.Type == FrameType.Refresh, $"got {resent.Type}");
        lock (forced)
        {
            Expect.That(forced[^1], "the next token was not forced after a stale credential");
        }

        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        _ = await third.WaitAsync(QueueWait).ConfigureAwait(false);
    }

    /// <summary>The session ends while a call waits for the unanswered REFRESH: the call is told so (#170).</summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task ACallThatWaitsForAnUnansweredRefreshIsToldWhenTheSessionEnds()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = NewClient(pair.Client, time, autoRefresh: false, out _);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        using var cancel = new CancellationTokenSource();
        var first = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await first.AsTaskAssertCanceledAsync().ConfigureAwait(false);

        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnWaitingForOutstandingRefresh = () => parked.TrySetResult();
        var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await parked.Task.WaitAsync(QueueWait).ConfigureAwait(false);
        await client.CloseAsync().ConfigureAwait(false);
        var ended = await Catch(second).ConfigureAwait(false);
        Expect.That(ended is SessionClosedException, $"the waiting call ended with {D(ended)}");
    }

    /// <summary>
    /// A <c>REFRESHED</c> that is read before the write of the REFRESH has begun answers nothing: the client closes
    /// <c>protocol-violation</c> (OT-SES-262) and does not credit it to the queued entry (#171).
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task AnAnswerReadBeforeTheRefreshWriteHasBegunIsRefusedAsFrameOrder(bool problem)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = NewClient(pair.Client, time, autoRefresh: false, out _);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        client.BeforeRefreshWrite = () =>
        {
            // The entry is queued and its write has not begun: the server sends an answer to nothing.
            WriteServerControlAsync(
                    pair,
                    problem ? FrameType.Problem : FrameType.Refreshed,
                    problem
                        ? (c, o) => ProtocolCodec.WriteProblem(c, o, ProblemCodes.StaleCredential)
                        : (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
                )
                .GetAwaiter()
                .GetResult();
            pair.Client.WhenClosed.WaitAsync(QueueWait).GetAwaiter().GetResult();
        };

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        Exception? ended = null;
        try
        {
            _ = await refresh.WaitAsync(QueueWait).ConfigureAwait(false);
        }
        catch (SessionClosedException ex)
        {
            ended = ex;
        }

        Expect.That(ended is not null, "the refresh took the answer that answered nothing");
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"closed {pair.Client.CloseCode}"
        );
    }

    /// <summary>
    /// The refresh timer that fires before its due time re-arms for the time that is left, rounded up to a whole
    /// millisecond: a system timer takes whole milliseconds, and a wait of 0.4 ms would be a timer of 0 ms that fires
    /// at once and arms again until the clock passes the due time (#189).
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task AnEarlyFireOfTheRefreshTimerArmsOneTimerOfAWholeMillisecondAndDoesNotSpin()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = NewClient(pair.Client, time, autoRefresh: true, out _);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        // The schedule of OT-SES-258 for 300 s is 150 s.
        time.TimerEarliness = TimeSpan.FromMilliseconds(0.5);
        time.Advance(TimeSpan.FromSeconds(150) - TimeSpan.FromMilliseconds(0.4));
        var created = time.TimersCreated;
        time.Advance(TimeSpan.Zero);
        Expect.That(time.TimersCreated == created, "the timer armed again with no time passed");
        time.Advance(TimeSpan.FromMilliseconds(0.1));
        Expect.That(time.TimersCreated == created, "the timer armed again early");

        // The wall clock reaches the due time and the refresh starts.
        time.Advance(TimeSpan.FromMilliseconds(0.5));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        // OT-SES-945 arms one ControlStreamWriteSeconds timer when the automatic REFRESH write starts; that is not a
        // spin of the early-fire re-arm path above.
        Expect.That(
            time.TimersCreated == created + 1,
            $"early fire spun or write deadline missing: created={created} now={time.TimersCreated}"
        );
    }
}

internal static class RefreshTaskExtensions
{
    internal static async Task AsTaskAssertCanceledAsync(this Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidOperationException("the call did not end cancelled");
    }
}
