// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-262: after <c>AUTHENTICATED</c> the control stream carries <c>REFRESHED</c> and a <c>PROBLEM</c> only as the
/// answer to a <c>REFRESH</c> the client has sent and not yet read the answer to. A client that reads either frame
/// otherwise refuses it (<c>frame-order</c>), closes <c>protocol-violation</c> and acts on nothing. The server side is
/// written by hand: a real server never sends these frames.
/// </summary>
internal sealed partial class ClientRefreshFaultTests
{
    private static readonly TimeSpan UnsolicitedBound = TimeSpan.FromSeconds(10);

    // refresh.json::client-unsolicited-refreshed
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_AClientThatSentNoRefreshRefusesARefreshed(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);

        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);

        await ExpectRefusedAsync(pair, client, events, TimeSpan.FromHours(1)).ConfigureAwait(false);
    }

    // refresh.json::client-unsolicited-control-problem
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_AClientThatSentNoRefreshRefusesAControlProblem(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);

        await WriteProblemAsync(pair).ConfigureAwait(false);

        await ExpectRefusedAsync(pair, client, events, TimeSpan.FromHours(1)).ConfigureAwait(false);
    }

    // refresh.json::client-refreshed-on-anonymous-session
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_AnAnonymousClientRefusesARefreshed(SessionTransportKind transport)
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: true);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);

        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);

        await ExpectRefusedAsync(pair, client, events, TimeSpan.FromHours(1)).ConfigureAwait(false);
    }

    // refresh.json::client-second-refreshed-after-the-answer
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ASecondRefreshedAfterTheAnswerIsRefused(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);
        var answered = await refresh.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(answered == TimeSpan.FromSeconds(300), $"{answered}");
        Expect.That(events.Refreshed == 1, $"refreshed events {events.Refreshed}");

        await WriteRefreshedAsync(pair, 600_000_000).ConfigureAwait(false);

        await pair.Client.WhenClosed.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"{pair.Client.CloseCode}"
        );
        Expect.That(
            client.Lifetime == TimeSpan.FromSeconds(300),
            $"the second REFRESHED replaced the lifetime: {client.Lifetime}"
        );
        Expect.That(events.Refreshed == 1, $"refreshed events {events.Refreshed}");
        Expect.That(events.Failed == 0, $"failed events {events.Failed}");
    }

    // refresh.json::client-refreshed-after-a-refused-refresh
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ARefreshedAfterTheProblemThatAnsweredARefreshIsRefused(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteProblemAsync(pair).ConfigureAwait(false);
        var refused = await Catch(refresh).ConfigureAwait(false);
        Expect.That(refused is InvalidOperationException, $"the refresh ended with {refused}");
        Expect.That(events.Failed == 1, $"failed events {events.Failed}");

        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);

        await pair.Client.WhenClosed.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"{pair.Client.CloseCode}"
        );
        Expect.That(
            client.Lifetime == TimeSpan.FromHours(1),
            $"the REFRESHED replaced the lifetime: {client.Lifetime}"
        );
        Expect.That(events.Refreshed == 0, $"refreshed events {events.Refreshed}");
    }

    // A cancel does not end the wait for the answer (OT-SES-262): the answer of a REFRESH whose caller stopped waiting is
    // still due, and it is the only one: a second frame is unsolicited.
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ACallerThatCancelsAfterTheSendLeavesTheAnswerDue(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();
        var refresh = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await cancel.CancelAsync().ConfigureAwait(false);
        var ended = await Catch(refresh).ConfigureAwait(false);
        Expect.That(ended is OperationCanceledException, $"the refresh ended with {ended}");

        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);
        await events.FirstRefreshed.Task.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(pair.Client.CloseCode is null, $"closed {pair.Client.CloseCode}");
        Expect.That(client.Lifetime == TimeSpan.FromSeconds(300), $"{client.Lifetime}");

        await WriteRefreshedAsync(pair, 600_000_000).ConfigureAwait(false);
        await pair.Client.WhenClosed.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"{pair.Client.CloseCode}"
        );
        Expect.That(events.Refreshed == 1, $"refreshed events {events.Refreshed}");
    }

    // The answer of a REFRESH whose caller stopped waiting is that REFRESH's. A call that comes while it is still due its
    // answer waits for it and writes no second REFRESH (a token the server judged is the answer to that token), and the
    // call after the answer writes its own: its answer is not the one before (OT-SES-262).
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ACallWhileACancelledRefreshIsUnansweredWaitsForItsAnswerAndTheNextOneWritesItsOwn(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        await using var client = UnsolicitedClient(pair, anonymous: false);
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();
        var first = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        var sentFirst = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sentFirst.Type == FrameType.Refresh, $"got {sentFirst.Type}");
        await cancel.CancelAsync().ConfigureAwait(false);
        var cancelled = await Catch(first).ConfigureAwait(false);
        Expect.That(cancelled is OperationCanceledException, $"the refresh ended with {cancelled}");

        // The second call waits for the answer of the first REFRESH and writes none of its own (the next frame the
        // server reads is the third call's, below).
        var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);
        await events.FirstRefreshed.Task.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        var lifetime = await second.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");

        // The next call writes its own REFRESH, and the server refuses it: the answer before was not this one's.
        var third = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sentThird = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sentThird.Type == FrameType.Refresh, $"got {sentThird.Type}");
        await WriteProblemAsync(pair).ConfigureAwait(false);
        var ended = await Catch(third).ConfigureAwait(false);
        Expect.That(
            ended is InvalidOperationException,
            $"the third refresh ended with {ended?.GetType().Name ?? "success"}"
        );
        Expect.That(events.Failed == 1, $"failed events {events.Failed}");
        Expect.That(pair.Client.CloseCode is null, $"closed {pair.Client.CloseCode}");
    }

    // A caller that cancels while the REFRESH is still being written must not leave the count below zero, which would
    // let every later REFRESHED and control PROBLEM through (OT-SES-262). The write follows the session, not the caller.
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ACallerThatCancelsWhileTheRefreshIsWrittenDoesNotOpenTheDoor(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        var gate = new ControlWriteGateSession(pair.Client);
        await using var client = new SessionClient(
            gate,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        var events = Watch(client);
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.HoldWrites = hold;
        gate.WriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var cancel = new CancellationTokenSource();
        var refresh = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        await gate.WriteEntered.Task.WaitAsync(UnsolicitedBound).ConfigureAwait(false);

        // The REFRESH is in flight, so the first answer-shaped frame is taken for its answer. The caller then stops
        // waiting; the write that was already started goes on.
        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);
        await events.FirstRefreshed.Task.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        gate.HoldWrites = null;
        hold.SetResult();
        _ = await Catch(refresh).ConfigureAwait(false);
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");

        await WriteRefreshedAsync(pair, 600_000_000).ConfigureAwait(false);
        await pair.Client.WhenClosed.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"{pair.Client.CloseCode}"
        );
        Expect.That(events.Refreshed == 1, $"refreshed events {events.Refreshed}");
    }

    // The write of a REFRESH follows the session, not the caller: a caller that waits for it while the session ends is
    // told the end of the session (OT-SES-262). A caller that cancels is told its own cancellation at once.
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes262_ACallerWaitingForTheRefreshWriteIsToldTheSessionEnded(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        var gate = new ControlWriteGateSession(pair.Client);
        await using var client = new SessionClient(
            gate,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.HoldWrites = hold;
        gate.WriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var cancel = new CancellationTokenSource();
        var refresh = client.RefreshAuthenticationAsync(cancel.Token).AsTask();
        await gate.WriteEntered.Task.WaitAsync(UnsolicitedBound).ConfigureAwait(false);

        await client.CloseAsync().ConfigureAwait(false);

        var ended = await Catch(refresh).ConfigureAwait(false);
        Expect.That(
            ended is SessionClosedException,
            $"the refresh ended with {ended?.GetType().Name ?? "success"}"
        );
    }

    // A token that was fetched and never sent (the caller cancelled first) is not "sent twice" when the source returns
    // it again (OT-SES-258).
    [Test]
    public async Task OtSes258_ATokenThatWasNeverSentIsNotRefusedAsSentTwice()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    await cancel.CancelAsync().ConfigureAwait(false);
                }

                return calls == 1 ? "first" : "second";
            }
        );
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);
        var cancelled = await Catch(client.RefreshAuthenticationAsync(cancel.Token).AsTask())
            .ConfigureAwait(false);
        Expect.That(cancelled is OperationCanceledException, $"the refresh ended with {cancelled}");

        var retry = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteRefreshedAsync(pair, 300_000_000).ConfigureAwait(false);
        var lifetime = await retry.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
    }

    private static SessionClient UnsolicitedClient(MemoryDuplexPair pair, bool anonymous) =>
        new(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            anonymous ? null : (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );

    private static ClientEvents Watch(SessionClient client)
    {
        var events = new ClientEvents();
        client.AuthenticationRefreshed += _ =>
        {
            Interlocked.Increment(ref events.RefreshedCount);
            events.FirstRefreshed.TrySetResult();
        };
        client.AuthenticationRefreshFailed += _ => Interlocked.Increment(ref events.FailedCount);
        return events;
    }

    // The client closed protocol-violation and acted on nothing: no lifetime replaced, no event raised.
    private static async Task ExpectRefusedAsync(
        MemoryDuplexPair pair,
        SessionClient client,
        ClientEvents events,
        TimeSpan lifetime
    )
    {
        await pair.Client.WhenClosed.WaitAsync(UnsolicitedBound).ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"{pair.Client.CloseCode}"
        );
        Expect.That(
            client.Lifetime == lifetime,
            $"the frame replaced the lifetime: {client.Lifetime}"
        );
        Expect.That(events.Refreshed == 0, $"refreshed events {events.Refreshed}");
        Expect.That(events.Failed == 0, $"failed events {events.Failed}");
    }

    private static Task WriteRefreshedAsync(MemoryDuplexPair pair, long expiresInMicroseconds) =>
        WriteServerControlAsync(
            pair,
            FrameType.Refreshed,
            (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(expiresInMicroseconds))
        );

    private static Task WriteProblemAsync(MemoryDuplexPair pair) =>
        WriteServerControlAsync(
            pair,
            FrameType.Problem,
            (c, o) => ProtocolCodec.WriteProblem(c, o, ProblemCodes.StaleCredential)
        );

    private sealed class ClientEvents
    {
        internal int RefreshedCount;

        internal TaskCompletionSource FirstRefreshed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int FailedCount;

        internal int Refreshed => Volatile.Read(ref RefreshedCount);

        internal int Failed => Volatile.Read(ref FailedCount);
    }
}
