using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// One session carries far more calls than the operation cap (OT-SES-951) as long as every call ends: the cap counts
/// streams open at once, so a finished stream returns its slot on both sides and its stream credit to the QUIC
/// connection.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class StreamSlotTests
{
    private const int Calls = 300;
    private const int Wave = 90;

    [Test]
    public async Task OtSes951_SequentialUnaryCallsPastTheCapAllFinish()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            await CallAsync(connected.Client, UnaryOpen(), call).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes951_SequentialServerStreamCallsPastTheCapAllFinish()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            await CallAsync(connected.Client, new Open("v1/items/watch", []), call)
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes951_SequentialDuplexCallsPastTheCapAllFinish()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            await CallAsync(connected.Client, new Open("v1/items/sync", []), call)
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes951_ConcurrentWavesPastTheCapAllFinish()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var first = 0; first < Calls; first += Wave)
        {
            var wave = new List<Task>(Wave);
            for (var call = first; call < first + Wave; call++)
            {
                wave.Add(CallAsync(connected.Client, UnaryOpen(), call));
            }

            await Task.WhenAll(wave).Within($"wave from call {first}").ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes951_SequentialCallsThatEndWithAProblemPastTheCapAllFinish()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(new Open("v1/unknown/operation", []), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            var problem = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"PROBLEM of call {call}")
            );
            Expect.That(problem.Type == FrameType.Problem, $"call {call} got {problem.Type}");
        }
    }

    [Test]
    public async Task OtSes951_SequentialCallsTheClientCancelsPastTheCapAllFinish()
    {
        using var handler = new HoldHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            await handler.Entered.WaitAsync(bound.Token).Within($"handler of call {call}");
            await stream
                .ResetAsync(StreamResetCode.Cancel, bound.Token)
                .Within($"reset of call {call}");
            await handler.Cancelled.WaitAsync(bound.Token).Within($"cancel of call {call}");
        }
    }

    [Test]
    public async Task OtSes951_TheLastFrameOfEachCallIsDeliveredBeforeItsStreamGoes()
    {
        await using var loop = await Loopback
            .StartAsync(new LargeMessageHandler(readsTheRequest: false))
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
            await stream.FinishAsync(bound.Token).Within($"FIN of call {call}");
            var message = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}")
            );
            Expect.That(
                message.Type == FrameType.Message
                    && message.Payload.Length == LargeMessageHandler.PayloadLength,
                $"call {call} got {message.Type} of {message.Payload.Length} bytes"
            );
            var end = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"END of call {call}")
            );
            Expect.That(end.Type == FrameType.End, $"call {call} got {end.Type}");
        }
    }

    [Test]
    public async Task OtSes951_TheLastFrameIsDeliveredWhenTheServerReadsTheRequestFirst()
    {
        await using var loop = await Loopback
            .StartAsync(new LargeMessageHandler(readsTheRequest: true))
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
            await stream.FinishAsync(bound.Token).Within($"FIN of call {call}");
            var message = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}")
            );
            Expect.That(
                message.Type == FrameType.Message
                    && message.Payload.Length == LargeMessageHandler.PayloadLength,
                $"call {call} got {message.Type} of {message.Payload.Length} bytes"
            );
            var end = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"END of call {call}")
            );
            Expect.That(end.Type == FrameType.End, $"call {call} got {end.Type}");
        }
    }

    [Test]
    public async Task OtSes951_ADuplexHandlerThatWaitsForTheFinCompletesAndFreesItsSlot()
    {
        using var handler = new ReadToFinHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < 120; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(new Open("v1/items/sync", []), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
            var message = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}")
            );
            Expect.That(message.Type == FrameType.Message, $"call {call} got {message.Type}");
            var end = Frames.Read(
                await stream.ReadAsync(bound.Token).Within($"END of call {call}")
            );
            Expect.That(end.Type == FrameType.End, $"call {call} got {end.Type}");

            // The handler has read the request's END, written its own and is waiting for the FIN: the client's FIN
            // ends that read, and the call, with the stream still the same one.
            await stream.FinishAsync(bound.Token).Within($"FIN of call {call}");
            await handler.Completed.WaitAsync(bound.Token).Within($"handler of call {call}");
        }
    }

    [Test]
    public async Task OtSes951_StreamsOfAPeerThatNeverFinishesAreStoppedWithCancelAfterTheDisposeBound()
    {
        // The transport admits more streams than the cap, so the cap is what refuses the 99th (OT-SES-951).
        await using var loop = await Loopback
            .StartAsync(
                new SlotHandler(),
                tuneListener: options =>
                {
                    options.MaxIncomingStreams = 3 * SessionLimits.OperationStreams;
                    options.MaxStreamsPerSession = 3 * SessionLimits.OperationStreams;
                }
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var server = (WebTransportDuplex)connected.Server.Transport;
        using var armed = new SemaphoreSlim(0);
        using var released = new SemaphoreSlim(0);
        server.ReleaseBoundArmed = () => armed.Release();
        server.StreamReleased = () => released.Release();
        var stopped = new List<Task<StreamResetCode>>(SessionLimits.OperationStreams);
        for (var call = 0; call < SessionLimits.OperationStreams; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
            Expect.That(
                Frames
                    .Read(await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}"))
                    .Type == FrameType.Message,
                $"call {call} MESSAGE"
            );
            Expect.That(
                Frames.Read(await stream.ReadAsync(bound.Token).Within($"END of call {call}")).Type
                    == FrameType.End,
                $"call {call} END"
            );

            // No FIN: the server lets the client's direction end, up to the dispose bound.
            var reset = new TaskCompletionSource<StreamResetCode>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            ((IResetObservable)stream).ResetObserved += code => reset.TrySetResult(code);
            stopped.Add(reset.Task);
        }

        for (var call = 0; call < SessionLimits.OperationStreams; call++)
        {
            Expect.That(
                await armed.WaitAsync(TestBounds.Limit).ConfigureAwait(false),
                $"the release of call {call} did not arm its bound"
            );
        }

        // 98 streams finished their calls and are still being released: they count with the cap, so the next call is
        // refused by the protocol layer, which a client may repeat (OT-SES-502).
        using (var extra = new CancellationTokenSource(TestBounds.Limit))
        {
            var refused = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), extra.Token)
                .Within("open of the call over the cap")
                .ConfigureAwait(false);
            var nothing = await refused.ReadAsync(extra.Token).Within("read of the refused call");
            Expect.That(nothing.Length == 0, "a frame answered a call over the cap");
            Expect.That(
                refused.PeerReset == StreamResetCode.Refused,
                $"the call over the cap was reset with {refused.PeerReset}"
            );
        }

        loop.Time.Advance(
            TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds + 1)
        );
        for (var call = 0; call < SessionLimits.OperationStreams; call++)
        {
            Expect.That(
                await released.WaitAsync(TestBounds.Limit).ConfigureAwait(false),
                $"call {call} was not released"
            );
        }

        // Every direction the peer left open is stopped with cancel (OT-SES-332), not with the code of a lost session.
        foreach (var reset in stopped)
        {
            var code = await reset.Within("STOP_SENDING");
            Expect.That(code == StreamResetCode.Cancel, $"stopped with {code}");
        }

        await WaitUntilAsync(() => connected.Server.Server.ReleasingStreams == 0)
            .ConfigureAwait(false);
        var wave = new List<Task>(SessionLimits.OperationStreams);
        for (var call = 0; call < SessionLimits.OperationStreams; call++)
        {
            wave.Add(CallAsync(connected.Client, UnaryOpen(), call));
        }

        await Task.WhenAll(wave).Within("calls after the release").ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes951_ClientStreamsTheServerResetsAreReleased()
    {
        await using var loop = await Loopback.StartAsync(new ResetHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var client = (WebTransportDuplex)connected.Client.Transport;
        using var released = new SemaphoreSlim(0);
        client.StreamReleased = () => released.Release();
        for (var call = 0; call < Calls; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            var read = await stream.ReadAsync(bound.Token).Within($"read of call {call}");
            Expect.That(read.Length == 0, $"call {call} read a frame");
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                $"call {call} reset {stream.PeerReset}"
            );
        }

        for (var call = 0; call < Calls; call++)
        {
            Expect.That(
                await released.WaitAsync(TestBounds.Limit).ConfigureAwait(false),
                $"the stream of call {call} was not released"
            );
        }
    }

    [Test]
    public async Task OtSes333_AHandlerThatLeavesAReadWaitingDoesNotCutTheClientsEnd()
    {
        await using var loop = await Loopback
            .StartAsync(new LeftReadHandler())
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < 60; call++)
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            var stream = await connected
                .Client.Client.OpenCallAsync(new Open("v1/items/sync", []), bound.Token)
                .Within($"open of call {call}")
                .ConfigureAwait(false);
            Expect.That(
                Frames
                    .Read(await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}"))
                    .Type == FrameType.Message,
                $"call {call} MESSAGE"
            );
            Expect.That(
                Frames.Read(await stream.ReadAsync(bound.Token).Within($"END of call {call}")).Type
                    == FrameType.End,
                $"call {call} END"
            );

            // The handler has returned with a read still waiting. Our END and FIN reach the server whole.
            await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
            await stream.FinishAsync(bound.Token).Within($"FIN of call {call}");
            var rest = await stream.ReadAsync(bound.Token).Within($"FIN read of call {call}");
            Expect.That(rest.Length == 0, $"call {call} read a frame after END");
            Expect.That(stream.PeerReset is null, $"call {call} was reset {stream.PeerReset}");
        }
    }

    [Test]
    public async Task OtSes330_AProblemFromTheClientEndsNothingOnTheServer()
    {
        using var handler = new RecordingHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        var stream = await connected
            .Client.Client.OpenCallAsync(new Open("v1/items/sync", []), bound.Token)
            .Within("open")
            .ConfigureAwait(false);
        Expect.That(
            Frames.Read(await stream.ReadAsync(bound.Token).Within("MESSAGE")).Type
                == FrameType.Message,
            "MESSAGE"
        );
        Expect.That(
            Frames.Read(await stream.ReadAsync(bound.Token).Within("END")).Type == FrameType.End,
            "END"
        );

        // A client never sends PROBLEM (OT-SES-330). The server does not take it for the end of the call: the frames
        // that follow still reach the handler.
        await stream
            .WriteAsync(new byte[] { (byte)FrameType.Problem, 0 }, bound.Token)
            .Within("PROBLEM");
        await stream.WriteAsync(Frames.End(), bound.Token).Within("END");
        await stream.FinishAsync(bound.Token).Within("FIN");
        var seen = await handler.Seen.Task.Within("frames the handler read");
        Expect.That(seen.SequenceEqual([FrameType.Problem, FrameType.End]), string.Join(",", seen));
    }

    [Test]
    public async Task OtSes340_AFirstFrameThatIsNoOpenResetsTheStreamWithFrameError()
    {
        await using var loop = await Loopback.StartAsync(new SlotHandler()).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        var stream = await connected
            .Client.Transport.OpenStreamAsync(bound.Token)
            .Within("open")
            .ConfigureAwait(false);
        await stream
            .WriteAsync(new byte[] { (byte)FrameType.Problem, 0 }, bound.Token)
            .Within("PROBLEM");
        var read = await stream.ReadAsync(bound.Token).Within("read");
        Expect.That(read.Length == 0, "the server answered a PROBLEM from the client");
        Expect.That(
            stream.PeerReset == StreamResetCode.FrameError,
            $"reset was {stream.PeerReset}"
        );
        await CallAsync(connected.Client, UnaryOpen(), 0).ConfigureAwait(false);
    }

    /// <summary>
    /// A handler that returns with writes still running to a peer that does not read: the ending the server owes the call
    /// (OT-SES-334) waits behind those writes for the writer of the stream, and the terminal write deadline cuts it off
    /// (OT-SES-944): the stream is reset <c>internal-error</c>, the writes fail and the operation slot and the transport
    /// stream are released (OT-SES-951).
    /// </summary>
    [Test]
    public async Task OtSes951_AWriteTheHandlerLeavesRunningDoesNotHoldTheStreamPastTheTerminalWriteDeadline()
    {
        var handler = new LeftWriteHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        var stream = await connected
            .Client.Client.OpenCallAsync(UnaryOpen(), bound.Token)
            .Within("open")
            .ConfigureAwait(false);
        var reset = new TaskCompletionSource<StreamResetCode>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ((IResetObservable)stream).ResetObserved += code => reset.TrySetResult(code);

        // The handler returned with writes of more than the connection window pending, and this client never reads.
        await handler.Returned.Task.Within("the handler");
        Expect.That(
            !handler.Write.IsCompleted,
            "the write did not block on a peer that does not read"
        );
        var server = connected.Server.Server;
        Expect.That(
            !reset.Task.IsCompleted,
            "the stream was reset before the terminal write deadline"
        );
        // The server decides the ending after the handler returned: the deadline is armed when its timer exists, and a clock
        // moved before that would pass it by.
        var deadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        await WaitUntilAsync(() => loop.Time.HasTimerDueIn(deadline)).ConfigureAwait(false);
        loop.Time.Advance(deadline);
        await WaitUntilAsync(() => server.OpenOperations == 0 && server.ReleasingStreams == 0)
            .ConfigureAwait(false);
        try
        {
            await handler.Write.Within("the write the handler left");
            Expect.That(false, "the write that was left running completed");
        }
        catch (OperationCanceledException)
        {
            // The reset of the stream failed the write, and its user let go.
        }

        var code = await reset.Task.Within("the reset of the held stream");
        Expect.That(
            code == StreamResetCode.InternalError,
            $"the held stream was reset with {code}"
        );
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        while (!condition())
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException("The condition did not hold.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(5)).ConfigureAwait(false);
        }
    }

    private static Open UnaryOpen() =>
        new("v1/items/get/{id}", [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]);

    /// <summary>One whole call as a client ends it: OPEN, END, FIN, the answer, then the end of the stream.</summary>
    private static async Task CallAsync(WebTransportClientSession client, Open open, int call)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        var stream = await client
            .Client.OpenCallAsync(open, bound.Token)
            .Within($"open of call {call}")
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.End(), bound.Token).Within($"END of call {call}");
        await stream.FinishAsync(bound.Token).Within($"FIN of call {call}");
        var message = Frames.Read(
            await stream.ReadAsync(bound.Token).Within($"MESSAGE of call {call}")
        );
        Expect.That(message.Type == FrameType.Message, $"call {call} got {message.Type}");
        var end = Frames.Read(await stream.ReadAsync(bound.Token).Within($"END of call {call}"));
        Expect.That(end.Type == FrameType.End, $"call {call} got {end.Type}");
        var finished = await stream.ReadAsync(bound.Token).Within($"FIN read of call {call}");
        Expect.That(finished.Length == 0, $"call {call} read a frame after END");
    }
}

