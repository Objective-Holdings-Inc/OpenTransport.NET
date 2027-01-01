using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// The client's refresh wait counts on the monotonic clock (OT-SES-258): a step of the wall clock neither delays the refresh
// nor makes a wait a system timer cannot take.
internal sealed partial class ClientRefreshFaultTests
{
    private static readonly TimeSpan ClockQuiet = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan ClockWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A lifetime of one hour puts the refresh at 48 minutes. The wall clock steps back by 60 days, as a time service or a
    /// restored machine does, while the refresh is armed: the refresh is still sent at 48 minutes of the monotonic
    /// clock, and the re-arm never asks the timer for a wait of about 60 days.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes258_AWallClockStepBackDoesNotMoveTheRefresh()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) => new ValueTask<string?>("member-" + Interlocked.Increment(ref calls))
        );
        await HandshakeAsync(pair, client, TimeSpan.FromHours(1)).ConfigureAwait(false);

        time.StepWallClock(TimeSpan.FromDays(-60));
        time.Advance(TimeSpan.FromMinutes(47));
        var next = pair.Server.Control.ReadAsync(CancellationToken.None).AsTask();
        await Task.Delay(ClockQuiet).ConfigureAwait(false);
        Expect.That(!next.IsCompleted, "the refresh was sent before it was due");

        time.Advance(TimeSpan.FromMinutes(1));
        var sent = Read(pair, await next.WaitAsync(ClockWait).ConfigureAwait(false));
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        Expect.That(pair.Client.CloseCode is null, $"client closed {pair.Client.CloseCode}");
    }
}
