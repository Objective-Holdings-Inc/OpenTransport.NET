using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Strict client reset rules of OT-SES-342 and OT-SES-500 over a real WebTransport loopback: a raw
/// <see cref="WebTransportListener"/> plays the server, writes terminal frames atomically with <c>FIN</c>
/// (<c>completeWrites: true</c>), and verifies stream 1's own <see cref="WebTransportStream.ReadsClosed"/> and
/// <see cref="WebTransportStream.WritesClosed"/> separately from a follow-up stream 2 (OT-SES-350).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class ClientOverStreamResetTests
{
    [Test]
    [Arguments("problem-418")]
    [Arguments("local-problem")]
    [Arguments("end-without-message")]
    public async Task OtSes342_OverStreamRefusalSendsNoResetStreamOrStopSending(string kind)
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(serverStream).ConfigureAwait(false);

        var reply = kind switch
        {
            "problem-418" => Problem418(),
            "local-problem" => LocalProblem(),
            "end-without-message" => Frames.End(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await serverStream
            .WriteAsync(reply, completeWrites: true, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(read.Length > 0, $"{kind}: empty read");
        await clientStream
            .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .StopSendingAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectCleanCloseAsync(
                serverStream.ReadsClosed,
                $"{kind} server ReadsClosed (RESET_STREAM)"
            )
            .ConfigureAwait(false);
        await ExpectCleanCloseAsync(
                serverStream.WritesClosed,
                $"{kind} server WritesClosed (STOP_SENDING)"
            )
            .ConfigureAwait(false);
        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>operations.json::wt-client-resets-half-open-record-on-refused-problem</c>.</summary>
    [Test]
    public async Task OtSes342_HalfOpenRecordRefusalSendsResetStreamOnly()
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        var openBuf = new byte[4096];
        var got = await serverStream
            .ReadAsync(openBuf, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(got > 0, "expected OPEN");

        // PROBLEM 418 + FIN, no STOP_SENDING from server.
        await serverStream
            .WriteAsync(Problem418(), completeWrites: true, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(Frames.Read(read).Type == FrameType.Problem, "expected PROBLEM");
        await clientStream
            .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectAbortedAsync(
                serverStream.ReadsClosed,
                StreamResetCode.FrameError,
                "RESET_STREAM"
            )
            .ConfigureAwait(false);
        await ExpectCleanCloseAsync(
                serverStream.WritesClosed,
                "server WritesClosed (no STOP_SENDING)"
            )
            .ConfigureAwait(false);
        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>operations.json::wt-client-stops-sending-on-refused-problem-without-fin</c>.</summary>
    [Test]
    public async Task OtSes342_RefusedProblemWithoutFinSendsStopSendingOnlyAndDoesNotBlock()
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(serverStream).ConfigureAwait(false);

        // Well-framed PROBLEM 418 WITHOUT FIN.
        await serverStream
            .WriteAsync(Problem418(), completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(Frames.Read(read).Type == FrameType.Problem, "expected PROBLEM");
        await clientStream
            .StopSendingAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectAbortedAsync(
                serverStream.WritesClosed,
                StreamResetCode.FrameError,
                "STOP_SENDING"
            )
            .ConfigureAwait(false);
        await ExpectCleanCloseAsync(
                serverStream.ReadsClosed,
                "server ReadsClosed (no RESET_STREAM)"
            )
            .ConfigureAwait(false);
        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>framing.json::client-resets-malformed-end-after-client-end</c>.</summary>
    [Test]
    public async Task OtSes342_MalformedEndWithoutFinSendsStopSendingFrameErrorOnly()
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(serverStream).ConfigureAwait(false);

        await serverStream
            .WriteAsync(
                new byte[] { 0x12, 0x01, 0x00 },
                completeWrites: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            read.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameLength, $"got {reason}");
        await clientStream
            .StopSendingAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectAbortedAsync(
                serverStream.WritesClosed,
                StreamResetCode.FrameError,
                "STOP_SENDING"
            )
            .ConfigureAwait(false);
        await ExpectCleanCloseAsync(
                serverStream.ReadsClosed,
                "server ReadsClosed (no RESET_STREAM)"
            )
            .ConfigureAwait(false);
        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>framing.json::client-resets-oversized-problem-after-client-end</c>.</summary>
    [Test]
    public async Task OtSes342_OversizedProblemHeaderWithoutFinSendsStopSendingTooLargeOnly()
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(serverStream).ConfigureAwait(false);

        await serverStream
            .WriteAsync(
                new byte[] { 0x13, 0x80, 0x01, 0x00, 0x01 },
                completeWrites: false,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            read.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameTooLarge, $"got {reason}");
        await clientStream
            .StopSendingAsync(StreamResetCode.TooLarge, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectAbortedAsync(
                serverStream.WritesClosed,
                StreamResetCode.TooLarge,
                "STOP_SENDING"
            )
            .ConfigureAwait(false);
        await ExpectCleanCloseAsync(
                serverStream.ReadsClosed,
                "server ReadsClosed (no RESET_STREAM)"
            )
            .ConfigureAwait(false);
        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>framing.json::fin-without-end-from-server</c> (RFC 9000 §3.5: STOP_SENDING optional, RESET_STREAM forbidden).</summary>
    [Test]
    public async Task OtSes342_FinWithoutEndForbidsResetStreamAndDoesNotHang()
    {
        await using var peer = await RawWebTransportServer.StartAsync().ConfigureAwait(false);
        var clientStream = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await clientStream.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);

        await using var serverStream = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(serverStream).ConfigureAwait(false);
        serverStream.CompleteWrites();

        var read = await clientStream
            .ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(read.Length == 0, $"expected FIN, got {read.Length} bytes");
        await clientStream
            .StopSendingAsync(StreamResetCode.FrameError, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await ExpectCleanCloseAsync(
                serverStream.ReadsClosed,
                "server ReadsClosed (no RESET_STREAM)"
            )
            .ConfigureAwait(false);
        try
        {
            await serverStream.WritesClosed.Bound().ConfigureAwait(false);
        }
        catch (WebTransportException ex)
        {
            var code = WebTransportFrameStream.PeerResetCode(ex);
            Expect.That(code == StreamResetCode.FrameError, $"mismatched STOP_SENDING code {code}");
        }

        await VerifyFollowUpStreamAsync(peer).ConfigureAwait(false);
    }

    private static async Task DrainToFinAsync(WebTransportStream stream)
    {
        var buffer = new byte[4096];
        while (
            await stream.ReadAsync(buffer, CancellationToken.None).Bound().ConfigureAwait(false) > 0
        ) { }
    }

    private static async Task ExpectCleanCloseAsync(Task side, string label)
    {
        try
        {
            await side.Bound().ConfigureAwait(false);
        }
        catch (WebTransportException ex)
        {
            throw new InvalidOperationException(
                $"{label}: expected clean close, got {ex.Error} code={ex.StreamErrorCode}",
                ex
            );
        }
    }

    private static async Task ExpectAbortedAsync(Task side, StreamResetCode expected, string label)
    {
        try
        {
            await side.Bound().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"{label}: expected abort {expected}, got clean close"
            );
        }
        catch (WebTransportException ex)
        {
            var actual = WebTransportFrameStream.PeerResetCode(ex);
            Expect.That(
                actual == expected,
                $"{label}: expected {expected}, got {actual} ({ex.Error})"
            );
        }
    }

    private static async Task VerifyFollowUpStreamAsync(RawWebTransportServer peer)
    {
        var client2 = await peer
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await client2
            .WriteAsync(Frames.Get(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await client2
            .WriteAsync(Frames.End(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await client2.FinishAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        await using var server2 = await peer.AcceptAsync().ConfigureAwait(false);
        await DrainToFinAsync(server2).ConfigureAwait(false);
        await server2
            .WriteAsync(Frames.End(), completeWrites: true, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var end2 = Frames.Read(
            await client2.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end2.Type == FrameType.End, $"stream 2 got {end2.Type}");
        Expect.That(peer.Client.CloseCode is null, $"client closed {peer.Client.CloseCode}");
    }

    private static byte[] Problem418() =>
        FrameBytes.Encode(
            FrameType.Problem,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteProblem(
                    codec,
                    output,
                    new Problem(null, [], 418, "teapot", "about:blank")
                )
        );

    private static byte[] LocalProblem() =>
        FrameBytes.Encode(
            FrameType.Problem,
            SessionCodecKind.MessagePack,
            (codec, output) =>
                ProtocolCodec.WriteProblem(
                    codec,
                    output,
                    new Problem(
                        null,
                        [],
                        503,
                        "token-provider-failed",
                        ProblemCodes.TypePrefix + "token-provider-failed"
                    )
                )
        );

    private sealed class RawWebTransportServer : IAsyncDisposable
    {
        private readonly X509Certificate2 _certificate;
        private readonly WebTransportListener _listener;
        private readonly WebTransportSession _serverSession;
        private readonly WebTransportSession _clientSession;
        private readonly WebTransportStream _serverControl;

        private RawWebTransportServer(
            X509Certificate2 certificate,
            WebTransportListener listener,
            WebTransportSession serverSession,
            WebTransportSession clientSession,
            WebTransportStream serverControl,
            WebTransportDuplex client
        )
        {
            _certificate = certificate;
            _listener = listener;
            _serverSession = serverSession;
            _clientSession = clientSession;
            _serverControl = serverControl;
            Client = client;
        }

        internal WebTransportDuplex Client { get; }

        internal static async Task<RawWebTransportServer> StartAsync()
        {
            var cert = LoopbackCertificate.Create();
            var listener = await WebTransportListener
                .ListenAsync(
                    new WebTransportListenerOptions
                    {
                        ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                        ServerCertificate = cert,
                    }
                )
                .Bound()
                .ConfigureAwait(false);
            var accept = listener.AcceptAsync().AsTask();
            var clientOptions = new WebTransportClientOptions();
            clientOptions.ServerCertificateHashes.Add(SHA256.HashData(cert.RawData));
            clientOptions.Protocols.Add(ProtocolTokens.MessagePack);
            clientOptions.Headers.Add(
                new KeyValuePair<string, string>("origin", "https://app.example")
            );
            var uri = new Uri($"https://127.0.0.1:{listener.LocalEndPoint.Port}/desk");
            var connect = WebTransportSession.ConnectAsync(uri, clientOptions).AsTask();
            var request = await accept.Bound().ConfigureAwait(false);
            var serverSession = await request
                .AcceptAsync(ProtocolTokens.MessagePack)
                .Bound()
                .ConfigureAwait(false);
            var clientSession = await connect.Bound().ConfigureAwait(false);
            var clientControl = await clientSession
                .OpenBidirectionalStreamAsync()
                .Bound()
                .ConfigureAwait(false);
            var acceptControl = serverSession.AcceptStreamAsync().AsTask();
            await clientControl.WriteAsync(new byte[] { 0x01, 0x00 }).Bound().ConfigureAwait(false);
            var serverControl = await acceptControl.Bound().ConfigureAwait(false);
            var duplex = WebTransportDuplex.ForClient(
                clientSession,
                SessionCodecKind.MessagePack,
                clientControl,
                TimeProvider.System
            );
            return new RawWebTransportServer(
                cert,
                listener,
                serverSession,
                clientSession,
                serverControl,
                duplex
            );
        }

        internal Task<WebTransportStream> AcceptAsync() =>
            _serverSession.AcceptStreamAsync().AsTask().Bound();

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().Within("client duplex dispose").ConfigureAwait(false);
            await _serverControl
                .DisposeAsync()
                .Within("server control dispose")
                .ConfigureAwait(false);
            await _clientSession
                .DisposeAsync()
                .Within("client session dispose")
                .ConfigureAwait(false);
            await _serverSession
                .DisposeAsync()
                .Within("server session dispose")
                .ConfigureAwait(false);
            await _listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
            _certificate.Dispose();
        }
    }
}