/// <summary>Answers every operation with one item and <c>END</c>; a duplex call first reads the client to its <c>END</c>.</summary>
internal sealed class SlotHandler : IOperationHandler
{
    internal static async ValueTask ReadToEndAsync(
        OperationCall operation,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0 || Frames.Read(raw).Type == FrameType.End)
            {
                return;
            }
        }
    }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Shape == CallShape.Duplex)
        {
            await ReadToEndAsync(operation, cancellationToken).ConfigureAwait(false);
        }

        await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Signals when a call starts and when it is cancelled, and holds the call until then.</summary>
internal sealed class HoldHandler : IOperationHandler, IDisposable
{
    internal SemaphoreSlim Entered { get; } = new(0);

    internal SemaphoreSlim Cancelled { get; } = new(0);

    public void Dispose()
    {
        Entered.Dispose();
        Cancelled.Dispose();
    }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        Entered.Release();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Cancelled.Release();
        }
    }
}

/// <summary>
/// Answers with one <c>MESSAGE</c> larger than the stream window and <c>END</c>, so the end of the call comes while
/// most of the frame is still in flight.
/// </summary>
internal sealed class LargeMessageHandler(bool readsTheRequest) : IOperationHandler
{
    internal const int PayloadLength = 256 * 1024;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (readsTheRequest)
        {
            await SlotHandler.ReadToEndAsync(operation, cancellationToken).ConfigureAwait(false);
        }

