using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// The scenarios of <c>websocket.json</c> for the client side of OT-SES-922 and OT-SES-923. The duplex of a client is
/// driven the way its protocol layer drives it, and a bare WebSocket plays the server, so the server's answers (or their
/// absence) are the test's own.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class ClientResetRuleTests
{
    [Test]
    public async Task OtSes922_AResetFromTheServerForAnIdTheClientNeverOpenedClosesTheClient()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: false)
            .ConfigureAwait(false);
        await peer.SendAsync(5, Frames.Reset(StreamResetCode.Cancel)).ConfigureAwait(false);

        await LoopbackTests
            .WaitForClose(peer.Subject, SessionCloseCode.ProtocolViolation, "client")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes923_AResetSentAfterThePeersTerminalFrameHoldsNoId()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: false)
            .ConfigureAwait(false);

        // The server's PROBLEM 418 is the terminal frame of its direction; the client's RESET frame-error after it waits for
        // nothing, so 1,025 of them (more than the 1,024) leave the session open although the server answers none.
        for (var call = 1UL; call <= 1025; call++)
        {
            var stream = await OpenAsync(peer, call).ConfigureAwait(false);
            await peer.SendAsync(call, Problem418()).ConfigureAwait(false);
            var read = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            Expect.That(
                Frames.Read(read).Type == FrameType.Problem,
                $"call {call} read {Frames.Read(read).Type}"
            );
            await stream
                .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
        Expect.That(
            peer.Subject.AwaitingResetIds == 0,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );
        _ = await OpenAsync(peer, 1026).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes923_TheClientThatWouldHold1025IdsClosesOverloadedInsteadOfSendingTheReset()
    {
        await using var peer = await RawPeer
            .StartAsync(subjectIsServer: false)
            .ConfigureAwait(false);

        // The server's HELLO on an operation stream, whose direction is still open (OT-SES-105): the client resets each
        // stream frame-error and the server answers none of the resets.
        for (var call = 1UL; call <= 1024; call++)
        {
            var stream = await OpenAsync(peer, call).ConfigureAwait(false);
            await peer.SendAsync(call, Frames.Hello("2.1")).ConfigureAwait(false);
            _ = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            await stream
                .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        Expect.That(peer.Subject.CloseCode is null, $"closed {peer.Subject.CloseCode}");
        Expect.That(
            peer.Subject.AwaitingResetIds == 1024,
            $"{peer.Subject.AwaitingResetIds} ids wait"
        );

        var last = await OpenAsync(peer, 1025).ConfigureAwait(false);
        await peer.SendAsync(1025, Frames.Hello("2.1")).ConfigureAwait(false);
        _ = await last.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await last.ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await LoopbackTests
            .WaitForClose(peer.Subject, SessionCloseCode.Overloaded, "client")
            .ConfigureAwait(false);

        // The RESET that would have been the 1,025th was never sent: the peer reads 1,024 of them, then the close.
        while (await peer.ReceiveAsync().ConfigureAwait(false) is not null) { }

        Expect.That(
            peer.Resets.Count == 1024 && !peer.Resets.Contains(1025),
            $"{peer.Resets.Count} RESET frames, one for 1025: {peer.Resets.Contains(1025)}"
        );
    }

    /// <summary>Opens call <paramref name="id"/> the way the protocol layer does (an <c>OPEN</c>), and reads it as the server.</summary>
    private static async Task<IDuplexStream> OpenAsync(RawPeer peer, ulong id)
    {
        var stream = await peer
            .Subject.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        // The RESET frames of the calls before this one may still be ahead of its OPEN on the wire.
        (ulong StreamId, SessionFrame Frame)? open;
        do
        {
            open = await peer.ReceiveAsync().ConfigureAwait(false);
        } while (open is { Frame.Type: FrameType.Reset });

        Expect.That(
            open is { Frame.Type: FrameType.Open } && open.Value.StreamId == id,
            $"the server read {open?.Frame.Type} on {open?.StreamId}, expected an OPEN on {id}"
        );
        return stream;
    }

    private static byte[] Problem418() =>
        FrameBytes.Encode(
            FrameType.Problem,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteProblem(
                    codec,
                    output,
                    new Problem(null, [], 418, "teapot", ProblemCodes.TypePrefix + "teapot")
                )
        );
}
