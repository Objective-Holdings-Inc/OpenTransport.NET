// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>What a record hub may answer with, and what the session does when it answers with something else.</summary>
internal sealed class RecordHubContractTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// OT-SES-703: a refusal of one client message ends the stream with a <c>PROBLEM</c> of status 400, 403, 409 or 422.
    /// The factory refuses any other status, so a hub cannot end a stream with one the wire does not allow.
    /// </summary>
    [Test]
    [Arguments(400, true)]
    [Arguments(403, true)]
    [Arguments(409, true)]
    [Arguments(422, true)]
    [Arguments(401, false)]
    [Arguments(404, false)]
    [Arguments(413, false)]
    [Arguments(429, false)]
    [Arguments(500, false)]
    [Arguments(503, false)]
    public void OtSes703_ARefusalOfOneMessageHasOneOfTheFourStatuses(int status, bool allowed)
    {
        var problem = ProblemCodes.Create(status, "refused");
        if (allowed)
        {
            var result = RecordApplyResult.Fault(problem);
            Expect.That(
                result.Kind == RecordApplyKind.Fault && ReferenceEquals(result.Problem, problem),
                $"the fault of status {status} was not kept"
            );
            return;
        }

        Expect.Throws<ArgumentOutOfRangeException>(() => RecordApplyResult.Fault(problem));
    }

    /// <summary>
    /// An in-band response or a snapshot is an encoded value, and no encoded value is empty. A hub that answers with
    /// an empty payload broke its contract: the stream ends with <c>PROBLEM</c> 500 <c>internal-error</c>
    /// (OT-SES-410) instead of an empty <c>MESSAGE</c> that costs nothing against the queue.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes410_AnEmptyAnswerOfTheHubIsAnInternalError(bool inBand)
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .ConfigureAwait(false);
        if (inBand)
        {
            hub.InBand = [];
        }
        else
        {
            hub.EmptySnapshot = true;
        }

        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("Plan B", null))
            .ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 500 && body.Title == "internal-error", body.Title);
        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-SES-700: a create the hub refuses (the principal may not create) is <c>PROBLEM</c> 403 <c>forbidden</c>, and
    /// the session stops reading the stream. The role gate has its own test; this is the hub's answer.
    /// </summary>
    [Test]
    public async Task OtSes700_ACreateTheHubRefusesIsForbidden()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack) { AllowCreate = false };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-WIRE-602, OT-SES-101, OT-SES-332: a <c>MESSAGE</c> on a record stream whose length header exceeds the
    /// operation limit is refused with <c>PROBLEM</c> 413 <c>payload-too-large</c> and <c>STOP_SENDING</c> /
    /// <c>RESET</c> <c>too-large</c> on both transports.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes101_ARecordMessageOverTheOperationLimitIsRefusedWithProblem413AndStopSendingTooLarge(
        SessionTransportKind transport
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            recordHubs: [hub]
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .ConfigureAwait(false);

        // Header alone: type MESSAGE (0x11), length 4 MiB + 1.
        await stream
            .WriteAsync(new byte[] { 0x11, 0x80, 0x40, 0x00, 0x01 }, CancellationToken.None)
            .ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"{transport}: got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 413 && body.Title == "payload-too-large", body.Title);
        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        await harness.WaitPeerResetAsync(stream, StreamResetCode.TooLarge).ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-SES-340: an oversized non-<c>MESSAGE</c> frame on a record stream is reset <c>too-large</c> with no
    /// <c>PROBLEM</c>.
    /// </summary>
    [Test]
    public async Task OtSes340_AnOversizedNonMessageFrameOnARecordStreamResetsTooLarge()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .ConfigureAwait(false);

        // Header alone: type OPEN (0x10), length 4 MiB + 1 (over OPEN's 16 KiB limit).
        await stream
            .WriteAsync(new byte[] { 0x10, 0x80, 0x40, 0x00, 0x01 }, CancellationToken.None)
            .ConfigureAwait(false);

        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"expected reset without PROBLEM, got {next?.Type}");
        await harness.WaitPeerResetAsync(stream, StreamResetCode.TooLarge).ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-SES-704: a deletion already queued on the record outbox wins over a later oversized <c>MESSAGE</c>; the
    /// client receives the deletion and <c>END</c>, not a 413 overtaking it.
    /// </summary>
    [Test]
    public async Task OtSes704_AQueuedDeletionWinsOverASubsequentOversizedRecordMessage()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var holdEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var holdRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var oversizedRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var serverSession = new InterceptingDuplexSession(
            pair.Server,
            inner => new InterceptingStream(
                inner,
                holdWriteNumber: 2,
                holdEntered: holdEntered,
                holdRelease: holdRelease.Task,
                oversizedRead: oversizedRead,
                throwOnStopSending: false
            )
        );
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var server = new SessionServer(
            serverSession,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            new ScriptableHandler(),
            [hub]
        );
        server.Start();
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member")
        );
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var stream = await client
            .OpenCallAsync(
                new Open(
                    BoardHub.Key,
                    [new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var initial = await ReadFrameAsync(stream, SessionTransportKind.WebTransport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(initial is { Type: FrameType.Message }, $"initial: {initial?.Type}");

        try
        {
            server.PublishRecordGone(BoardHub.Key, BoardHub.PlanId, hub.Remove(BoardHub.PlanId));
            await holdEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            // Send an oversized MESSAGE while the deletion is already queued/held and the reader is still reading.
            await stream
                .WriteAsync(new byte[] { 0x11, 0x80, 0x40, 0x00, 0x01 }, CancellationToken.None)
                .ConfigureAwait(false);
            await oversizedRead.Task.WaitAsync(Wait).ConfigureAwait(false);
        }
        finally
        {
            holdRelease.TrySetResult();
        }

        var deleted = await ReadFrameAsync(stream, SessionTransportKind.WebTransport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            deleted is { Type: FrameType.Message },
            $"expected deletion MESSAGE, got {deleted?.Type}"
        );
        Expect.That(
            deleted!.Payload.Span.SequenceEqual(LongLivedTests.Deleted(BoardHub.PlanId)),
            "deletion payload mismatch"
        );
        var end = await ReadFrameAsync(stream, SessionTransportKind.WebTransport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"expected END, got {end?.Type}");
    }

    /// <summary>
    /// If <c>StopSendingAsync</c> throws after the record outbox writes <c>PROBLEM</c> 413, the writer still ends
    /// the call and releases its operation slot.
    /// </summary>
    [Test]
    public async Task OtSes101_AFailedStopSendingAfterRecordProblem413StillEndsTheCall()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var serverSession = new InterceptingDuplexSession(
            pair.Server,
            inner => new InterceptingStream(
                inner,
                holdWriteNumber: 0,
                holdEntered: null,
                holdRelease: null,
                oversizedRead: null,
                throwOnStopSending: true
            )
        );
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var server = new SessionServer(
            serverSession,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            new ScriptableHandler(),
            [hub]
        );
        server.Start();
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member")
        );
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var stream = await client
            .OpenCallAsync(
                new Open(
                    BoardHub.Key,
                    [new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var initial = await ReadFrameAsync(stream, SessionTransportKind.WebTransport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(initial is { Type: FrameType.Message }, $"initial: {initial?.Type}");

        await stream
            .WriteAsync(new byte[] { 0x11, 0x80, 0x40, 0x00, 0x01 }, CancellationToken.None)
            .ConfigureAwait(false);

        var problemFrame = await ReadFrameAsync(stream, SessionTransportKind.WebTransport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(problemFrame is { Type: FrameType.Problem }, $"got {problemFrame?.Type}");
        Expect.That(
            ProtocolCodec.ReadProblem(
                SessionCodecKind.MessagePack,
                problemFrame!.Payload.Span,
                out var problem
            ) == OpenTransport.Serialization.WireReason.None
                && problem is { Status: 413, Title: "payload-too-large" },
            $"problem {problem?.Status} {problem?.Title}"
        );

        var deadline = DateTime.UtcNow + Wait;
        while (server.OpenOperations > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        Expect.That(
            server.OpenOperations == 0,
            $"call stayed open after StopSendingAsync threw ({server.OpenOperations})"
        );
    }

    private static async Task<SessionFrame?> ReadFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        Expect.That(
            reason == FrameReason.None && frame is not null && consumed == raw.Length,
            $"bad frame {reason}"
        );
        return frame;
    }

    private sealed class InterceptingDuplexSession(
        IDuplexSession inner,
        Func<IDuplexStream, IDuplexStream> wrap
    ) : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IDuplexStream Control => inner.Control;
        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return wrap(stream);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class InterceptingStream(
        IDuplexStream inner,
        int holdWriteNumber,
        TaskCompletionSource? holdEntered,
        Task? holdRelease,
        TaskCompletionSource? oversizedRead,
        bool throwOnStopSending
    ) : IDuplexStream
    {
        private int _writes;

        public StreamResetCode? PeerReset => inner.PeerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (holdWriteNumber > 0 && Interlocked.Increment(ref _writes) == holdWriteNumber)
            {
                holdEntered?.TrySetResult();
                if (holdRelease is not null)
                {
                    await holdRelease.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            var frame = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (
                oversizedRead is not null
                && frame.Length == 5
                && frame.Span[0] == (byte)FrameType.Message
            )
            {
                oversizedRead.TrySetResult();
            }

            return frame;
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) =>
            throwOnStopSending
                ? ValueTask.FromException(new InvalidOperationException("stop-sending failed"))
                : inner.StopSendingAsync(code, cancellationToken);
    }
}
