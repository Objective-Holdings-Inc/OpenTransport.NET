// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using OpenTransport.Session;
using NetWebSocket = System.Net.WebSockets.WebSocket;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// An upgraded WebSocket whose underlying stream we own, so a silence close can be a frame with
/// no status (OT-SES-940) and an in-flight send can be cancelled for an <c>overloaded</c> close.
/// </summary>
internal sealed class WebSocketWire : IAsyncDisposable
{
    private const string Magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    // OT-SES-031: the name localhost is connected at these two addresses and never asked of a resolver.
    private static readonly System.Net.IPAddress[] LoopbackAddresses =
    [
        System.Net.IPAddress.Loopback,
        System.Net.IPAddress.IPv6Loopback,
    ];

    private readonly ConnectionStream _stream;
    private int _disposed;

    private WebSocketWire(ConnectionStream stream, NetWebSocket socket, string? subProtocol)
    {
        _stream = stream;
        Socket = socket;
        SubProtocol = subProtocol;
    }

    internal NetWebSocket Socket { get; }

    internal string? SubProtocol { get; }

    internal int? ClosePayloadLength => _stream.ClosePayloadLength;

    internal event Action? ControlActivity
    {
        add => _stream.ControlActivity += value;
        remove => _stream.ControlActivity -= value;
    }

    internal event Action? ApplicationMessage
    {
        add => _stream.ApplicationMessage += value;
        remove => _stream.ApplicationMessage -= value;
    }

