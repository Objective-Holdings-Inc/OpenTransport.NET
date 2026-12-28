using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using NetWebSocket = System.Net.WebSockets.WebSocket;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A <see cref="WebSocketDuplex"/> under test and a bare WebSocket as its peer, over one loopback connection and with no
/// session layer on either side: the test plays the protocol layer of the duplex and the whole of the peer. The peer sends
/// and reads whole session messages (a stream id and one frame).
/// </summary>
internal sealed class RawPeer : IAsyncDisposable
{
    private readonly NetWebSocket _peer;
    private readonly TcpClient _peerTcp;
    private readonly byte[] _buffer = new byte[64 * 1024];

    private RawPeer(
        WebSocketDuplex subject,
        NetWebSocket peer,
        TcpClient peerTcp,
        ManualTimeProvider time
    )
    {
        Subject = subject;
        _peer = peer;
        _peerTcp = peerTcp;
        Time = time;
    }

    internal WebSocketDuplex Subject { get; }

    internal ManualTimeProvider Time { get; }

    /// <summary>The stream ids of the RESET frames the subject sent, in the order the peer read them.</summary>
    internal System.Collections.Generic.List<ulong> Resets { get; } = [];

    /// <summary>The stream id and code of each RESET frame the subject sent, in the order the peer read them.</summary>
    internal System.Collections.Generic.List<(
        ulong StreamId,
        StreamResetCode Code
    )> ResetEvents { get; } = [];

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The RawPeer owns both TCP clients and disposes them."
    )]
    internal static async Task<RawPeer> StartAsync(
        bool subjectIsServer,
        int sessionBufferBytes = SessionLimits.SessionBufferedBytes
    )
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var subjectTcp = new TcpClient();
        TcpClient? peerTcp = null;
        try
        {
            var accept = listener.AcceptTcpClientAsync();
            await subjectTcp
                .ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)
                .Bound()
                .ConfigureAwait(false);
            peerTcp = await accept.Bound().ConfigureAwait(false);
        }
        catch
        {
            peerTcp?.Dispose();
            subjectTcp.Dispose();
            throw;
        }

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var wire = WebSocketWire.Create(
            subjectTcp.GetStream(),
            isServer: subjectIsServer,
            ProtocolTokens.MessagePack,
            subjectTcp
        );
        var subject = subjectIsServer
            ? WebSocketDuplex.ForServer(
                wire,
                SessionCodecKind.MessagePack,
                time,
                TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                time,
                pingInterval: null,
                sessionBufferBytes
            )
            : WebSocketDuplex.ForClient(wire, SessionCodecKind.MessagePack, time, time);
        var peer = NetWebSocket.CreateFromStream(
            peerTcp.GetStream(),
            new WebSocketCreationOptions
            {
                IsServer = !subjectIsServer,
                SubProtocol = ProtocolTokens.MessagePack,
                KeepAliveInterval = Timeout.InfiniteTimeSpan,
            }
        );
        return new RawPeer(subject, peer, peerTcp, time);
    }

    /// <summary>Sends one session message: the stream id and the frame.</summary>
    internal Task SendAsync(ulong streamId, ReadOnlyMemory<byte> frame) =>
        _peer
            .SendAsync(
                Frames.SocketMessage(streamId, frame.Span),
                WebSocketMessageType.Binary,
                endOfMessage: true,
                CancellationToken.None
            )
            .Bound();

    /// <summary>Reads the next session message of the subject; null when the subject closed the WebSocket.</summary>
    internal async Task<(ulong StreamId, SessionFrame Frame)?> ReceiveAsync()
    {
        var length = 0;
        while (true)
        {
            var result = await _peer
                .ReceiveAsync(_buffer.AsMemory(length), CancellationToken.None)
                .AsTask()
                .Bound()
                .ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            length += result.Count;
            if (!result.EndOfMessage)
            {
                continue;
            }

            var reason = WebsocketMessage.TryRead(
                _buffer.AsSpan(0, length),
                SessionLimits.MessagePayload,
                out var streamId,
                out var frame
            );
            Expect.That(reason == FrameReason.None && frame is not null, $"message {reason}");
            if (frame!.Type == FrameType.Reset)
            {
                Resets.Add(streamId);
                ResetEvents.Add(
                    (streamId, StreamResetCodeExtensions.FromByte(frame.ResetCode ?? 0))
                );
            }

            return (streamId, frame);
        }
    }

    /// <summary>The peer's close frame: nothing more is sent after it.</summary>
    internal Task CloseAsync(SessionCloseCode code) =>
        _peer
            .CloseOutputAsync(
                WebSocketCloseCodes.ToSocket(code),
                code.ToReason(),
                CancellationToken.None
            )
            .Bound();

    public async ValueTask DisposeAsync()
    {
        await Subject.DisposeAsync().Within("subject dispose").ConfigureAwait(false);
        _peer.Dispose();
        _peerTcp.Dispose();
    }
}
