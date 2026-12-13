// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-241, OT-SES-930. A peer close is acknowledged and the duplex disposes while one of our
/// frame writes is stuck on the transport (OpenTransport.NET-archive#140). The client's transport is a
/// <see cref="HeldStream"/>: it holds the first binary frame write until that write is cancelled,
/// the peer that stopped reading after it closed <c>overloaded</c>, without kernel buffer sizes.
/// No step waits on time; every bound is a failure limit.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class CloseAcknowledgementTests
{
    [Test]
    public async Task OtSes241_APeerCloseIsAcknowledgedWhileAFrameWriteIsStuck()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        await pair
            .Server.CloseAsync(SessionCloseCode.Overloaded, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await pair.Client.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client close {pair.Client.CloseCode}"
        );

        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await ExpectNothingAfterTheCutAsync(pair).ConfigureAwait(false);
        await pair.Client.DisposeAsync().Bound().ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes241_DisposeEndsAStuckFrameWrite()
    {
        await using var pair = await DuplexPair.StartAsync().ConfigureAwait(false);
        var write = await pair.StartHeldWriteAsync().ConfigureAwait(false);

        await pair.Client.DisposeAsync().Bound().ConfigureAwait(false);

        Expect.That(
            pair.Client.CloseCode == SessionCloseCode.GoingAway,
            $"client close {pair.Client.CloseCode}"
        );
        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await ExpectNothingAfterTheCutAsync(pair).ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
    }

    // OpenTransport.NET-archive#151: the cut frame is half on the wire, so no byte may follow it (a close frame would be read as its
    // payload). The transport ends instead, and the peer sees the connection end.
    private static async Task ExpectNothingAfterTheCutAsync(DuplexPair pair)
    {
        await pair.Held.Ended.Bound().ConfigureAwait(false);
        Expect.That(
            pair.Held.WrittenAfterCut == 0,
            $"{pair.Held.WrittenAfterCut} bytes followed the cut frame"
        );
        await pair.Server.WhenClosed.Bound().ConfigureAwait(false);
    }

    private static async Task ExpectCancelledAsync(Task write)
    {
        try
        {
            await write.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidOperationException("the stuck frame write completed instead of ending");
    }

    /// <summary>A server and a client duplex over one loopback TCP connection.</summary>
    private sealed class DuplexPair : IAsyncDisposable
    {
        private DuplexPair(WebSocketDuplex server, WebSocketDuplex client, HeldStream held)
        {
            Server = server;
            Client = client;
            Held = held;
        }

        internal WebSocketDuplex Server { get; }

        internal WebSocketDuplex Client { get; }

        internal HeldStream Held { get; }

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Each TCP client is owned by its wire, each wire by its duplex, and DisposeAsync disposes both duplexes."
        )]
        internal static async Task<DuplexPair> StartAsync()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient? serverTcp = null;
            var clientTcp = new TcpClient();
            try
            {
                var accept = listener.AcceptTcpClientAsync();
                await clientTcp
                    .ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)
                    .Bound()
                    .ConfigureAwait(false);
                serverTcp = await accept.Bound().ConfigureAwait(false);
            }
            catch
            {
                serverTcp?.Dispose();
                clientTcp.Dispose();
                throw;
            }

            var time = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            var held = new HeldStream(clientTcp.GetStream());
            var server = WebSocketDuplex.ForServer(
                WebSocketWire.Create(
                    serverTcp.GetStream(),
                    isServer: true,
                    ProtocolTokens.MessagePack,
                    serverTcp
                ),
                SessionCodecKind.MessagePack,
                time,
                TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                time,
                pingInterval: null
            );
            var client = WebSocketDuplex.ForClient(
                WebSocketWire.Create(held, isServer: false, ProtocolTokens.MessagePack, clientTcp),
                SessionCodecKind.MessagePack,
                time,
                time
            );
            return new DuplexPair(server, client, held);
        }

        /// <summary>Starts a client frame write and returns once the transport holds it.</summary>
        internal async Task<Task> StartHeldWriteAsync()
        {
            var stream = await Client
                .OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            var frame = FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[64]));
            var write = stream.WriteAsync(frame, CancellationToken.None).AsTask();
            await Held.Holding.Bound().ConfigureAwait(false);
            return write;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            await Server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A client transport that writes half of its first binary frame (opcode 2 with FIN, byte
    /// <c>0x82</c>) and holds the rest until the write's token is cancelled or the stream is disposed,
    /// as a TCP send to a peer that reads nothing does once the kernel took part of it. Other writes
    /// pass; it counts the bytes written after the cut and signals when it is disposed.
    /// </summary>
    private sealed class HeldStream : Stream
    {
        private const byte BinaryFinal = 0x82;
        private readonly Stream _inner;
        private readonly TaskCompletionSource _holding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _ended = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _held;
        private int _cut;
        private int _writtenAfterCut;

        internal HeldStream(Stream inner) => _inner = inner;

        internal Task Holding => _holding.Task;

        internal Task Ended => _ended.Task;

        internal int WrittenAfterCut => Volatile.Read(ref _writtenAfterCut);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Volatile.Read(ref _cut) == 1)
            {
                Interlocked.Add(ref _writtenAfterCut, buffer.Length);
            }

            if (
                buffer.Length > 0
                && buffer.Span[0] == BinaryFinal
                && Interlocked.Exchange(ref _held, 1) == 0
            )
            {
                var half = buffer.Length / 2;
                await _inner
                    .WriteAsync(buffer[..half], CancellationToken.None)
                    .ConfigureAwait(false);
                _holding.TrySetResult();
                try
                {
                    await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Volatile.Write(ref _cut, 1);
                    throw;
                }

                await _inner.WriteAsync(buffer[half..], cancellationToken).ConfigureAwait(false);
                return;
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => _inner.ReadAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The socket reads asynchronously.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The socket writes asynchronously.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // A write still held ends as cancelled; a fault nobody awaits would go unobserved.
                _released.TrySetCanceled();
                _inner.Dispose();
                _ended.TrySetResult();
            }

            base.Dispose(disposing);
        }
    }
}