    internal static async Task<WebSocketWire> AcceptAsync(HttpContext context, string protocol)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(protocol);
        if (
            context.Features.Get<IHttpExtendedConnectFeature>() is
            { IsExtendedConnect: true } extendedConnect
        )
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.Headers.SecWebSocketProtocol = protocol;
            var extendedRaw = await extendedConnect.AcceptAsync().ConfigureAwait(false);
            return Create(extendedRaw, isServer: true, protocol, owner: null, abort: context.Abort);
        }

        var upgrade =
            context.Features.Get<IHttpUpgradeFeature>()
            ?? throw new InvalidOperationException("The server does not support an HTTP upgrade.");
        var key = context.Request.Headers.SecWebSocketKey.ToString();
        if (key.Length == 0)
        {
            throw new InvalidOperationException("The upgrade is missing Sec-WebSocket-Key.");
        }

        context.Response.StatusCode = StatusCodes.Status101SwitchingProtocols;
        context.Response.Headers.Connection = "Upgrade";
        context.Response.Headers.Upgrade = "websocket";
        context.Response.Headers.SecWebSocketAccept = AcceptKey(key);
        context.Response.Headers.SecWebSocketProtocol = protocol;
        var raw = await upgrade.UpgradeAsync().ConfigureAwait(false);
        return Create(raw, isServer: true, protocol, owner: null, abort: context.Abort);
    }

    internal static async Task<WebSocketWire> ConnectAsync(
        Uri uri,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(offeredProtocols);
        var wss = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
        var port = uri.IsDefaultPort ? (wss ? 443 : 80) : uri.Port;
        var tcp = new TcpClient();
        Stream? raw = null;
        try
        {
            // A resolver is asked the IDN form of a name; an IPv6 literal is here without its brackets.
            // OT-SES-031: the name localhost is connected at 127.0.0.1 or ::1 and never asked of a resolver.
            if (string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                await tcp.ConnectAsync(LoopbackAddresses, port, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await tcp.ConnectAsync(uri.IdnHost, port, cancellationToken).ConfigureAwait(false);
            }

            raw = tcp.GetStream();
            if (wss)
            {
                var ssl = new SslStream(raw, leaveInnerStreamOpen: false);
                raw = ssl;
                await ssl.AuthenticateAsClientAsync(
                        // The name in its IDN form, or the IPv6 literal without its brackets.
                        new SslClientAuthenticationOptions { TargetHost = uri.IdnHost },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            var protocol = await HandshakeAsync(raw, uri, port, offeredProtocols, cancellationToken)
                .ConfigureAwait(false);
            var ownedStream = raw;
            var ownedTcp = tcp;
            raw = null;
            tcp = null;
            return Create(ownedStream, isServer: false, protocol, ownedTcp);
        }
        catch
        {
            tcp?.Dispose();
            throw;
        }
    }

    internal bool Abort() => _stream.Abort(endConnection: false);

    /// <summary>
    /// Ends the connection, also after the close frame was written, which <see cref="Abort"/> leaves to the request's
    /// end (RFC 6455 section 7.1.1: the server ends the connection).
    /// </summary>
    internal void End() => _stream.Abort(endConnection: true);

    /// <summary>
    /// Completes when the peer has ended the connection, or the connection broke or was aborted. What the peer still
    /// sends is discarded, so call this only when no more frames are read.
    /// </summary>
    internal Task ReadToEndAsync(CancellationToken cancellationToken) =>
        _stream.ReadToEndAsync(cancellationToken);

    /// <summary>True once this side's close frame has been written and flushed.</summary>
    internal bool CloseWritten => _stream.CloseWritten;

    /// <summary>Detaches the request abort callback so a pooled <see cref="HttpContext"/> can never be aborted after the request ends.</summary>
    internal void DetachAbort() => _stream.DetachAbort();

    internal ValueTask WriteEmptyCloseAsync(CancellationToken cancellationToken) =>
        _stream.WriteEmptyCloseAsync(cancellationToken);

    /// <summary>Writes a ping with no payload (OT-SES-940). A server wire only.</summary>
    internal ValueTask WritePingAsync(CancellationToken cancellationToken) =>
        _stream.WritePingAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            Socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // The socket already released the stream.
        }
        catch (WebSocketException)
        {
            // The socket already aborted.
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Internal so a test can put a transport that holds a write under the socket.</summary>
    internal static WebSocketWire Create(
        Stream raw,
        bool isServer,
        string? protocol,
        TcpClient? owner,
        Action? abort = null
    )
    {
        var stream = new ConnectionStream(raw, isServer, owner, abort);
        try
        {
            var socket = NetWebSocket.CreateFromStream(
                stream,
                new WebSocketCreationOptions
                {
                    IsServer = isServer,
                    SubProtocol = protocol,
                    // The socket's own heartbeat is off: it sends a pong, or a ping with an 8-byte
                    // payload, and OT-SES-940 asks for a ping with no payload. The server writes
                    // that ping itself (WritePingAsync); a client only answers pings.
                    KeepAliveInterval = Timeout.InfiniteTimeSpan,
                }
            );
            return new WebSocketWire(stream, socket, protocol);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static async Task<string?> HandshakeAsync(
        Stream stream,
        Uri uri,
        int port,
        IReadOnlyList<string> offeredProtocols,
        CancellationToken cancellationToken
    )
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var text = new StringBuilder();
        text.Append("GET ").Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n");
        // RFC 9110 section 7.2: an IPv6 literal keeps its brackets (Uri.Host); a name is sent in its IDN form.
        text.Append("Host: ")
            .Append(uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost);
        var defaultPort = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)
            ? 443
            : 80;
        if (port != defaultPort)
        {
            text.Append(':').Append(port);
        }

        text.Append("\r\n");
        text.Append("Upgrade: websocket\r\n");
        text.Append("Connection: Upgrade\r\n");
        text.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
        text.Append("Sec-WebSocket-Version: 13\r\n");
        if (offeredProtocols.Count > 0)
        {
            text.Append("Sec-WebSocket-Protocol: ");
            text.Append(string.Join(", ", offeredProtocols));
            text.Append("\r\n");
        }

        text.Append("\r\n");
        await stream
            .WriteAsync(Encoding.ASCII.GetBytes(text.ToString()), cancellationToken)
            .ConfigureAwait(false);
        var buffer = new byte[2048];
        var total = 0;
        while (true)
        {
            // One byte at a time, so the read ends with the blank line of the answer: what the server sends right after it
            // is the first bytes of the WebSocket, which the socket must read, not this handshake (OpenTransport.NET#224).
            var read = await stream
                .ReadAsync(buffer.AsMemory(total, 1), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new InvalidOperationException("The upgrade ended before a response.");
            }

            total += read;
            if (!buffer.AsSpan(0, total).EndsWith("\r\n\r\n"u8))
            {
                if (total == buffer.Length)
                {
                    throw new InvalidOperationException(
                        "The upgrade response exceeded the buffer."
                    );
                }

                continue;
            }

            var header = Encoding.ASCII.GetString(buffer, 0, total);
            var split = total - 4;

            if (
                !header.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)
                || (header.Length > 12 && header[12] is not (' ' or '\r'))
            )
            {
                // The rest of the line is the server's text: only a three-digit status code goes into the message (OT-SES-404).
                var status =
                    header.StartsWith("HTTP/1.1 ", StringComparison.Ordinal)
                    && header.Length >= 13
                    && header[12] is ' ' or '\r'
                    && char.IsAsciiDigit(header[9])
                    && char.IsAsciiDigit(header[10])
                    && char.IsAsciiDigit(header[11])
                        ? header.Substring(9, 3)
                        : null;
                throw new InvalidOperationException(
                    status is null
                        ? "The upgrade was not 101."
                        : $"The upgrade was not 101: status {status}."
                );
            }

            // RFC 6455 section 4.1, step 5: the answer must carry Upgrade: websocket, Connection: Upgrade and the accept
            // value of the key that was sent; anything else is not a WebSocket server of this protocol.
            string? protocol = null;
            var protocols = 0;
            var accepts = 0;
            var accept = false;
            var upgrade = false;
            var connection = false;
            // A control character other than a tab has no place in a header line, and a bare line feed would hide one line
            // inside another (RFC 9112 section 2.2).
            foreach (var c in header[..split])
            {
                if ((c < ' ' && c is not ('\t' or '\r' or '\n')) || c == '\u007f')
                {
                    throw new InvalidOperationException(UpgradeAnswerRefused);
                }
            }

            var lines = header[..split].Split("\r\n");
            if (lines[0].AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new InvalidOperationException(UpgradeAnswerRefused);
            }

            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                var colon = line.IndexOf(':', StringComparison.Ordinal);

                // A folded line, a name with a space before its colon and a line with no colon are no header of the
                // answer (RFC 9112 section 5): the answer is refused.
                if (
                    colon <= 0
                    || char.IsWhiteSpace(line[0])
                    || char.IsWhiteSpace(line[colon - 1])
                    || line.AsSpan().IndexOfAny('\r', '\n') >= 0
                )
                {
                    throw new InvalidOperationException(UpgradeAnswerRefused);
                }

                var name = line[..colon];
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
                {
                    protocols++;
                    protocol = value;
                }
                else if (name.Equals("Sec-WebSocket-Accept", StringComparison.OrdinalIgnoreCase))
                {
                    accepts++;
                    accept = string.Equals(value, AcceptKey(key), StringComparison.Ordinal);
                }
                else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))
                {
                    upgrade |= HasToken(value, "websocket");
                }
                else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                {
                    connection |= HasToken(value, "Upgrade");
                }
            }

            if (!accept || accepts != 1 || protocols > 1 || !upgrade || !connection)
            {
                throw new InvalidOperationException(UpgradeAnswerRefused);
            }

            return protocol;
        }
    }

    /// <summary>The refusal of an upgrade answer (RFC 6455 section 4.1). It carries nothing the server wrote.</summary>
    internal const string UpgradeAnswerRefused =
        "The upgrade answer is not a WebSocket answer (RFC 6455 section 4.1).";

    private static bool HasToken(string list, string token)
    {
        foreach (var part in list.Split(','))
        {
            if (part.Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string AcceptKey(string key)
    {
#pragma warning disable CA5350
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(key + Magic));
#pragma warning restore CA5350
        return Convert.ToBase64String(hash);
    }

    private sealed class ConnectionStream : Stream
    {
        private static readonly byte[] PingFrame = [0x89, 0x00];
        private readonly Stream _inner;
        private readonly bool _isServer;
        private readonly TcpClient? _owner;
        private readonly object _abortGate = new();
        private Action? _abort;
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly byte[] _header = new byte[14];
        private readonly byte[] _sendHeader = new byte[14];
        private readonly CancellationTokenSource _inflight = new();
        private int _headerHave;
        private int _payloadHave;
        private int _payloadLength;
        private int _opcode;
        private bool _fin;
        private int _sendHeaderHave;
        private ulong _sendPayloadLeft;
        private bool _sendCloseStarted;
        private bool _sendCloseFinished;
        private bool _sendFrameIsClose;
        private volatile bool _closeWritten;
        private volatile bool _aborted;
        private int _closePayloadLength = -1;

        private bool IsMidSendFrame => _sendHeaderHave > 0 || _sendPayloadLeft > 0;

        internal ConnectionStream(
            Stream inner,
            bool isServer,
            TcpClient? owner,
            Action? abort = null
        )
        {
            _inner = inner;
            _isServer = isServer;
            _owner = owner;
            _abort = abort;
        }

        internal int? ClosePayloadLength =>
            Volatile.Read(ref _closePayloadLength) is var length and >= 0 ? length : null;

        internal event Action? ControlActivity;

        internal event Action? ApplicationMessage;

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        private void CancelInflight()
        {
            try
            {
                _inflight.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The stream is already released.
            }
            catch (AggregateException)
            {
                // A callback failed while cancelling an already-ending transport.
            }
        }

        internal void DetachAbort()
        {
            lock (_abortGate)
            {
                _abort = null;
            }
        }

        internal bool CloseWritten => _closeWritten;

        internal async Task ReadToEndAsync(CancellationToken cancellationToken)
        {
            var discarded = new byte[256];
            try
            {
                while (
                    await _inner.ReadAsync(discarded, cancellationToken).ConfigureAwait(false) > 0
                )
                {
                    // Nothing follows a close frame that this side reads.
                }
            }
            catch (IOException)
            {
                // The connection broke: it has ended.
            }
            catch (ObjectDisposedException)
            {
                // The stream is released: it has ended.
            }
            catch (OperationCanceledException)
            {
                // The connection was aborted, or the caller stopped waiting.
            }
        }

        internal bool Abort() => Abort(endConnection: false);

        internal bool Abort(bool endConnection)
        {
            _aborted = true;
            CancelInflight();
            bool endedWithoutClose;
            lock (_abortGate)
            {
                endedWithoutClose = !_closeWritten;
                var abort = _abort;
                if (abort is not null && (endConnection || endedWithoutClose))
                {
                    _abort = null;
                    try
                    {
                        abort();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The request context was already released.
                    }
                }
            }

            try
            {
                _inner.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already released.
            }
            catch (IOException)
            {
                // The TCP connection already ended.
            }

            return endedWithoutClose;
        }

        internal async ValueTask WriteEmptyCloseAsync(CancellationToken cancellationToken)
        {
            byte[] frame;
            if (_isServer)
            {
                frame = [0x88, 0x00];
            }
            else
            {
                var mask = RandomNumberGenerator.GetBytes(4);
                frame = [0x88, 0x80, mask[0], mask[1], mask[2], mask[3]];
            }

            // The caller bounds the wait (OT-SES-942): the frame being written is finished, and this one goes after it.
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_sendCloseStarted || _sendCloseFinished)
                {
                    return;
                }

                if (IsMidSendFrame)
                {
                    Abort();
                    throw new IOException("The WebSocket send was cut mid-frame.");
                }

                _sendCloseStarted = true;
                await WriteWholeAsync(frame, cancellationToken).ConfigureAwait(false);
                _sendCloseFinished = true;
                _closeWritten = true;
            }
            finally
            {
                _send.Release();
            }
        }

        /// <summary>
        /// Writes bytes the send lock covers. A write that does not finish may have put part of a frame on the
        /// wire, and nothing may follow a cut frame (RFC 6455 framing, and a cut TLS record): the transport is
        /// aborted, so the peer sees the connection end instead of bytes it would parse as payload (OpenTransport.NET-archive#151).
        /// </summary>
        private async ValueTask WriteWholeAsync(
            ReadOnlyMemory<byte> bytes,
            CancellationToken cancellationToken
        )
        {
            if (_aborted)
            {
                throw new IOException("The WebSocket send was aborted.");
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _inflight.Token
            );
            if (_aborted)
            {
                throw new IOException("The WebSocket send was aborted.");
            }

            try
            {
                await _inner.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
                await _inner.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            catch
            {
                Abort();
                throw;
            }
        }

        internal async ValueTask WritePingAsync(CancellationToken cancellationToken)
        {
            if (!_isServer)
            {
                throw new InvalidOperationException(
                    "Only a server wire sends the keep-alive ping."
                );
            }

            if (_aborted)
            {
                throw new IOException("The WebSocket send was aborted.");
            }

            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_sendCloseStarted || _sendCloseFinished)
                {
                    return;
                }

                if (IsMidSendFrame)
                {
                    Abort();
                    throw new IOException("The WebSocket send was cut mid-frame.");
                }

                await WriteWholeAsync(PingFrame, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _send.Release();
            }
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            if (n > 0)
            {
                Observe(buffer.AsSpan(offset, n));
            }

            return n;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                Observe(buffer.Span[..n]);
            }

            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_aborted)
            {
                throw new IOException("The WebSocket send was aborted.");
            }

            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_aborted)
                {
                    throw new IOException("The WebSocket send was aborted.");
                }

                if (_sendCloseFinished)
                {
                    return;
                }

                var allowed = FilterOutgoing(buffer.Span);
                if (allowed == 0)
                {
                    return;
                }

                var finishedCloseThisWrite = _sendCloseFinished;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _inflight.Token
                );
                if (_aborted)
                {
                    throw new IOException("The WebSocket send was aborted.");
                }

                try
                {
                    await _inner.WriteAsync(buffer[..allowed], linked.Token).ConfigureAwait(false);
                    if (finishedCloseThisWrite)
                    {
                        await _inner.FlushAsync(linked.Token).ConfigureAwait(false);
                        _closeWritten = true;
                    }
                }
                catch
                {
                    // Part of the frame may be on the wire; nothing may follow it (OpenTransport.NET-archive#151).
                    Abort();
                    throw;
                }
            }
            finally
            {
                _send.Release();
            }
        }

        /// <summary>
        /// Walks outgoing RFC 6455 frame boundaries under <c>_send</c>, enforcing at most one close frame on the wire
        /// even when <see cref="WriteEmptyCloseAsync"/> bypasses <c>ManagedWebSocket</c> (OT-SES-941).
        /// </summary>
        private int FilterOutgoing(ReadOnlySpan<byte> data)
        {
            var allowed = 0;
            while (allowed < data.Length)
            {
                if (_sendPayloadLeft > 0)
                {
                    var remaining = (ulong)(data.Length - allowed);
                    var take =
                        remaining < _sendPayloadLeft ? (int)remaining : (int)_sendPayloadLeft;
                    _sendPayloadLeft -= (ulong)take;
                    allowed += take;
                    if (_sendPayloadLeft == 0 && _sendFrameIsClose)
                    {
                        _sendFrameIsClose = false;
                        _sendCloseFinished = true;
                        return allowed;
                    }

                    continue;
                }

                if (_sendHeaderHave == 0)
                {
                    if (_sendCloseStarted || _sendCloseFinished)
                    {
                        return allowed;
                    }

                    var opcode = data[allowed] & 0x0f;
                    if (opcode == 0x8)
                    {
                        _sendCloseStarted = true;
                        _sendFrameIsClose = true;
                    }
                    else
                    {
                        _sendFrameIsClose = false;
                    }
                }

                if (_sendHeaderHave < 2)
                {
                    var take = Math.Min(2 - _sendHeaderHave, data.Length - allowed);
                    data.Slice(allowed, take).CopyTo(_sendHeader.AsSpan(_sendHeaderHave));
                    _sendHeaderHave += take;
                    allowed += take;
                    if (_sendHeaderHave < 2)
                    {
                        return allowed;
                    }
                }

                var len7 = _sendHeader[1] & 0x7f;
                var masked = (_sendHeader[1] & 0x80) != 0;
                var headerSize =
                    2
                    + (
                        len7 == 126 ? 2
                        : len7 == 127 ? 8
                        : 0
                    )
                    + (masked ? 4 : 0);
                if (_sendHeaderHave < headerSize)
                {
                    var take = Math.Min(headerSize - _sendHeaderHave, data.Length - allowed);
                    data.Slice(allowed, take).CopyTo(_sendHeader.AsSpan(_sendHeaderHave));
                    _sendHeaderHave += take;
                    allowed += take;
                    if (_sendHeaderHave < headerSize)
                    {
                        return allowed;
                    }
                }

                _sendPayloadLeft = len7 switch
                {
                    126 => BinaryPrimitives.ReadUInt16BigEndian(_sendHeader.AsSpan(2)),
                    127 => BinaryPrimitives.ReadUInt64BigEndian(_sendHeader.AsSpan(2)),
                    _ => (ulong)len7,
                };
                _sendHeaderHave = 0;

                if (_sendPayloadLeft == 0 && _sendFrameIsClose)
                {
                    _sendFrameIsClose = false;
                    _sendCloseFinished = true;
                    return allowed;
                }
            }

            return allowed;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _owner?.Dispose();
                _send.Dispose();
                _inflight.Dispose();
            }

            base.Dispose(disposing);
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Observe must not fail the read that delivered the bytes."
        )]
        private void Observe(ReadOnlySpan<byte> data)
        {
            try
            {
                ObserveCore(data);
            }
            catch (Exception)
            {
                // A hostile length does not take down the receive loop; the session layer still refuses it.
            }
        }

        private void ObserveCore(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (_headerHave < 2)
                {
                    var take = Math.Min(2 - _headerHave, data.Length);
                    data[..take].CopyTo(_header.AsSpan(_headerHave));
                    _headerHave += take;
                    data = data[take..];
                    if (_headerHave < 2)
                    {
                        return;
                    }
                }

                var len7 = _header[1] & 0x7f;
                var masked = (_header[1] & 0x80) != 0;
                var headerSize =
                    2
                    + (
                        len7 == 126 ? 2
                        : len7 == 127 ? 8
                        : 0
                    )
                    + (masked ? 4 : 0);
                if (_headerHave < headerSize)
                {
                    var take = Math.Min(headerSize - _headerHave, data.Length);
                    data[..take].CopyTo(_header.AsSpan(_headerHave));
                    _headerHave += take;
                    data = data[take..];
                    if (_headerHave < headerSize)
                    {
                        return;
                    }
                }

                if (_payloadLength == 0 && _payloadHave == 0 && _headerHave == headerSize)
                {
                    _fin = (_header[0] & 0x80) != 0;
                    _opcode = _header[0] & 0x0f;
                    _payloadLength = len7 switch
                    {
                        126 => BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2)),
                        127 => CheckedLength(
                            BinaryPrimitives.ReadUInt64BigEndian(_header.AsSpan(2))
                        ),
                        _ => len7,
                    };
                }

                var need = _payloadLength - _payloadHave;
                var takePayload = Math.Min(need, data.Length);
                _payloadHave += takePayload;
                data = data[takePayload..];
                if (_payloadHave < _payloadLength)
                {
                    return;
                }

                CompleteFrame();
            }
        }

        private void CompleteFrame()
        {
            if (_opcode is 0x9 or 0xA)
            {
                ControlActivity?.Invoke();
            }
            else if (_opcode == 0x8)
            {
                Interlocked.CompareExchange(ref _closePayloadLength, _payloadLength, -1);
            }
            else if (_opcode is 0x1 or 0x2 or 0x0)
            {
                if (_fin)
                {
                    ApplicationMessage?.Invoke();
                }
            }

            _headerHave = 0;
            _payloadHave = 0;
            _payloadLength = 0;
            _opcode = 0;
            _fin = false;
        }

        private static int CheckedLength(ulong wide)
        {
            if (wide > int.MaxValue)
            {
                throw new IOException("The WebSocket frame is larger than this observer reads.");
            }

            return (int)wide;
        }
    }
}
