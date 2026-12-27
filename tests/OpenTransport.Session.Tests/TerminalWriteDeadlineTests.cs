using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-944: the terminal frame a server writes on an operation stream, itself or for a handler, has one deadline, the
/// option <c>terminalWriteDeadline</c> (default five seconds, greater than zero, at most thirty). When it passes before the
/// transport took the frame, the stream is reset <c>internal-error</c> and nothing more is written on it.
/// </summary>
internal sealed class TerminalWriteDeadlineTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    [Test]
    public void OtSes944_TheDefaultIsFiveSeconds()
    {
        Expect.That(
            new SessionOptions().TerminalWriteDeadline == TimeSpan.FromSeconds(5),
            $"{new SessionOptions().TerminalWriteDeadline}"
        );
    }

    [Test]
    [Arguments(1)]
    [Arguments(5000)]
    [Arguments(30000)]
    public void OtSes944_AValueAboveZeroAndUpToThirtySecondsIsAccepted(int milliseconds)
    {
        new SessionOptions
        {
            TerminalWriteDeadline = TimeSpan.FromMilliseconds(milliseconds),
        }.Validate();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(30001)]
    [Arguments(int.MaxValue)]
    public void OtSes944_AValueOutsideTheRangeIsRefusedBeforeServe(int milliseconds)
    {
        var options = new SessionOptions
        {
            TerminalWriteDeadline = TimeSpan.FromMilliseconds(milliseconds),
        };
        Expect.Throws<ArgumentOutOfRangeException>(options.Validate);
        var pair = new MemoryDuplexPair();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new SessionServer(pair.Server, options, new FixtureValidator(), new DeskCatalog())
        );
    }

    /// <summary>
    /// A handler's <c>END</c> that the transport does not take is cut off at the deadline, not before: the stream is reset
    /// <c>internal-error</c>, the write fails and the session stays up (scenario
    /// <c>session.json::terminal-write-deadline-*</c> and the rule's reset).
    /// </summary>
    [Test]
    [Arguments(5)]
    [Arguments(30)]
    public async Task OtSes944_ATerminalFrameTheTransportDoesNotTakeIsResetAtTheDeadline(
        int seconds
    )
    {
        var handler = new EndHandler();
        var deadline = TimeSpan.FromSeconds(seconds);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            terminalWriteDeadline: deadline
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Time.Advance(deadline - TimeSpan.FromMilliseconds(1));
        Expect.That(stream.PeerReset is null, "the stream was reset before the deadline");
        harness.Time.Advance(TimeSpan.FromMilliseconds(1));

        await harness
            .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        var failure = await handler.Outcome.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(failure is OperationCanceledException, $"the write ended with {failure}");
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    private static async Task ExpectResetAtTheDeadlineAsync(
        SessionHarness harness,
        IDuplexStream stream,
        TimeSpan deadline
    )
    {
        harness.Time.Advance(deadline - TimeSpan.FromMilliseconds(1));
        Expect.That(stream.PeerReset is null, "the stream was reset before the deadline");
        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness
            .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The refusal of an <c>OPEN</c> (a PROBLEM the session writes before any call exists) has the deadline too.</summary>
    [Test]
    public async Task OtSes944_ARefusalThatThePeerDoesNotReadIsResetAtTheDeadline()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await harness.OpenOperationAsync("v1/does/not/exist").ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    /// <summary>The 500 after a handler that failed, and the ending of a handler that returned, have the deadline.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes944_TheEndingTheSessionWritesItselfIsResetAtTheDeadline(
        bool handlerFails
    )
    {
        var handler = new SessionEndsHandler(handlerFails);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);

        // The session serves the next call: nothing is left held by the reset stream.
        var next = await harness.OpenGetAsync().ConfigureAwait(false);
        var frame = await harness.ReadStreamAsync(next).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
    }

    /// <summary>The wait for the writer of the stream counts: an <c>END</c> that waits behind a held write is cut off as well.</summary>
    [Test]
    public async Task OtSes944_TheWaitForTheWriterOfTheStreamCountsAgainstTheDeadline()
    {
        var handler = new WaitsBehindWriteHandler();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await handler.EndStarted.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        var failure = await handler.Outcome.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(failure is OperationCanceledException, $"the END ended with {failure}");
    }

    /// <summary>
    /// The 404 that refuses the open of a record the peer does not read is reset <c>internal-error</c> at the deadline, and
    /// nothing is revealed (scenario <c>record-open-refusal-the-peer-never-reads-resets-internal-error</c>).
    /// </summary>
    [Test]
    public async Task OtSes944_TheRefusalOfARecordOpenThePeerDoesNotReadIsResetAtTheDeadline()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, Guid.NewGuid())
            .ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    private const string ItemsHub = "v1/items";

    private const string ItemsClient = "v1/items/client";

    private static ValueTask<ClientPushResult> PushAsync(SessionHarness harness) =>
        harness.Server.PushAsync(
            "v1/items/notify",
            (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
            CancellationToken.None
        );

    private static async Task<IDuplexStream> OpenReadyChannelAsync(SessionHarness harness)
    {
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "ready");
        return stream;
    }

    /// <summary>
    /// The PROBLEM 503 of a client channel whose queue reached its limit has the deadline counted from that moment, though
    /// the writer is stuck on an earlier call the peer does not read (OT-SES-613, OT-SES-944).
    /// </summary>
    [Test]
    public async Task OtSes944_TheClientTooSlowEndingIsCountedFromTheMomentTheQueueIsFull()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness).ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var queued = 0;
        ClientPushResult last;
        do
        {
            last = await PushAsync(harness).ConfigureAwait(false);
            queued++;
        } while (
            last == ClientPushResult.Queued && queued <= SessionLimits.ClientChannelQueueCalls
        );
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    /// <summary>The <c>END</c> of a channel whose hub ended has the deadline from the end of the hub, behind a held call.</summary>
    [Test]
    public async Task OtSes944_TheEndOfAChannelWhoseHubEndedIsCountedFromTheEndOfTheHub()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyChannelAsync(harness).ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        Expect.That(
            await PushAsync(harness).ConfigureAwait(false) == ClientPushResult.Queued,
            "queued"
        );
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        harness.Server.EndClientChannel(ItemsHub);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    /// <summary>The <c>END</c> after a deleted record has the deadline from the decision, behind a held record message.</summary>
    [Test]
    public async Task OtSes944_TheEndAfterADeletedRecordIsCountedFromTheDeletion()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        harness.Server.PublishRecordGone(
            BoardHub.Key,
            BoardHub.PlanId,
            hub.Remove(BoardHub.PlanId)
        );

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
    }

    /// <summary>An <c>END</c> a handler writes through the raw stream is a terminal frame like any other.</summary>
    [Test]
    public async Task OtSes944_ARawEndOfAHandlerIsResetAtTheDeadline()
    {
        var handler = new RawEndHandler();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldNextOperationWrite = Signal();
        harness.HeldOperationWriteEntered = Signal();
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.HeldOperationWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await ExpectResetAtTheDeadlineAsync(harness, stream, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        var failure = await handler.Outcome.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(failure is OperationCanceledException, $"the raw END ended with {failure}");
    }

    private sealed class RawEndHandler : IOperationHandler
    {
        internal TaskCompletionSource<Exception?> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await operation
                    .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                    .ConfigureAwait(false);
                Outcome.TrySetResult(null);
            }
            catch (OperationCanceledException ex)
            {
                Outcome.TrySetResult(ex);
            }
        }
    }

    private sealed class SessionEndsHandler(bool fails) : IOperationHandler
    {
        private int _calls;

        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            // The first call is the one whose ending is held; the second is served as a plain refusal of the handler.
            if (Interlocked.Increment(ref _calls) == 1 && fails)
            {
                throw new InvalidOperationException("the handler failed");
            }

            if (Volatile.Read(ref _calls) > 1)
            {
                return operation.WriteProblemAsync(ProblemCodes.InvalidData, cancellationToken);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class WaitsBehindWriteHandler : IOperationHandler
    {
        internal TaskCompletionSource EndStarted { get; } = Signal();

        internal TaskCompletionSource<Exception?> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            // The response is held by the transport and holds the writer of the stream; the END waits behind it.
            var response = operation
                .WriteMessageAsync(new byte[] { 0xC0 }, cancellationToken)
                .AsTask();
            var end = operation.WriteEndAsync(cancellationToken).AsTask();
            EndStarted.TrySetResult();
            try
            {
                await end.ConfigureAwait(false);
                Outcome.TrySetResult(null);
            }
            catch (OperationCanceledException ex)
            {
                Outcome.TrySetResult(ex);
            }

            try
            {
                await response.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The held response was released by the reset.
            }
        }
    }

    private sealed class EndHandler : IOperationHandler
    {
        internal TaskCompletionSource<Exception?> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
                Outcome.TrySetResult(null);
            }
            catch (OperationCanceledException ex)
            {
                Outcome.TrySetResult(ex);
            }
        }
    }
}
