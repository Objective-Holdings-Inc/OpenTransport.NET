using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-353, OT-SES-354: the server charges every <c>MESSAGE</c> a client sends and the payload of every <c>OPEN</c> from
/// its bytes, before it is decoded and judged: the payload plus 64 bytes for each value the walk counts, in place of the
/// charge of the frame. The charge lasts until the call reads again, writes its <c>PROBLEM</c> or ends, or, when the call
/// keeps the message, until the call ends; one that passes the budget closes the session <c>overloaded</c> with no
/// <c>PROBLEM</c>.
/// </summary>
internal sealed class RequestChargeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    // A record and its one member: the walk counts two values, so the charge is 2 + 2 x 64 bytes.
    private static readonly byte[] Small = [0x91, 0x01];

    private const int SmallCharge = 2 + (2 * 64);

    /// <summary>Reads the frames of its call one at a time, as the test lets it, and optionally keeps the first message.</summary>
    private sealed class SteppedReader(bool keepFirst) : IOperationHandler
    {
        private readonly List<TaskCompletionSource> _steps = [];
        private readonly List<TaskCompletionSource> _read = [];

        internal int Reads { get; private set; }

        internal bool? Kept { get; private set; }

        internal Task ReadFrame(int index) => Entry(_read, index).Task;

        internal void Step(int index) => Entry(_steps, index).TrySetResult();

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            for (var i = 0; i < 3; i++)
            {
                await Entry(_steps, i).Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                Reads++;
                if (i == 0 && keepFirst)
                {
                    Kept = operation.TryRetain(SmallCharge);
                }

                Entry(_read, i).TrySetResult();
                if (raw.Length == 0 || raw.Span.SequenceEqual(FrameBytes.Encode(SessionFrame.End)))
                {
                    break;
                }
            }

            if (keepFirst)
            {
                // The call that keeps a message stays open until the test lets it end.
                await Entry(_steps, 9).Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
        }

        private TaskCompletionSource Entry(List<TaskCompletionSource> list, int index)
        {
            lock (list)
            {
                while (list.Count <= index)
                {
                    list.Add(
                        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    );
                }

                return list[index];
            }
        }
    }

    [Test]
    public async Task OtSes353_AMessageIsChargedFromItsBytesWhenTheCallReadsItAndReleasedWhenItReadsAgain()
    {
        var handler = new SteppedReader(keepFirst: false);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, Small).ConfigureAwait(false);

        handler.Step(0);
        await handler.ReadFrame(0).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before + SmallCharge,
            $"held {harness.Server.QueuedBytes - before}, expected {SmallCharge}"
        );

        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        handler.Step(1);
        await handler.ReadFrame(1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes - before} after the next read"
        );
    }

    [Test]
    public async Task OtSes353_AMessageTheCallKeepsHasItsChargeAdoptedAndHeldUntilTheCallEnds()
    {
        var handler = new SteppedReader(keepFirst: true);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, Small).ConfigureAwait(false);

        handler.Step(0);
        await handler.ReadFrame(0).WaitAsync(Wait).ConfigureAwait(false);

        // The charge of the read is the charge of the kept message: it is not charged twice.
        Expect.That(handler.Kept == true, "the call could not keep the message");
        Expect.That(
            harness.Server.QueuedBytes == before + SmallCharge,
            $"held {harness.Server.QueuedBytes - before}, expected {SmallCharge}"
        );

        // The call reads again: what it kept stays charged.
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        handler.Step(1);
        await handler.ReadFrame(1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before + SmallCharge,
            $"held {harness.Server.QueuedBytes - before} after the next read, expected {SmallCharge}"
        );

        // The call ends: the charge goes.
        handler.Step(9);
        _ = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes - before} after the call"
        );
    }

    [Test]
    public async Task OtSes353_AMessageWhoseChargePassesTheBudgetClosesOverloadedBeforeTheCallSeesIt()
    {
        var handler = new SteppedReader(keepFirst: false);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        // A record of an array of 60 ones and a text: 66 bytes and 63 values, so 66 + 63 x 64 = 4,098 bytes, two over a
        // budget of 4,096, whatever the value is (it would be refused: an array where a uuid is expected).
        await WriteMessageAsync(stream, RecordOfOnes(60)).ConfigureAwait(false);
        handler.Step(0);

        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        Expect.That(handler.Reads == 0, "the call read the message");
    }

    [Test]
    public async Task OtSes353_AMessageThatFitsTheBudgetIsChargedAndTheSessionGoesOn()
    {
        var handler = new SteppedReader(keepFirst: false);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        // 59 ones: 65 + 62 x 64 = 4,033 bytes, within the budget of 4,096.
        await WriteMessageAsync(stream, RecordOfOnes(59)).ConfigureAwait(false);
        handler.Step(0);
        await handler.ReadFrame(0).WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            harness.Server.QueuedBytes == before + 4033,
            $"held {harness.Server.QueuedBytes - before}, expected 4033"
        );
        Expect.That(harness.Server.CloseCode is null, $"closed {harness.Server.CloseCode}");
    }

    [Test]
    public async Task OtSes353_TheChargeOfAMessageIsReleasedBeforeItsProblemIsQueued()
    {
        // The call reads the message, and the test sees it charged; the call then answers with a PROBLEM, whose write is
        // held where the test sees it: what the message was charged is gone by then, so the answer of 400 never makes the
        // server hold both (OT-SES-353).
        var handler = new ProblemAfterRead();
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HoldNextOperationWrite = hold;
        harness.HeldOperationWriteEntered = entered;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, RecordOfOnes(59)).ConfigureAwait(false);

        await handler.Read.Task.WaitAsync(Wait).ConfigureAwait(false);
        var charged = harness.Server.QueuedBytes - before;
        handler.Answer.TrySetResult();
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var held = harness.Server.QueuedBytes - before;
        hold.SetResult();
        Expect.That(
            charged == 4033,
            $"{charged} bytes were charged for the message, expected 4033"
        );
        Expect.That(
            held == 0,
            $"{held} bytes of the message were still charged when the PROBLEM was written"
        );
    }

    private sealed class ProblemAfterRead : IOperationHandler
    {
        internal TaskCompletionSource Read { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            Read.TrySetResult();
            await Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await operation
                .WriteProblemAsync(
                    ProblemCodes.Create(400, "invalid-data", "wrong-type"),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes353_APROBLEMOnAFrameTheCallDidNotKeepLeavesWhatItKeptCharged()
    {
        // The call keeps its first message and then reads a MESSAGE whose header is over its limit, which it answers with
        // a PROBLEM 413. Only the frame that is refused is released: the message kept before it is still charged while the
        // PROBLEM is queued.
        var handler = new KeepThenOversize();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HoldNextOperationWrite = hold;
        harness.HeldOperationWriteEntered = entered;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, Small).ConfigureAwait(false);
        await stream
            .WriteAsync(new byte[] { 0x11, 0x80, 0x40, 0x00, 0x01 }, CancellationToken.None)
            .ConfigureAwait(false);

        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var held = harness.Server.QueuedBytes - before;
        hold.SetResult();
        Expect.That(handler.Kept == true, "the call could not keep the message");
        Expect.That(
            held == SmallCharge,
            $"{held} bytes were charged when the PROBLEM was queued, expected {SmallCharge}"
        );
    }

    [Test]
    public async Task OtSes353_AReleaseGivesBackWhatTheCallKeptAndNoMoreThanThat()
    {
        var handler = new KeepThenRelease();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, Small).ConfigureAwait(false);

        // The call kept the message and released it again: nothing is charged for it, and a second release of more than
        // it kept gives back nothing it does not hold.
        await handler.Released.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes - before} after the release"
        );
        handler.Finish.SetResult();
        _ = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes - before} after the call"
        );
    }

    [Test]
    public async Task OtSes353_AReleaseAlsoGivesBackTheChargeOfTheMessageTheCallReadLast()
    {
        // A duplex call that decoded a message and handed it on releases it: nothing stays charged while the call waits
        // for its next message, however long.
        var handler = new ReadThenRelease();
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await WriteMessageAsync(stream, Small).ConfigureAwait(false);

        await handler.Released.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes - before} while the call waits for its next message"
        );
        handler.Finish.SetResult();
    }

    private sealed class ReadThenRelease : IOperationHandler
    {
        internal TaskCompletionSource Released { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finish { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            operation.ReleaseRetained(SmallCharge);
            Released.TrySetResult();
            await Finish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class KeepThenRelease : IOperationHandler
    {
        internal TaskCompletionSource Released { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finish { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            _ = operation.TryRetain(SmallCharge);
            operation.ReleaseRetained(SmallCharge);
            operation.ReleaseRetained(SmallCharge);
            Released.TrySetResult();
            await Finish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class KeepThenOversize : IOperationHandler
    {
        internal bool? Kept { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            Kept = operation.TryRetain(SmallCharge);
            _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            await operation
                .WriteProblemAsync(ProblemCodes.PayloadTooLarge, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes353_TheOpenIsChargedFromItsBytesBeforeItIsDecoded()
    {
        await using var harness = SessionHarness.StartReady(sessionBufferBytes: 4096);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .Duplex.Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);

        // The OPEN of get/{id} whose id is an array of 60 ones where a uuid is expected: 83 bytes and 64 values, so
        // 83 + 64 x 64 = 4,179 bytes, over the budget of 4,096: the session closes overloaded before the parameters are
        // decoded, and no PROBLEM is written.
        var payload = new List<byte> { 0x92, 0xb1 };
        payload.AddRange(System.Text.Encoding.ASCII.GetBytes("v1/items/get/{id}"));
        payload.AddRange([0x91, 0xdc, 0x00, 0x3c]);
        for (var i = 0; i < 60; i++)
        {
            payload.Add(0x01);
        }

        var frame = FrameBytes.Encode(new SessionFrame(FrameType.Open, payload.ToArray()));
        // No frame of the server goes to the call: a write would be held where the test sees it.
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);

        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        Expect.That(
            !harness.HeldOperationWriteEntered.Task.IsCompleted,
            "the server wrote to the call that was refused for its budget"
        );
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    private static async Task WriteMessageAsync(IDuplexStream stream, byte[] payload) =>
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                CancellationToken.None
            )
            .ConfigureAwait(false);

    /// <summary>A MessagePack record of an array of <paramref name="count"/> ones and a text: <c>count + 3</c> values.</summary>
    private static byte[] RecordOfOnes(int count)
    {
        var payload = new List<byte> { 0x92, 0xdc, 0x00, (byte)count };
        for (var i = 0; i < count; i++)
        {
            payload.Add(0x01);
        }

        payload.AddRange([0xa1, (byte)'x']);
        return payload.ToArray();
    }
}
