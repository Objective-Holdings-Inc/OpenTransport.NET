using System;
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

    [Test]
    public async Task OtSes950_ResetReleasesQueuedBudget()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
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
        var payload = new byte[SessionLimits.MessagePayload];
        try
        {
            foreach (var chat in chats)
            {
                await chat.WriteAsync(
                        FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                        CancellationToken.None
                    )
                    .Bound()
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The session close cancelled the write that passed the 16 MiB cap.
        }

        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
    }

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
