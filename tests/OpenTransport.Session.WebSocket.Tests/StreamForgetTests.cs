using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A stream that is over is forgotten (OT-SES-910, OT-SES-920): the session keeps nothing per ended call, so the number
/// of calls one session carries is bounded by the operation cap at a time, not by its memory.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class StreamForgetTests
{
    private const int Calls = 1000;

    [Test]
    public async Task OtSes910_AStreamWhoseTwoDirectionsEndedIsForgotten()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }

        await ExpectForgottenAsync(connected).ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes920_AStreamTheClientResetIsForgottenOnceTheResetIsAnswered()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            var stream = await OpenHeldAsync(connected.Client.Client).ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => hold.Holds == call + 1, "the call is held")
                .ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        await ExpectForgottenAsync(connected).ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes920_AStreamTheServerEndsWithAProblemAndResetIsForgotten()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            var stream = await connected
                .Client.Client.OpenCallAsync(
                    new Open("v1/unknown/operation", []),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            var problem = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(problem.Type == FrameType.Problem, $"call {call} got {problem.Type}");
        }

        await ExpectForgottenAsync(connected).ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes910_AResetThatCrossesTheEndOfAForgottenStreamIsIgnored()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(UnaryOpen(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(
            Frames
                .Read(await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.Message,
            "MESSAGE"
        );
        Expect.That(
            Frames
                .Read(await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.End,
            "END"
        );
        await ExpectForgottenAsync(connected).ConfigureAwait(false);

        // The stream is over on both sides and no side keeps its id. A RESET for it is what a cancel that crossed the
        // END looks like: it changes nothing, and the session goes on. The stream itself sends none: it is over.
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await connected
            .Client.Socket.SendAsync(
                Frames.SocketMessage(1, Frames.Reset(StreamResetCode.Cancel)),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes920_AStreamResetAfterTheRequestEndedIsForgottenAtOnce()
    {
        await using var loop = await Loopback
            .StartAsync(new ResetAfterEndHandler())
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        for (var call = 0; call < Calls; call++)
        {
            var stream = await connected
                .Client.Client.OpenCallAsync(UnaryOpen(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.End(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);

            // The server read the END and then reset: its peer's direction had ended, so no answer is owed, and the
            // client's own direction ended too.
            var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            Expect.That(read.Length == 0, $"call {call} read a frame");
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                $"call {call} reset {stream.PeerReset}"
            );
        }

        await ExpectForgottenAsync(connected).ConfigureAwait(false);
        var client = (WebSocketDuplex)connected.Client.Transport;
        var server = (WebSocketDuplex)connected.Server.Transport;
        await BudgetTests
            .WaitUntil(
                () => client.BufferedBytes == 0 && server.BufferedBytes == 0,
                "the budget is at rest"
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes910_AFrameFromTheServerForAForgottenStreamClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        await ExpectForgottenAsync(connected).ConfigureAwait(false);

        // The server side of the session sends an END for the id of the call that is over.
        var server = (WebSocketDuplex)connected.Server.Transport;
        var ghost = new WebSocketDuplex.WebSocketMuxStream(server, 1UL);
        await server
            .SendFrameAsync(
                ghost,
                FrameBytes.Encode(SessionFrame.End),
                charged: 0,
                bound: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes920_AStreamForgottenAfterItsResetSendsNoSecondResetAfterTheSessionEnded()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await OpenHeldAsync(connected.Client.Client).ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        // The server answered and both sides forgot the id, so the session no longer abandons the stream when it ends. A
        // stop of its sending after the end of the session is no write: its RESET went out, and none is owed twice.
        await ExpectForgottenAsync(connected).ConfigureAwait(false);
        await connected.DisposeAsync().ConfigureAwait(false);
        await stream
            .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes910_AStreamThatEndedBothWaysIsNotResetAfterTheSessionEnded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(UnaryOpen(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await ExpectForgottenAsync(connected).ConfigureAwait(false);

        // The stream is over and its id is forgotten: a reset or a stop of its sending, after the end of the session, owes
        // no RESET.
        await connected.DisposeAsync().ConfigureAwait(false);
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
    }

    private static Open UnaryOpen() =>
        new("v1/items/get/{id}", [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]);

    private static async Task<IDuplexStream> OpenHeldAsync(SessionClient client) =>
        await client
            .OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

    /// <summary>Both sides route frames to nothing but the control stream: no ended call is kept.</summary>
    private static async Task ExpectForgottenAsync(Connected connected)
    {
        var client = (WebSocketDuplex)connected.Client.Transport;
        var server = (WebSocketDuplex)connected.Server.Transport;
        await BudgetTests
            .WaitUntil(
                () => client.RoutedStreams == 0 && server.RoutedStreams == 0,
                "the ended streams are forgotten"
            )
            .ConfigureAwait(false);
    }
}

/// <summary>Reads the request to its <c>END</c>, then resets the call.</summary>
internal sealed class ResetAfterEndHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        while (true)
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0 || Frames.Read(raw).Type == FrameType.End)
            {
                break;
            }
        }

        await operation
            .Stream.ResetAsync(StreamResetCode.InternalError, cancellationToken)
            .ConfigureAwait(false);
    }
}
