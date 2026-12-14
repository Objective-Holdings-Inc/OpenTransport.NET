using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-264: a lost connection closes the client's side of the WebSocket with no status code, which the server reads as
/// <c>going-away</c> (OT-SES-940), records the code at once, and ends the streams, so a call that had not ended ends.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class LostConnectionTests
{
    [Test]
    public async Task OtSes264_ALostConnectionEndsTheCallsAndClosesWithNoCode()
    {
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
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

        ((ILostConnection)connected.Client.Transport).LoseConnection();
        Expect.That(
            connected.Client.Transport.CloseCode == SessionCloseCode.GoingAway,
            $"recorded {connected.Client.Transport.CloseCode?.ToReason() ?? "null"}"
        );

        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.GoingAway, "client")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
        // A close frame with no body is read as a normal closure with no description; a session close code would carry its
        // own status and its name as the reason (OT-SES-240).
        var socket = ((WebSocketDuplex)connected.Server.Transport).Socket;
        Expect.That(
            socket.CloseStatus == WebSocketCloseStatus.NormalClosure
                && string.IsNullOrEmpty(socket.CloseStatusDescription),
            $"the server read the close {socket.CloseStatus} \"{socket.CloseStatusDescription}\""
        );
        var read = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(read.Length == 0, "the call did not end");
    }
}