        await operation
            .WriteMessageAsync(new byte[PayloadLength], cancellationToken)
            .ConfigureAwait(false);
        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A duplex call: reads the request to its <c>END</c>, then waits for the client's FIN on a read of its own while it
/// writes its answer and <c>END</c>. The call ends only when the FIN arrives.
/// </summary>
internal sealed class ReadToFinHandler : IOperationHandler, IDisposable
{
    internal SemaphoreSlim Completed { get; } = new(0);

    public void Dispose() => Completed.Dispose();

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        await SlotHandler.ReadToEndAsync(operation, cancellationToken).ConfigureAwait(false);
        var fin = operation.Stream.ReadAsync(cancellationToken).AsTask();
        await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
        var rest = await fin.ConfigureAwait(false);
        Expect.That(rest.Length == 0, "a frame followed the END of the request");
        Completed.Release();
    }
}

/// <summary>Resets every call with <c>internal-error</c>.</summary>
internal sealed class ResetHandler : IOperationHandler
{
    public async ValueTask HandleAsync(
        OperationCall operation,
        CancellationToken cancellationToken
    ) =>
        await operation
            .Stream.ResetAsync(StreamResetCode.InternalError, cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>
/// Answers with one item and <c>END</c> and returns while a read of the request is still waiting, so the release of
/// the stream finds a read in flight.
/// </summary>
internal sealed class LeftReadHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _ = operation.Stream.ReadAsync(CancellationToken.None).AsTask();
        await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Answers with one item and <c>END</c>, then records the types of the frames the client sends, to its end.</summary>
internal sealed class RecordingHandler : IOperationHandler, IDisposable
{
    internal TaskCompletionSource<List<FrameType>> Seen { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose() => Seen.TrySetCanceled();

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
        var types = new List<FrameType>();
        while (true)
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0)
            {
                break;
            }

            types.Add(Frames.Read(raw).Type);
        }

        Seen.TrySetResult(types);
    }
}

/// <summary>
/// Starts writes of more than the connection receive window of the peer, all at once, and returns without awaiting
/// them: with a peer that does not read they never complete by themselves, and each holds the stream from the start.
/// </summary>
internal sealed class LeftWriteHandler : IOperationHandler
{
    private const int Messages = 8;

    internal TaskCompletionSource Returned { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Write { get; private set; } = Task.CompletedTask;

    public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        var frame = FrameBytes.Encode(
            new SessionFrame(FrameType.Message, new byte[SessionLimits.MessagePayload])
        );
        var writes = new List<Task>(Messages);
        for (var message = 0; message < Messages; message++)
        {
            writes.Add(operation.Stream.WriteAsync(frame, CancellationToken.None).AsTask());
        }

        Write = Task.WhenAll(writes);
        Returned.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
