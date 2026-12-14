using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>A pair of in-memory duplex sessions for tests: each side's writes are the other side's reads.</summary>
public sealed class MemoryDuplexPair
{
    /// <summary>Builds a connected pair.</summary>
    /// <param name="transport">The session transport.</param>
    /// <param name="codec">The session codec.</param>
    public MemoryDuplexPair(
        SessionTransportKind transport = SessionTransportKind.WebTransport,
        SessionCodecKind codec = SessionCodecKind.MessagePack
    )
    {
        var clientControl = new MemoryStream();
        var serverControl = new MemoryStream();
        clientControl.Pair(serverControl);
        serverControl.Pair(clientControl);
        var clientIncoming = Channel.CreateBounded<IDuplexStream>(
            new BoundedChannelOptions(SessionLimits.OperationStreams + 2)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        var serverIncoming = Channel.CreateBounded<IDuplexStream>(
            new BoundedChannelOptions(SessionLimits.OperationStreams + 2)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        var client = new MemorySession(
            transport,
            codec,
            clientControl,
            serverIncoming,
            clientIncoming
        );
        var server = new MemorySession(
            transport,
            codec,
            serverControl,
            clientIncoming,
            serverIncoming
        );
        client.Peer = server;
        server.Peer = client;
        Client = client;
        Server = server;
    }

    /// <summary>The client side.</summary>
    public IDuplexSession Client { get; }

    /// <summary>The server side.</summary>
    public IDuplexSession Server { get; }

    private sealed class MemorySession : IDuplexSession, ILostConnection
    {
        private readonly MemoryStream _control;
        private readonly Channel<IDuplexStream> _incoming;
        private readonly Channel<IDuplexStream> _peerIncoming;
        private readonly object _gate = new();
        private readonly TaskCompletionSource _closed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private SessionCloseCode? _closeCode;
        internal MemorySession? Peer;

        internal MemorySession(
            SessionTransportKind transport,
            SessionCodecKind codec,
            MemoryStream control,
            Channel<IDuplexStream> incoming,
            Channel<IDuplexStream> peerIncoming
        )
        {
            Transport = transport;
            Codec = codec;
            Control = control;
            _control = control;
            _incoming = incoming;
            _peerIncoming = peerIncoming;
        }

        public SessionTransportKind Transport { get; }

        public SessionCodecKind Codec { get; }

        public IDuplexStream Control { get; }

        public SessionCloseCode? CloseCode
        {
            get
            {
                lock (_gate)
                {
                    return _closeCode;
                }
            }
        }

        public Task WhenClosed => _closed.Task;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived;

        public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
        {
            var local = new MemoryStream();
            var remote = new MemoryStream();
            local.Pair(remote);
            remote.Pair(local);
            await _peerIncoming.Writer.WriteAsync(remote, cancellationToken).ConfigureAwait(false);
            return local;
        }

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            while (await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_incoming.Reader.TryRead(out var stream))
                {
                    yield return stream;
                }
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            Peer?.ReceiveDatagram(payload);
            return ValueTask.CompletedTask;
        }

        public void ObservePeerClose(SessionCloseCode code)
        {
            lock (_gate)
            {
                _closeCode ??= code;
            }

            _closed.TrySetResult();
        }

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            lock (_gate)
            {
                _closeCode ??= code;
            }

            _closed.TrySetResult();
            Peer?.ObservePeerClose(code);
            _incoming.Writer.TryComplete();
            _peerIncoming.Writer.TryComplete();
            // A closed session ends both directions of its control stream.
            _control.EndBothDirections();
        }

        public void LoseConnection()
        {
            lock (_gate)
            {
                _closeCode ??= SessionCloseCode.GoingAway;
            }

            _closed.TrySetResult();
            // The peer sees the connection end with no session close code, which is going-away (OT-SES-242).
            Peer?.ObservePeerClose(SessionCloseCode.GoingAway);
            _incoming.Writer.TryComplete();
            _peerIncoming.Writer.TryComplete();
            _control.EndBothDirections();
        }

        internal void ReceiveDatagram(ReadOnlyMemory<byte> payload) =>
            DatagramReceived?.Invoke(payload);
    }

    private sealed class MemoryStream : IDuplexStream, IResetObservable
    {
        private readonly Channel<ReadOnlyMemory<byte>> _inbound = Channel.CreateBounded<
            ReadOnlyMemory<byte>
        >(
            new BoundedChannelOptions(32)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            }
        );
        private MemoryStream? _peer;
        private StreamResetCode? _peerReset;
        private int _reset;

        [SuppressMessage(
            "Design",
            "CA1003:Use generic EventHandler",
            Justification = "IResetObservable takes the reset code, not EventArgs."
        )]
        public event Action<StreamResetCode>? ResetObserved;

        internal void Pair(MemoryStream peer) => _peer = peer;

        public StreamResetCode? PeerReset => _peerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            var peer = _peer ?? throw new InvalidOperationException("The stream is not paired.");
            try
            {
                await peer
                    ._inbound.Writer.WriteAsync(frame.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException) when (_peerReset is not null)
            {
                // The peer already reset this stream (OT-SES-223).
            }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            // A reset is a RESET_STREAM and a STOP_SENDING (OT-SES-500): this side has abandoned what the peer sent, so
            // a frame that was already queued is not delivered after it.
            if (Volatile.Read(ref _reset) != 0)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            if (
                await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                && _inbound.Reader.TryRead(out var frame)
                && Volatile.Read(ref _reset) == 0
            )
            {
                return frame;
            }

            return ReadOnlyMemory<byte>.Empty;
        }

        // Ends this side's direction only: the peer reads the end, and this side still reads what the peer sends.
        public ValueTask FinishAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            _peer?._inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        internal void EndBothDirections()
        {
            _inbound.Writer.TryComplete();
            _peer?._inbound.Writer.TryComplete();
        }

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            Volatile.Write(ref _reset, 1);
            if (_peer is not null)
            {
                _peer.NoteReset(code);
                _peer._inbound.Writer.TryComplete();
            }

            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            // Their writes land in our inbound. Completing it stops our read and fails their write.
            // Their inbound stays open so frames already sent remain readable (OT-SES-332).
            if (_peer is not null)
            {
                _peer.NoteReset(code);
            }

            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private void NoteReset(StreamResetCode code)
        {
            _peerReset = code;
            ResetObserved?.Invoke(code);
        }
    }
}
