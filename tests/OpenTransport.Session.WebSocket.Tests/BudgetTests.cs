// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>OT-SES-950, OT-SES-930. Session-budget release and a bounded overloaded close.</summary>
[NotInParallel("session-websocket")]
internal sealed class BudgetTests
{
    private const int QueuedMessageBytes = 64 * 1024;

    private const int QueuedMessages = 4;

    private const int QueuedAtCapStreams = 3;

    private const int ScratchBytes = 1024 * 1024;

    private const int Margin = 64 * 1024;

    // OpenTransport.NET-archive#105: a receive buffer grown for a large message goes back to the pool once the message is handled.
    [Test]
    public async Task OtSes950_ALargeMessageDoesNotKeepAGrownReceiveBuffer()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var start = duplex.ReceiveBufferBytes;
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[ScratchBytes])),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

        // The next message is read after the large one was handled.
        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        Expect.That(
            duplex.ReceiveBufferBytes == start,
            $"the receive buffer holds {duplex.ReceiveBufferBytes} bytes after a {ScratchBytes} byte message (start {start})"
        );
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes950_ResetReleasesQueuedBudget()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await WaitAtRest(connected.Server).ConfigureAwait(false);
        var before = connected.Server.BufferedBytes;
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);
        var payload = new byte[QueuedMessageBytes];
        for (var i = 0; i < QueuedMessages; i++)
        {
            await stream
                .WriteAsync(
                    FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        await WaitUntil(
                () =>
                    connected.Server.BufferedBytes
                    >= before + (QueuedMessageBytes * QueuedMessages),
                "queued budget"
            )
            .ConfigureAwait(false);
        var held = connected.Server.BufferedBytes;
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await hold.Cancelled.Bound().ConfigureAwait(false);
        await WaitUntil(() => connected.Server.BufferedBytes <= before, "budget after reset")
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.BufferedBytes <= before,
            $"budget {connected.Server.BufferedBytes} after reset from {held} (baseline {before})"
        );
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes930_950_NeverReadingPeerStillClosesOverloaded()
    {
        var stall = new StallHandler();
        await using var loop = await Loopback.StartAsync(stall).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var flood = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await flood
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stall.FloodStarted.Bound().ConfigureAwait(false);
        var chats = new IDuplexStream[5];
        for (var i = 0; i < chats.Length; i++)
        {
            chats[i] = await connected
                .Client.Client.OpenCallAsync(
                    new Open(
                        "v1/items/chat/{id}",
                        [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                    ),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        await WaitUntil(() => stall.Holds >= chats.Length, "hold handlers").ConfigureAwait(false);
        var closeBoundArmed = loop.Time.WhenTimerArmed(WebSocketDuplex.CloseSendTimeout);
        var payload = new byte[SessionLimits.MessagePayload];
        var writes = Task.Run(async () =>
        {
            try
            {
                foreach (var chat in chats)
                {
                    await chat.WriteAsync(
                            FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The session close cancelled the write that passed the 16 MiB cap.
            }
        });

        // The server claims overloaded when the queued messages pass the cap. Its close frame goes after the frame the peer
        // does not take (OT-SES-942): 2 s of the session clock, then the connection ends without it, the code standing.
        await WaitUntil(
                () => connected.Server.Transport.CloseCode == SessionCloseCode.Overloaded,
                "the server claimed overloaded"
            )
            .ConfigureAwait(false);
        await Task.WhenAny(closeBoundArmed, connected.Server.Transport.WhenClosed)
            .Bound()
            .ConfigureAwait(false);
        loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);

        // If the server's close frame went out without aborting the socket while a client 4 MiB write is still
        // blocked on the wire (the server already stopped reading on Overloaded), the client's AcknowledgeCloseAsync
        // waits up to CloseSendTimeout on loop.Time before aborting its socket and releasing writes (OT-SES-942).
        // The bound may be armed after any one look at the clock, so the clock is advanced until the
        // client has closed.
        await WaitUntil(
                () =>
                {
                    if (connected.Client.Transport.WhenClosed.IsCompleted)
                    {
                        return true;
                    }

                    loop.Time.AdvanceIfTimerDueWithin(WebSocketDuplex.CloseSendTimeout);
                    return connected.Client.Transport.WhenClosed.IsCompleted;
                },
                "client closed"
            )
            .ConfigureAwait(false);
        await connected.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await WaitUntil(
                () =>
                {
                    if (writes.IsCompleted)
                    {
                        return true;
                    }

                    loop.Time.AdvanceIfTimerDueWithin(WebSocketDuplex.CloseSendTimeout);
                    return writes.IsCompleted;
                },
                "writes"
            )
            .ConfigureAwait(false);
        await writes.Bound().ConfigureAwait(false);

        // If writes drained into the loopback buffer before AcknowledgeCloseAsync's 2 s bound fired,
        // DisposeAsync waits on that ack against the frozen ManualTimeProvider until the clock advances.
        var dispose = connected.DisposeAsync().AsTask();
        await WaitUntil(
                () =>
                {
                    if (dispose.IsCompleted)
                    {
                        return true;
                    }

                    loop.Time.AdvanceIfTimerDueWithin(WebSocketDuplex.CloseSendTimeout);
                    return dispose.IsCompleted;
                },
                "connected dispose"
            )
            .ConfigureAwait(false);
        await dispose.Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_ScratchAndQueuedFramesShareOneCap()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await WaitAtRest(connected.Server).ConfigureAwait(false);
        var before = connected.Server.BufferedBytes;
        var payload = new byte[SessionLimits.MessagePayload];
        for (var i = 0; i < QueuedAtCapStreams; i++)
        {
            var stream = await connected
                .Client.Client.OpenCallAsync(
                    new Open(
                        "v1/items/chat/{id}",
                        [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                    ),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(
                    FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        var queued = before + (QueuedAtCapStreams * SessionLimits.MessagePayload);
        await WaitUntil(() => connected.Server.BufferedBytes >= queued, "queued budget")
            .ConfigureAwait(false);
        var fits = new byte[
            SessionLimits.SessionBufferedBytes
                - (QueuedAtCapStreams * SessionLimits.MessagePayload)
                - Margin
        ];
        await connected
            .Client.Socket.SendAsync(
                fits,
                WebSocketMessageType.Binary,
                endOfMessage: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await WaitUntil(
                () => connected.Server.BufferedBytes >= queued + fits.Length,
                "scratch beside the queued frames"
            )
            .ConfigureAwait(false);
        Expect.That(connected.Server.Server.CloseCode is null, "closed under the cap");
        await connected
            .Client.Socket.SendAsync(
                new byte[2 * Margin],
                WebSocketMessageType.Binary,
                endOfMessage: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_ScratchIsReleasedWhenTheStartedFrameDeadlineFires()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await WaitAtRest(connected.Server).ConfigureAwait(false);
        var before = connected.Server.BufferedBytes;
        var armed = loop.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds)
        );
        await connected
            .Client.Socket.SendAsync(
                new byte[ScratchBytes],
                WebSocketMessageType.Binary,
                endOfMessage: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await WaitUntil(
                () => connected.Server.BufferedBytes >= before + ScratchBytes,
                "scratch budget"
            )
            .ConfigureAwait(false);
        await armed.Within("started-frame deadline armed").ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds));
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
        await WaitUntil(() => connected.Server.BufferedBytes <= before, "budget after deadline")
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.BufferedBytes <= before,
            $"budget {connected.Server.BufferedBytes} baseline {before}"
        );
    }

    [Test]
    public async Task OtSes950_ScratchIsReleasedWhenTheMessageIsDispatched()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await pending.Bound().ConfigureAwait(false);
        await using var serverSession = server;
        await WaitAtRest(server).ConfigureAwait(false);
        var before = server.BufferedBytes;
        var message = Frames.SocketMessage(1, Frames.Get());
        const int First = 2;
        await raw.SendPartialBinaryAsync(message.AsMemory(0, First), CancellationToken.None)
            .Within("first fragment")
            .ConfigureAwait(false);
        await WaitUntil(() => server.BufferedBytes >= before + First, "scratch budget")
            .ConfigureAwait(false);
        await raw.SendFinalContinuationAsync(message.AsMemory(First), CancellationToken.None)
            .Within("final fragment")
            .ConfigureAwait(false);
        await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.End()), CancellationToken.None)
            .Within("end of request")
            .ConfigureAwait(false);
        _ = await raw.ReceiveBinaryAsync(CancellationToken.None)
            .Within("response to the dispatched message")
            .ConfigureAwait(false);
        await WaitUntil(() => server.BufferedBytes <= before, "budget after dispatch")
            .ConfigureAwait(false);
        Expect.That(
            server.BufferedBytes <= before,
            $"budget {server.BufferedBytes} baseline {before}"
        );
        Expect.That(server.Transport.CloseCode is null, "server closed");
    }

    /// <summary>
    /// Waits until <paramref name="server"/> holds no session budget. The handshake's last frame holds its
    /// bytes while it is on the wire (OT-SES-950) and the server releases them only when its write
    /// returns, which can be after the peer has read the frame and finished the handshake. A baseline read
    /// before that release includes the frame and then drops by its size.
    /// </summary>
    internal static Task WaitAtRest(WebSocketServerSession server) =>
        WaitUntil(() => server.BufferedBytes == 0, "budget at rest");

    internal static async Task WaitUntil(Func<bool> done, string what)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        while (!done())
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException($"{what} did not happen within {TestBounds.Seconds} s.");
            }

            await Task.Yield();
        }
    }
}
