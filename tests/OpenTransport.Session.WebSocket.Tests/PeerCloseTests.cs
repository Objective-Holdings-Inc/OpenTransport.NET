using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class PeerCloseTests
{
    /// <summary>
    /// What the server wrote before its close is the client's to read (OpenTransport.NET-archive#176): a <c>REFRESHED</c>
    /// followed at once by <c>internal-error</c> (OT-SES-260) still accepts the refresh.
    /// </summary>
    [Test]
    public async Task AControlFrameReceivedBeforeThePeersCloseIsStillRead()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: false)
            .ConfigureAwait(false);
        var sent = Frames.Hello("2.1");

        await peer.SendAsync(0, sent).ConfigureAwait(false);
        await peer.CloseAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        // WhenClosed completes before the streams are ended, so a read after it could still find the frame. The accepted
        // streams end after them: the read below comes after whatever the close does to the control stream.
        await using var accepted = peer
            .Subject.AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator();
        Expect.That(
            !await accepted
                .MoveNextAsync()
                .AsTask()
                .Within("the peer's close")
                .ConfigureAwait(false),
            "a client accepted a stream"
        );

        var read = await peer
            .Subject.Control.ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(read.Span.SequenceEqual(sent), $"read {read.Length} bytes of {sent.Length}");
        var end = await peer
            .Subject.Control.ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(end.IsEmpty, "the stream did not end after the frame");
        Expect.That(peer.Subject.BufferedBytes == 0, $"{peer.Subject.BufferedBytes} bytes held");
    }
}
