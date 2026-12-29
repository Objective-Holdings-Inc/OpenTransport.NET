using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-266 on WebTransport: a handler has what the server had read, and its request stream then fails; it never
/// completes without its <c>END</c>.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class HeldInputTests
{
    [Test]
    public async Task OtSes266_AHandlerGetsWhatHadArrivedThenTheRequestStreamFails()
    {
        var handler = new ReadingHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/get/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        for (var index = 0; index < 2; index++)
        {
            await stream
                .WriteAsync(
                    FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 1 })),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        await handler.TwoRead.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await connected
            .Client.Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var (failure, writeFailed) = await handler
            .Ended.Task.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            failure?.InnerException is SessionClosedException,
            $"the cut stream ended with {failure?.ToString() ?? "no failure"}"
        );
        Expect.That(writeFailed, "a write after the end did not fail");
    }

    [Test]
    public async Task OtSes266_ARevocationReachesAHeldSessionThroughTheHost()
    {
        var handler = new LateHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenGetAsync(connected).ConfigureAwait(false);
        await WriteAsync(stream).ConfigureAwait(false);
        await handler.Entered.Task.Bound().ConfigureAwait(false);
        await connected
            .Client.Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await handler.Cancelled.Task.Bound().ConfigureAwait(false);

        var counted = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .Bound()
            .ConfigureAwait(false);
        handler.Read.TrySetResult();
        var messages = await handler.Ended.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

        Expect.That(counted == 0, $"an ended session was counted: {counted}");
        Expect.That(messages == 0, $"the handler got {messages} messages");
    }

    [Test]
    public async Task OtSes266_AReadAfterThisSideStoppedReadingIsNoPeerReset()
    {
        var handler = new LateHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenGetAsync(connected).ConfigureAwait(false);
        await handler.Entered.Task.Bound().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((WebTransportDuplex)connected.Client.Transport).SessionCloseWaitArmed = () =>
            armed.TrySetResult();

        await stream
            .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var read = stream.ReadAsync(CancellationToken.None).AsTask();
        await armed.Task.Bound().ConfigureAwait(false);
        loop.Time.Advance(WebTransportFrameStream.SessionCloseWaitTimeout);
        var frame = await read.Bound().ConfigureAwait(false);

        Expect.That(frame.IsEmpty, "the stopped read returned a frame");
        Expect.That(stream.PeerReset is null, $"a peer reset {stream.PeerReset} was recorded");
        handler.Read.TrySetResult();
    }

    // What the client had read of a frame when it learned of the end is delivered only when the end delivers.
    [Test]
    [Arguments("own", false)]
    [Arguments("protocol-violation", false)]
    [Arguments("going-away", true)]
    public async Task OtSes266_AClientGetsWhatItHadReadOnlyWhenTheEndDelivers(
        string end,
        bool delivered
    )
    {
        var handler = new SendingHandler
        {
            Gate = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenGetAsync(connected).ConfigureAwait(false);
        var client = (WebTransportDuplex)connected.Client.Transport;
        var length = SendingHandler.Item().Length;
        var closed = 0;
        client.StreamBytesBuffered = buffered =>
        {
            // The session ends while the read holds a whole frame it has not yet returned.
            if (buffered == length && Interlocked.Exchange(ref closed, 1) == 0)
            {
                switch (end)
                {
                    case "own":
                        _ = client
                            .CloseAsync(SessionCloseCode.Done, CancellationToken.None)
                            .AsTask();
                        break;
                    case "going-away":
                        client.ObservePeerClose(SessionCloseCode.GoingAway);
                        break;
                    default:
                        client.ObservePeerClose(SessionCloseCode.ProtocolViolation);
                        break;
                }
            }
        };
        handler.Gate.TrySetResult();

        var frame = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        Expect.That(Volatile.Read(ref closed) == 1, "the session did not end during the read");
        Expect.That(frame.IsEmpty != delivered, $"the read gave {frame.Length} bytes");
    }

    [Test]
    public async Task OtSes266_ASessionBeingDisposedStaysInTheHostUntilItsTransportEnded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var counted = new List<int>();
        connected.Server.BeforeTransportDispose = () =>
            counted.Add(loop.CountBySubject("s1", FixtureValidator.Issuer));

        await connected.Server.DisposeAsync().Bound().ConfigureAwait(false);

        Expect.That(
            counted is [1],
            $"a revocation during the dispose would reach {string.Join(",", counted)} sessions"
        );
    }

    private static async Task<IDuplexStream> OpenGetAsync(Connected connected) =>
        await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/get/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

    private static async Task WriteAsync(IDuplexStream stream) =>
        await stream
            .WriteAsync(SendingHandler.Item(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

    /// <summary>Writes two items and holds the call open.</summary>
    private sealed class SendingHandler : IOperationHandler
    {
        internal TaskCompletionSource? Gate { get; init; }

        internal static ReadOnlyMemory<byte> Item() =>
            FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 1 }));

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            for (var index = 0; index < 2; index++)
            {
                await operation.Stream.WriteAsync(Item(), cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads nothing until it is told to, then counts the messages it can still read.</summary>
    private sealed class LateHandler : IOperationHandler
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Cancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Read { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<int> Ended { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await using var registration = cancellationToken.Register(() =>
                Cancelled.TrySetResult()
            );
            Entered.TrySetResult();
            await Read.Task.ConfigureAwait(false);
            var messages = 0;
            try
            {
                while (
                    (
                        await operation
                            .Stream.ReadAsync(CancellationToken.None)
                            .ConfigureAwait(false)
                    ).Length > 0
                )
                {
                    messages++;
                }
            }
            catch (OperationCanceledException)
            {
                // The cut request stream.
            }

            Ended.TrySetResult(messages);
        }
    }

    private sealed class ReadingHandler : IOperationHandler
    {
        internal TaskCompletionSource TwoRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<(
            OperationCanceledException? Failure,
            bool WriteFailed
        )> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            OperationCanceledException? failure = null;
            var read = 0;
            try
            {
                while (
                    (
                        await operation
                            .Stream.ReadAsync(CancellationToken.None)
                            .ConfigureAwait(false)
                    ).Length > 0
                )
                {
                    if (++read == 2)
                    {
                        TwoRead.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                failure = ex;
            }

            var writeFailed = false;
            try
            {
                await operation
                    .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                writeFailed = true;
            }

            Ended.TrySetResult((failure, writeFailed));
        }
    }
}
