using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-264: a lost connection releases the client's WebTransport session, which closes it with error code 0 and no
/// reason (the form that is <c>going-away</c>, OT-SES-242), records the code at once, and ends the streams.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class LostConnectionTests
{
    [Test]
    public async Task OtSes264_ALostConnectionEndsTheCallsAndClosesWithNoCode()
    {
        var stall = new StallHandler();
        await using var loop = await Loopback.StartAsync(stall).ConfigureAwait(false);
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
        await stall.Started.Bound().ConfigureAwait(false);

        ((ILostConnection)connected.Client.Transport).LoseConnection();
        Expect.That(
            connected.Client.Transport.CloseCode == SessionCloseCode.GoingAway,
            $"recorded {connected.Client.Transport.CloseCode?.ToReason() ?? "null"}"
        );

        await connected
            .Client.Transport.WhenClosed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        await connected
            .Server.Transport.WhenClosed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.Transport.CloseCode == SessionCloseCode.GoingAway,
            $"server {connected.Server.Transport.CloseCode?.ToReason() ?? "null"}"
        );
        var closed = await connected
            .Server.Session.Closed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            closed.ErrorCode == 0 && closed.Reason.Length == 0,
            $"the server read the close {closed.ErrorCode} \"{closed.Reason}\""
        );
        var read = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(read.Length == 0, "the call did not end");
    }
}
