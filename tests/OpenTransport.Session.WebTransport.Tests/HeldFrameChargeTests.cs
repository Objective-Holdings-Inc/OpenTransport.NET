using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-930: every frame a side holds, received or to send, counts its payload plus 64 bytes against the per-session byte
/// budget, from its first byte. The type byte and the length are inside the 64. A stream that waits for a frame holds one
/// byte, the byte it is about to pull; the control stream of each side always waits, so a session at rest holds 1 byte on
/// each side.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class HeldFrameChargeTests
{
    private const int Overhead = 64;
    private const int Declared = 1000;
    private const int Sent = 10;
    private const int Idle = 1;

    // Type OPEN, a two-byte length of 1,000 (0x43 0xE8), and 10 bytes of the payload.
    private static readonly byte[] Start = [0x10, 0x43, 0xE8, .. new byte[Sent]];

    /// <summary>
    /// The peer sends the header of an <c>OPEN</c> that declares 1,000 bytes and 10 of them. The read waits for the other
    /// 990, and holds the whole frame: 1,000 bytes and the 64, whatever the header counted.
    /// </summary>
    [Test]
    public async Task OtSes930_AFrameBeingReadIsChargedItsPayloadPlusSixtyFour()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var server = (WebTransportDuplex)connected.Server.Transport;
        await AtRestAsync(server).ConfigureAwait(false);
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await stream.WriteAsync(Start, CancellationToken.None).Bound().ConfigureAwait(false);
        await StreamSlotTests
            .WaitUntilAsync(() => server.BufferedBytes == Idle + Declared + Overhead)
            .ConfigureAwait(false);
    }

    /// <summary>A frame to send is held for its write: exactly the room it needs, and the write goes; one byte less, and it does not.</summary>
    [Test]
    public async Task OtSes930_AFrameToSendIsChargedItsPayloadPlusSixtyFour()
    {
        var open = Frames.Get();
        var charge = SessionLimits.HeldFrameCharge(open);

        await using (var loop = await Loopback.StartAsync().ConfigureAwait(false))
        {
            await using var connected = await loop.OpenAsync().ConfigureAwait(false);
            var client = (WebTransportDuplex)connected.Client.Transport;
            await AtRestAsync(client).ConfigureAwait(false);
            Leave(client, charge);
            var stream = await client
                .OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream.WriteAsync(open, CancellationToken.None).Bound().ConfigureAwait(false);
            Expect.That(client.CloseCode is null, $"closed {client.CloseCode}");
        }

        await using var tightLoop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var tight = await tightLoop.OpenAsync().ConfigureAwait(false);
        var tightClient = (WebTransportDuplex)tight.Client.Transport;
        await AtRestAsync(tightClient).ConfigureAwait(false);
        Leave(tightClient, charge - 1);
        var tightStream = await tightClient
            .OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        OperationCanceledException? refused = null;
        try
        {
            await tightStream
                .WriteAsync(open, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a frame that did not fit was written");
        Expect.That(
            tightClient.CloseCode == SessionCloseCode.Overloaded,
            $"the session closed with {tightClient.CloseCode}"
        );
    }

    /// <summary>
    /// A write the session already charged (the push and the record message hold payload plus 64 before they write): the
    /// transport holds nothing more for it, and refuses a charge above the frame's.
    /// </summary>
    [Test]
    public async Task OtSes930_AWriteTheSessionChargedIsNotChargedAgainAndNotMoreThanItsFrame()
    {
        var open = Frames.Get();
        var charge = SessionLimits.HeldFrameCharge(open);
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var client = (WebTransportDuplex)connected.Client.Transport;
        await AtRestAsync(client).ConfigureAwait(false);

        // The session holds the charge and no room is left: the write holds nothing and goes.
        Leave(client, 0);
        var stream = (IPrechargedWrite)
            await client.OpenStreamAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await stream
            .WriteChargedAsync(open, charge, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        Expect.That(client.CloseCode is null, $"closed {client.CloseCode}");
        Expect.That(
            client.BufferedBytes == SessionLimits.SessionBufferedBytes,
            $"{client.BufferedBytes} bytes held after the write"
        );

        ArgumentOutOfRangeException? refused = null;
        try
        {
            await stream
                .WriteChargedAsync(open, charge + 1, CancellationToken.None)
                .AsTask()
                .Bound()
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a charge above the frame's was taken");
    }

    /// <summary>Whole frames, a FIN inside a frame, a reset inside a frame: the budget is back at rest after each.</summary>
    [Test]
    public async Task OtSes930_TheBudgetIsAtRestAfterAWholeFrameAFinInsideAFrameAndAResetInsideAFrame()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var server = (WebTransportDuplex)connected.Server.Transport;
        var client = (WebTransportDuplex)connected.Client.Transport;
        await AtRestAsync(server).ConfigureAwait(false);
        await AtRestAsync(client).ConfigureAwait(false);

        await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        await AtRestAsync(server).ConfigureAwait(false);
        await AtRestAsync(client).ConfigureAwait(false);

        var finished = await client
            .OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await finished.WriteAsync(Start, CancellationToken.None).Bound().ConfigureAwait(false);
        await StreamSlotTests
            .WaitUntilAsync(() => server.BufferedBytes == Idle + Declared + Overhead)
            .ConfigureAwait(false);
        await finished.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await AtRestAsync(server).ConfigureAwait(false);

        var reset = await client
            .OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await reset.WriteAsync(Start, CancellationToken.None).Bound().ConfigureAwait(false);
        await StreamSlotTests
            .WaitUntilAsync(() => server.BufferedBytes == Idle + Declared + Overhead)
            .ConfigureAwait(false);
        await reset
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await AtRestAsync(server).ConfigureAwait(false);
    }

    /// <summary>
    /// The first byte of a frame is held before it is pulled and the other 63 once it has come: a budget with room for the
    /// first byte alone closes the session <c>overloaded</c> when the byte arrives.
    /// </summary>
    [Test]
    public async Task OtSes930_AFrameWhoseSixtyFourBytesDoNotFitClosesOverloaded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var server = (WebTransportDuplex)connected.Server.Transport;
        await AtRestAsync(server).ConfigureAwait(false);
        Leave(server, 1);
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        // The type byte alone: the 63 bytes that complete the 64 are the only hold left to make.
        await stream
            .WriteAsync(new byte[] { 0x10 }, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await StreamSlotTests
            .WaitUntilAsync(() => server.CloseCode == SessionCloseCode.Overloaded)
            .ConfigureAwait(false);
    }

    /// <summary>The session at rest: the control stream of the side waits for a frame, and holds the byte it will pull.</summary>
    private static Task AtRestAsync(WebTransportDuplex duplex) =>
        StreamSlotTests.WaitUntilAsync(() => duplex.BufferedBytes == Idle);

    /// <summary>Holds the session's budget so that exactly <paramref name="room"/> bytes are free.</summary>
    private static void Leave(WebTransportDuplex duplex, int room) =>
        Expect.That(
            duplex.Budget.TryHold(SessionLimits.SessionBufferedBytes - duplex.BufferedBytes - room),
            "the budget could not be held down to the room"
        );
}
