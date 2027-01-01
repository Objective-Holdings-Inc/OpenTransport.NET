// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A pair of in-memory duplex sessions for tests: each side's writes are the other side's reads. The end of the session
/// ends every stream, and delivers as a real transport does (OT-SES-266): a side that learns of its peer's close with a
/// code other than <c>protocol-violation</c>, or of a lost connection, still reads the frames that had arrived; after its
/// own close, or a <c>protocol-violation</c>, it reads none of them.
/// </summary>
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
        var isWebSocket = transport == SessionTransportKind.WebSocket;
        var clientControl = new MemoryStream(isWebSocket, isControl: true);
        var serverControl = new MemoryStream(isWebSocket, isControl: true);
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

    private sealed class MemorySession : IDuplexSession, ILostConnection, IDeliveringSession
    {
        private readonly List<MemoryStream> _streams = [];
        private bool _ended;
        private bool _delivers;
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

        public bool Delivers
        {
            get
            {
                lock (_gate)
                {
                    return _delivers;
                }
            }
        }

        // The first end decides what the side delivers; every stream it holds ends with it.
        private void End(SessionCloseCode code, bool delivers)
        {
            MemoryStream[] streams;
            lock (_gate)
            {
                if (_ended)
                {
                    return;
                }

                _ended = true;
                _closeCode ??= code;
                _delivers = delivers;
                streams = [.. _streams];
                _streams.Clear();
            }

            foreach (var stream in streams)
            {
                stream.EndForSession(delivers);
            }
        }

        private void Add(MemoryStream stream)
        {
            bool delivers;
            lock (_gate)
            {
                if (!_ended)
                {
                    _streams.Add(stream);
                    return;
                }

                delivers = _delivers;
            }

            stream.EndForSession(delivers);
        }

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived;

        public async ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
        {
            var isWebSocket = Transport == SessionTransportKind.WebSocket;
            var local = new MemoryStream(isWebSocket, isControl: false);
            var remote = new MemoryStream(isWebSocket, isControl: false);
            local.Pair(remote);
            remote.Pair(local);
            Add(local);
            Peer?.Add(remote);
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
            End(code, delivers: code != SessionCloseCode.ProtocolViolation);
            _closed.TrySetResult();
        }

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            End(code, delivers: false);
            _closed.TrySetResult();
            Peer?.ObservePeerClose(code);
            _incoming.Writer.TryComplete();
            _peerIncoming.Writer.TryComplete();
            // A closed session ends both directions of its control stream.
            _control.EndBothDirections();
        }

        public void LoseConnection()
        {
            End(SessionCloseCode.GoingAway, delivers: true);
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

    private readonly record struct InboundEntry(ReadOnlyMemory<byte> Frame, bool Fin);

    private sealed class MemoryStream(bool isWebSocket, bool isControl)
        : IDuplexStream,
            IResetObservable,
            IAtomicFinishStream,
            IDroppableStream,
            IPeerEndObservable
    {
        private int _sessionEnded;
        private int _withheld;
        private readonly Channel<InboundEntry> _inbound = Channel.CreateBounded<InboundEntry>(
            new BoundedChannelOptions(32)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true,
            }
        );
        private MemoryStream? _peer;
        private StreamResetCode? _peerReset;
        private int _reset;
        private int _localEnded;
        private int _peerTerminalRead;
        private int _peerFinished;
        private int _peerEndArrived;

        [SuppressMessage(
            "Design",
            "CA1003:Use generic EventHandler",
            Justification = "IResetObservable takes the reset code, not EventArgs."
        )]
        public event Action<StreamResetCode>? ResetObserved;

        internal void Pair(MemoryStream peer) => _peer = peer;

        public StreamResetCode? PeerReset => _peerReset;

        public bool PeerEndArrived => Volatile.Read(ref _peerEndArrived) != 0;

        public void DropUnread()
        {
            while (_inbound.Reader.TryRead(out _)) { }
        }

        internal void EndForSession(bool delivers)
        {
            if (!delivers)
            {
                Volatile.Write(ref _withheld, 1);
            }

            Volatile.Write(ref _sessionEnded, 1);
            _inbound.Writer.TryComplete();
            if (!delivers)
            {
                DropUnread();
            }
        }

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => WriteCoreAsync(frame, finish: false, cancellationToken);

        public ValueTask WriteAndFinishAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => WriteCoreAsync(frame, finish: true, cancellationToken);

        private async ValueTask WriteCoreAsync(
            ReadOnlyMemory<byte> frame,
            bool finish,
            CancellationToken cancellationToken
        )
        {
            var peer = _peer ?? throw new InvalidOperationException("The stream is not paired.");
            if (Volatile.Read(ref _sessionEnded) != 0)
            {
                throw new OperationCanceledException("The session ended.");
            }

            var copy = frame.ToArray();
            if (finish || (isWebSocket && IsWellFramedTerminal(copy)))
            {
                Volatile.Write(ref _localEnded, 1);
            }

            try
            {
                if (copy.Length > 0 && copy[0] == (byte)FrameType.End)
                {
                    Volatile.Write(ref peer._peerEndArrived, 1);
                }

                await peer
                    ._inbound.Writer.WriteAsync(new InboundEntry(copy, finish), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException) when (_peerReset is not null)
            {
                // The peer already reset this stream (OT-SES-223).
            }
            catch (ChannelClosedException) when (Volatile.Read(ref peer._sessionEnded) != 0)
            {
                throw new OperationCanceledException("The session ended.");
            }
            finally
            {
                if (finish)
                {
                    peer._inbound.Writer.TryComplete();
                }
            }
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            // A reset is a RESET_STREAM and a STOP_SENDING (OT-SES-500): this side has abandoned what the peer sent, so
            // a frame that was already queued is not delivered after it.
            if (Volatile.Read(ref _reset) != 0 || Volatile.Read(ref _withheld) != 0)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            InboundEntry entry = default;
            var taken = false;
            // After the end of the session what had arrived is there to take, a cancelled token or not.
            if (Volatile.Read(ref _sessionEnded) == 0)
            {
                try
                {
                    taken =
                        await _inbound
                            .Reader.WaitToReadAsync(cancellationToken)
                            .ConfigureAwait(false) && _inbound.Reader.TryRead(out entry);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _sessionEnded) != 0)
                {
                    // The session ended while the read waited: the queue is read below.
                }
            }

            if (!taken && Volatile.Read(ref _sessionEnded) != 0)
            {
                taken = _inbound.Reader.TryRead(out entry);
            }

            if (taken && Volatile.Read(ref _reset) == 0 && Volatile.Read(ref _withheld) == 0)
            {
                if (entry.Fin || _inbound.Reader.Completion.IsCompleted)
                {
                    Volatile.Write(ref _peerFinished, 1);
                }

                if (IsWellFramedTerminal(entry.Frame.Span))
                {
                    Volatile.Write(ref _peerTerminalRead, 1);
                }

                return entry.Frame;
            }

            Volatile.Write(ref _peerFinished, 1);
            return ReadOnlyMemory<byte>.Empty;
        }

        // Ends this side's direction only: the peer reads the end, and this side still reads what the peer sends.
        public ValueTask FinishAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            Volatile.Write(ref _localEnded, 1);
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
            var localEnded = Volatile.Read(ref _localEnded) != 0;
            var peerFin = IsPeerFinObserved();
            var peerTerminal = Volatile.Read(ref _peerTerminalRead) != 0;
            Volatile.Write(ref _reset, 1);
            var suppress = !isControl && localEnded && (isWebSocket ? peerTerminal : peerFin);
            if (!suppress && _peer is not null)
            {
                _peer.NoteReset(code);
            }

            _peer?._inbound.Writer.TryComplete();
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            var peerFin = IsPeerFinObserved();
            var peerTerminal = Volatile.Read(ref _peerTerminalRead) != 0;
            var suppress =
                !isControl
                && (isWebSocket ? (Volatile.Read(ref _localEnded) != 0 && peerTerminal) : peerFin);
            // Their writes land in our inbound. Completing it stops our read and fails their write.
            // Their inbound stays open so frames already sent remain readable (OT-SES-332).
            if (!suppress && _peer is not null)
            {
                _peer.NoteReset(code);
            }

            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private bool IsPeerFinObserved() =>
            Volatile.Read(ref _peerFinished) != 0
            || (
                !isWebSocket && _inbound.Reader.Count == 0 && _inbound.Reader.Completion.IsCompleted
            );

        private bool IsWellFramedTerminal(ReadOnlySpan<byte> frame)
        {
            if (isControl || frame.Length < 2)
            {
                return false;
            }

            if (frame[0] is not ((byte)FrameType.End or (byte)FrameType.Problem))
            {
                return false;
            }

            var transport = isWebSocket
                ? SessionTransportKind.WebSocket
                : SessionTransportKind.WebTransport;
            return FrameCodec.TryRead(
                    frame,
                    transport,
                    SessionLimits.MessagePayload,
                    out _,
                    out var consumed
                ) == FrameReason.None
                && consumed == frame.Length;
        }

        private void NoteReset(StreamResetCode code)
        {
            _peerReset = code;
            ResetObserved?.Invoke(code);
        }
    }
}
