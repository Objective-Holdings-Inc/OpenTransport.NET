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
/// frame writes is stuck on the transport (#140). The client's transport is a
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

        await pair.Held.CloseWritten.Bound().ConfigureAwait(false);
        await ExpectCancelledAsync(write).ConfigureAwait(false);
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
        await pair.Held.CloseWritten.Bound().ConfigureAwait(false);
        await ExpectCancelledAsync(write).ConfigureAwait(false);
        await pair.Server.DisposeAsync().Bound().ConfigureAwait(false);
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
                    Timeout.InfiniteTimeSpan,
                    serverTcp
                ),
                SessionCodecKind.MessagePack,
                time,
                TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                time
            );
            var client = WebSocketDuplex.ForClient(
                WebSocketWire.Create(
                    held,
                    isServer: false,
                    ProtocolTokens.MessagePack,
                    Timeout.InfiniteTimeSpan,
                    clientTcp
                ),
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
    /// A client transport that holds its first binary frame write (opcode 2 with FIN, byte
    /// <c>0x82</c>) until the write's token is cancelled or the stream is disposed, as a TCP send to
    /// a peer that reads nothing does. Other writes pass; a close frame (byte <c>0x88</c>) that
    /// passes after the hold is signalled.
    /// </summary>
    private sealed class HeldStream : Stream
    {
        private const byte BinaryFinal = 0x82;
        private const byte CloseFinal = 0x88;
        private readonly Stream _inner;
        private readonly TaskCompletionSource _holding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _closeWritten = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _held;

        internal HeldStream(Stream inner) => _inner = inner;

        internal Task Holding => _holding.Task;

        internal Task CloseWritten => _closeWritten.Task;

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
            if (
                buffer.Length > 0
                && buffer.Span[0] == BinaryFinal
                && Interlocked.Exchange(ref _held, 1) == 0
            )
            {
                _holding.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _held) == 1 && buffer.Length > 0 && buffer.Span[0] == CloseFinal)
            {
                _closeWritten.TrySetResult();
            }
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
            }

            base.Dispose(disposing);
        }
    }
}
