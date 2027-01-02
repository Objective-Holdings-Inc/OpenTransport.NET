// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A tiny RFC 6455 client for hostile cases. It does not auto-pong, so a silent peer is this
/// client after <see cref="ConnectReadyAsync"/> when the test stops reading.
/// </summary>
internal sealed class Rfc6455Client : IAsyncDisposable
{
    private byte[] _lastHead = [];

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);
    private int _disposed;

    private Rfc6455Client(TcpClient tcp, NetworkStream stream)
    {
        _tcp = tcp;
        _stream = stream;
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller disposes the client, which owns the TcpClient."
    )]
    internal static Task<Rfc6455Client> ConnectReadyAsync(Loopback loop) =>
        ConnectReadyAsync(loop.Port, "/desk-ws");

    internal static async Task<Rfc6455Client> ConnectReadyAsync(int port, string path)
    {
        var client = await ConnectUpgradedAsync(port, path).ConfigureAwait(false);
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            await client
                .SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            _ = await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);
            await client
                .SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("member")),
                    bound.Token
                )
                .ConfigureAwait(false);
            _ = await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<Rfc6455Client> ConnectUpgradedAsync(int port, string path)
    {
        var (client, status) = await TryConnectUpgradedAsync(port, path).ConfigureAwait(false);
        return client ?? throw new IOException($"The upgrade was not 101: {status}");
    }

    /// <summary>The upgraded client on 101; on any other status, no client and that status.</summary>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller disposes the client, which owns the TcpClient."
    )]
    internal static async Task<(Rfc6455Client? Client, int Status)> TryConnectUpgradedAsync(
        int port,
        string path
    )
    {
        var tcp = new TcpClient();
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port, bound.Token)
                .AsTask()
                .Within("rfc6455 connect")
                .ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        var client = new Rfc6455Client(tcp, tcp.GetStream());
        try
        {
            var status = await client.UpgradeAsync(path, bound.Token).ConfigureAwait(false);
            if (status == 101)
            {
                return (client, status);
            }

            await client.DisposeAsync().ConfigureAwait(false);
            return (null, status);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal void StopReading()
    {
        // The test holds the socket open and does not read, so it never answers a PING.
    }

    internal Task SendBinaryAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => SendFrameAsync(opcode: 0x2, payload, fin: true, cancellationToken);

    internal Task SendTextAsync(string text, CancellationToken cancellationToken) =>
        SendFrameAsync(opcode: 0x1, Encoding.UTF8.GetBytes(text), fin: true, cancellationToken);

    internal Task SendPartialBinaryAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => SendFrameAsync(opcode: 0x2, payload, fin: false, cancellationToken);

    internal Task SendContinuationAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => SendFrameAsync(opcode: 0x0, payload, fin: false, cancellationToken);

    internal Task SendFinalContinuationAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => SendFrameAsync(opcode: 0x0, payload, fin: true, cancellationToken);

    internal Task SendCloseAsync(ushort? code, string reason, CancellationToken cancellationToken)
    {
        if (code is null)
        {
            return SendFrameAsync(
                opcode: 0x8,
                ReadOnlyMemory<byte>.Empty,
                fin: true,
                cancellationToken
            );
        }

        var reasonBytes = Encoding.UTF8.GetBytes(reason);
        var payload = new byte[2 + reasonBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, code.Value);
        reasonBytes.CopyTo(payload.AsSpan(2));
        return SendFrameAsync(opcode: 0x8, payload, fin: true, cancellationToken);
    }

    /// <summary>
    /// Reads and drops what the server still sends until the connection has ended: end of stream, or a reset. A
    /// connection the server keeps open does not end within the bound.
    /// </summary>
    internal async Task ReceiveEndOfConnectionAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[256];
        try
        {
            while (await _stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) != 0)
            {
                // A ping or the close frame.
            }
        }
        catch (IOException)
        {
            // The connection was reset.
        }
    }

    internal Task SendPongAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken
    ) => SendFrameAsync(opcode: 0xA, payload, fin: true, cancellationToken);

    /// <summary>Sends a ping without waiting for a pong (the peer may be holding the write lock).</summary>
    internal Task SendPingAsync(CancellationToken cancellationToken) =>
        SendFrameAsync(opcode: 0x9, ReadOnlyMemory<byte>.Empty, fin: true, cancellationToken);

    /// <summary>
    /// Sends a ping and reads its pong. The server reads in order, so it has then read everything sent before the ping.
    /// A message or a close before the pong is an error.
    /// </summary>
    internal async Task PingRoundTripAsync(CancellationToken cancellationToken)
    {
        await SendPingAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var (opcode, _) = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (opcode == 0xA)
            {
                return;
            }

            if (opcode is 0x2 or 0x8)
            {
                throw new IOException($"The server sent opcode {opcode} before the pong.");
            }
        }
    }

    /// <summary>Reads to the next ping frame and returns its payload. A close frame first is an error.</summary>
    internal async Task<byte[]> ReceivePingAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var (opcode, payload) = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (opcode == 0x9)
            {
                // The keep-alive ping is exactly 89 00: FIN, opcode 9, unmasked, no payload (OT-SES-940).
                if (_lastHead is not [0x89, 0x00])
                {
                    throw new IOException(
                        $"The ping frame starts {_lastHead[0]:x2} {_lastHead[1]:x2}, not 89 00."
                    );
                }

                return payload;
            }

            if (opcode == 0x8)
            {
                throw new IOException("The peer closed the WebSocket before it sent a ping.");
            }
        }
    }

    internal async Task<byte[]> ReceiveBinaryAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var (opcode, payload) = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (opcode == 0x2)
            {
                return payload;
            }

            if (opcode == 0x8)
            {
                var close = ParseClose(payload);
                throw new IOException(
                    $"The peer closed the WebSocket: {close.Code} {close.Reason}"
                );
            }
        }
    }

    internal async Task<WebSocketPeerClose> ReceiveCloseAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var (opcode, payload) = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (opcode == 0x8)
            {
                return ParseClose(payload);
            }
        }
    }

    private static WebSocketPeerClose ParseClose(byte[] payload)
    {
        if (payload.Length == 0)
        {
            return new WebSocketPeerClose(null, "");
        }

        if (payload.Length < 2)
        {
            throw new IOException("The close payload was truncated.");
        }

        var code = BinaryPrimitives.ReadUInt16BigEndian(payload);
        var reason =
            payload.Length == 2 ? "" : Encoding.UTF8.GetString(payload, 2, payload.Length - 2);
        return new WebSocketPeerClose(code, reason);
    }

    /// <summary>
    /// Reads to the close frame and returns the binary messages that came before it. It ignores
    /// ping, text and continuation frames, which is enough for a bounded test.
    /// </summary>
    internal async Task<(List<byte[]> Messages, WebSocketPeerClose Close)> ReceiveToCloseAsync(
        CancellationToken cancellationToken
    )
    {
        var messages = new List<byte[]>();
        while (true)
        {
            var (opcode, payload) = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (opcode == 0x2)
            {
                messages.Add(payload);
            }
            else if (opcode == 0x8)
            {
                return (messages, ParseClose(payload));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _write.Dispose();
    }

    private async Task<int> UpgradeAsync(string path, CancellationToken cancellationToken)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var text = new StringBuilder();
        var port = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Port;
        text.Append("GET ").Append(path).Append(" HTTP/1.1\r\n");
        text.Append("Host: 127.0.0.1:").Append(port).Append("\r\n");
        text.Append("Upgrade: websocket\r\n");
        text.Append("Connection: Upgrade\r\n");
        text.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
        text.Append("Sec-WebSocket-Version: 13\r\n");
        text.Append("Sec-WebSocket-Protocol: ").Append(ProtocolTokens.MessagePack).Append("\r\n");
        text.Append("\r\n");
        var request = Encoding.ASCII.GetBytes(text.ToString());
        await _stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[1024];
        var total = 0;
        while (true)
        {
            var read = await _stream
                .ReadAsync(buffer.AsMemory(total), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("The upgrade ended before a response.");
            }

            total += read;
            var header = Encoding.ASCII.GetString(buffer, 0, total);
            if (header.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var line = header.Split("\r\n")[0];
                var parts = line.Split(' ');
                if (
                    parts.Length < 2
                    || !parts[0].StartsWith("HTTP/1.1", StringComparison.Ordinal)
                    || !int.TryParse(parts[1], out var status)
                )
                {
                    throw new IOException($"The upgrade status was not HTTP: {line}");
                }

                return status;
            }

            if (total == buffer.Length)
            {
                throw new IOException("The upgrade response exceeded the header buffer.");
            }
        }
    }

    private async Task SendFrameAsync(
        int opcode,
        ReadOnlyMemory<byte> payload,
        bool fin,
        CancellationToken cancellationToken
    )
    {
        var mask = RandomNumberGenerator.GetBytes(4);
        var header = 2 + 4;
        if (payload.Length > 125 && payload.Length <= 0xffff)
        {
            header += 2;
        }
        else if (payload.Length > 0xffff)
        {
            header += 8;
        }

        var frame = new byte[header + payload.Length];
        frame[0] = (byte)((fin ? 0x80 : 0) | opcode);
        var offset = 2;
        if (payload.Length <= 125)
        {
            frame[1] = (byte)(0x80 | payload.Length);
        }
        else if (payload.Length <= 0xffff)
        {
            frame[1] = 0x80 | 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)payload.Length);
            offset = 4;
        }
        else
        {
            frame[1] = 0x80 | 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2), (ulong)payload.Length);
            offset = 10;
        }

        Buffer.BlockCopy(mask, 0, frame, offset, 4);
        offset += 4;
        for (var i = 0; i < payload.Length; i++)
        {
            frame[offset + i] = (byte)(payload.Span[i] ^ mask[i & 3]);
        }

        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task<(int Opcode, byte[] Payload)> ReadFrameAsync(
        CancellationToken cancellationToken
    )
    {
        var head = await ReadExactAsync(2, cancellationToken).ConfigureAwait(false);
        _lastHead = head;
        var opcode = head[0] & 0x0f;
        var masked = (head[1] & 0x80) != 0;
        var length = head[1] & 0x7f;
        if (length == 126)
        {
            var ext = await ReadExactAsync(2, cancellationToken).ConfigureAwait(false);
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            var ext = await ReadExactAsync(8, cancellationToken).ConfigureAwait(false);
            var wide = BinaryPrimitives.ReadUInt64BigEndian(ext);
            if (wide > int.MaxValue)
            {
                throw new IOException("The frame is larger than this client reads.");
            }

            length = (int)wide;
        }

        byte[] mask = [];
        if (masked)
        {
            mask = await ReadExactAsync(4, cancellationToken).ConfigureAwait(false);
        }

        var payload =
            length == 0
                ? []
                : await ReadExactAsync(length, cancellationToken).ConfigureAwait(false);
        if (masked)
        {
            for (var i = 0; i < payload.Length; i++)
            {
                payload[i] ^= mask[i & 3];
            }
        }

        return (opcode, payload);
    }

    private async Task<byte[]> ReadExactAsync(int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await _stream
                .ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("The WebSocket ended before the frame finished.");
            }

            offset += read;
        }

        return buffer;
    }
}

internal readonly struct WebSocketPeerClose
{
    internal WebSocketPeerClose(int? code, string reason)
    {
        Code = code;
        Reason = reason;
    }

    internal int? Code { get; }

    internal string Reason { get; }
}
