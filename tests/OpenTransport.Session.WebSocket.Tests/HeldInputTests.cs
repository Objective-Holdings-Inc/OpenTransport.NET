using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-266, deliver then close: what had arrived before the peer closed or the connection was lost is delivered,
/// then the end is reported.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class HeldInputTests
{
    private const string Chat = "v1/items/chat/{id}";

    [Test]
    public async Task OtSes266_AHandlerGetsTheArrivedMessagesThenTheRequestStreamFails()
    {
        await using var call = await HeldCall
            .StartAsync(connected =>
                connected.Client.Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            )
            .ConfigureAwait(false);

        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 2, $"the handler got {read.Messages} messages");
        Expect.That(
            read.Failure?.InnerException is SessionClosedException,
            $"the cut stream ended with {read.Failure?.ToString() ?? "no failure"}"
        );
        Expect.That(read.WriteFailed, "a write after the end did not fail");
    }

    [Test]
    public async Task OtSes266_TheSessionSlotIsFreeWhileInputIsHeld()
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Client.Transport.CloseAsync(
                        SessionCloseCode.Done,
                        CancellationToken.None
                    ),
                end: true,
                maxSessions: 1
            )
            .ConfigureAwait(false);

        // The server session is not disposed and its handler has read nothing.
        await BudgetTests
            .WaitUntil(() => call.Loop.ActiveSessions == 0, "the ended session's place freed")
            .ConfigureAwait(false);
        await using (await call.Loop.ConnectClientAsync().Bound().ConfigureAwait(false))
        {
            var read = await call.ReadAsync().ConfigureAwait(false);
            Expect.That(read.Messages == 2, $"the held call got {read.Messages} messages");
        }
    }

    [Test]
    public async Task OtSes266_ALostConnectionDeliversWhatHadArrived()
    {
        await using var call = await HeldCall
            .StartAsync(connected =>
            {
                ((ILostConnection)connected.Client.Transport).LoseConnection();
                return ValueTask.CompletedTask;
            })
            .ConfigureAwait(false);

        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 2, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a request stream without END completed");
    }

    [Test]
    public async Task OtSes266_ARequestStreamWithItsEndCompletes()
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Client.Transport.CloseAsync(
                        SessionCloseCode.Done,
                        CancellationToken.None
                    ),
                end: true
            )
            .ConfigureAwait(false);

        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 2, $"the handler got {read.Messages} messages");
        Expect.That(read.Ended, "the END was not delivered");
        Expect.That(read.Failure is null, $"the stream failed: {read.Failure}");
    }

    [Test]
    public async Task OtSes266_AProtocolViolationCloseDeliversNothing()
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Client.Transport.CloseAsync(
                        SessionCloseCode.ProtocolViolation,
                        CancellationToken.None
                    ),
                end: true
            )
            .ConfigureAwait(false);

        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    [Test]
    public async Task OtSes266_TheServersOwnCloseDeliversNothing()
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Server.Transport.CloseAsync(
                        SessionCloseCode.Done,
                        CancellationToken.None
                    ),
                end: true
            )
            .ConfigureAwait(false);

        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    [Test]
    [Arguments(4999, 2)]
    [Arguments(5000, 0)]
    public async Task OtSes266_HeldInputIsDroppedAtTheDeadline(int milliseconds, int delivered)
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Client.Transport.CloseAsync(
                        SessionCloseCode.Done,
                        CancellationToken.None
                    ),
                end: true
            )
            .ConfigureAwait(false);

        call.Loop.Time.Advance(TimeSpan.FromMilliseconds(milliseconds));
        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(read.Messages == delivered, $"the handler got {read.Messages} messages");
        Expect.That(
            (read.Failure is null) == (delivered == 2),
            $"the stream ended with {read.Failure?.Message ?? "no failure"}"
        );
    }

    [Test]
    public async Task OtSes266_ARevocationAfterTheCloseDropsTheHeldInput()
    {
        await using var call = await HeldCall
            .StartAsync(
                connected =>
                    connected.Client.Transport.CloseAsync(
                        SessionCloseCode.Done,
                        CancellationToken.None
                    ),
                end: true
            )
            .ConfigureAwait(false);

        var counted = await call
            .Loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .Bound()
            .ConfigureAwait(false);
        var read = await call.ReadAsync().ConfigureAwait(false);

        Expect.That(counted == 0, $"an ended session was counted: {counted}");
        Expect.That(read.Messages == 0, $"the handler got {read.Messages} messages");
        Expect.That(read.Failure is not null, "a dropped request stream completed");
    }

    [Test]
    [Arguments("chat")]
    [Arguments("lost")]
    public async Task OtSes266_TheClientGetsWhatHadArrivedThenTheEnd(string end)
    {
        var handler = new SendingHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenChatAsync(connected).ConfigureAwait(false);
        await handler.Sent.Task.Bound().ConfigureAwait(false);

        if (end == "lost")
        {
            ((ILostConnection)connected.Server.Transport).LoseConnection();
        }
        else
        {
            await connected
                .Server.Transport.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.GoingAway, "client")
            .ConfigureAwait(false);

        for (var index = 0; index < 2; index++)
        {
            var raw = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            Expect.That(raw.Length > 0, $"message {index} was lost");
            Expect.That(Frames.Read(raw).Type == FrameType.Message, "not a MESSAGE");
        }

        var last = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(last.IsEmpty, "the stream did not end after the last item");
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    [Arguments(30000, true)]
    [Arguments(30001, false)]
    public async Task OtSes266_HeldInputDeadlineIsBounded(int milliseconds, bool accepted)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        var options = new SessionOptions
        {
            HeldInputDeadline = TimeSpan.FromMilliseconds(milliseconds),
        };

        var refused = false;
        try
        {
            options.Validate();
        }
        catch (ArgumentOutOfRangeException)
        {
            refused = true;
        }

        Expect.That(refused != accepted, $"{milliseconds} ms: refused {refused}");
    }

    private static async Task<IDuplexStream> OpenChatAsync(Connected connected) =>
        await connected
            .Client.Client.OpenCallAsync(
                new Open(Chat, [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

    private static ReadOnlyMemory<byte> Message() =>
        FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 1 }));

    private sealed record Delivery(
        int Messages,
        bool Ended,
        OperationCanceledException? Failure,
        bool WriteFailed
    );

    /// <summary>A duplex call whose handler reads nothing until the session has ended.</summary>
    private sealed class HeldCall : IAsyncDisposable
    {
        private readonly LateReader _handler = new();
        private Loopback? _loop;
        private Connected? _connected;

        internal Loopback Loop => _loop!;

        internal static async Task<HeldCall> StartAsync(
            Func<Connected, ValueTask> close,
            bool end = false,
            int maxSessions = 64
        )
        {
            var call = new HeldCall();
            await call.OpenAsync(close, end, maxSessions).ConfigureAwait(false);
            return call;
        }

        private async Task OpenAsync(Func<Connected, ValueTask> close, bool end, int maxSessions)
        {
            _loop = await Loopback
                .StartAsync(_handler, maxSessions: maxSessions)
                .ConfigureAwait(false);
            var connected = _connected = await _loop.OpenAsync().ConfigureAwait(false);
            var stream = await OpenChatAsync(connected).ConfigureAwait(false);
            for (var index = 0; index < 2; index++)
            {
                await stream
                    .WriteAsync(Message(), CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
            }

            if (end)
            {
                await stream
                    .WriteAsync(Frames.End(), CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
            }

            await _handler.Entered.Task.Bound().ConfigureAwait(false);
            await close(connected).AsTask().Bound().ConfigureAwait(false);
            // The handler's cancellation is signalled once the server has learned of the end.
            await _handler.Cancelled.Task.Bound().ConfigureAwait(false);
        }

        internal async Task<Delivery> ReadAsync()
        {
            _handler.Read.TrySetResult();
            return await _handler.Delivered.Task.Bound().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            _handler.Read.TrySetResult();
            if (_connected is { } connected)
            {
                await connected.DisposeAsync().ConfigureAwait(false);
            }

            if (_loop is { } loop)
            {
                await loop.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class LateReader : IOperationHandler
    {
        internal TaskCompletionSource Entered { get; } = New();

        internal TaskCompletionSource Cancelled { get; } = New();

        internal TaskCompletionSource Read { get; } = New();

        internal TaskCompletionSource<Delivery> Delivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            await using var registration = cancellationToken.Register(() =>
                Cancelled.TrySetResult()
            );
            await Read.Task.ConfigureAwait(false);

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
                    var type = Frames.Read(raw).Type;
                    ended = type == FrameType.End;
                    messages += type == FrameType.Message ? 1 : 0;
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
                    .Stream.WriteAsync(Message(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                writeFailed = true;
            }

            Delivered.TrySetResult(new Delivery(messages, ended, failure, writeFailed));
        }

        private static TaskCompletionSource New() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Writes two items and holds the call open.</summary>
    private sealed class SendingHandler : IOperationHandler
    {
        internal TaskCompletionSource Sent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            for (var index = 0; index < 2; index++)
            {
                await operation
                    .Stream.WriteAsync(Message(), cancellationToken)
                    .ConfigureAwait(false);
            }

            Sent.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
    }
}
