// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed partial class ClientRefreshFaultTests
{
    // An automatic REFRESH whose write is still in the transport when CloseAsync runs, and which the transport then
    // fails with an exception that is not a cancellation, is the end of the session, not a failure to keep: the
    // DisposeAsync that follows raises nothing (review of PR OpenTransport.NET-archive#181, round 5).
    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asserts that DisposeAsync raises nothing; whatever it raises must be reported."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself, which is what it observes."
    )]
    public async Task AnAutomaticRefreshWriteFailingAsTheClientClosesIsNotKept()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );

        // HELLO and AUTHENTICATE are the first two control writes; the third is the automatic REFRESH.
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        var calls = 0;
        var client = new SessionClient(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = true,
            },
            (_, _) => new ValueTask<string>("member-" + Interlocked.Increment(ref calls))
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(150));
        await transport.Holding.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        transport.FailHeldWrite();
        Exception? raised = null;
        try
        {
            await client
                .DisposeAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            raised = ex;
        }

        Expect.That(raised is null, $"dispose raised {raised?.GetType().Name}: {raised?.Message}");
    }

    /// <summary>A session whose control stream holds one write, then fails it with an <see cref="IOException"/>.</summary>
    private sealed class HeldWriteSession(IDuplexSession inner, int heldWrite)
        : IDuplexSession,
            ILostConnection
    {
        private readonly HeldWriteStream _control = new(inner.Control, heldWrite);

        internal Task Holding => _control.Holding.Task;

        internal void FailHeldWrite() => _control.Release.TrySetResult();

        /// <summary>The transport loses the control stream: the pending read and every later one fail.</summary>
        internal void LoseControl(Exception? fault = null)
        {
            _control.LostReadFault = fault;
            _control.LostRead.TrySetResult();
        }

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => _control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        internal int StreamsOpened => Volatile.Read(ref _streamsOpened);

        private int _streamsOpened;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _streamsOpened);
            return inner.OpenStreamAsync(cancellationToken);
        }

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        internal int LostConnections => Volatile.Read(ref _lostConnections);

        private int _lostConnections;

        /// <summary>Completes when the client has ended the session as a lost connection.</summary>
        internal Task Lost => _lost.Task;

        private readonly TaskCompletionSource _lost = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void LoseConnection()
        {
            Interlocked.Increment(ref _lostConnections);
            _lost.TrySetResult();
            (inner as ILostConnection)?.LoseConnection();
        }

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class HeldWriteStream(IDuplexStream inner, int heldWrite) : IDuplexStream
    {
        private int _writes;

        internal TaskCompletionSource Holding { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamResetCode? PeerReset => inner.PeerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Increment(ref _writes) == heldWrite)
            {
                // Holds past a cancel, as a transport write that does not honour it, then fails.
                Holding.TrySetResult();
                await Release.Task.ConfigureAwait(false);
                throw new IOException("The transport ended under the write.");
            }

            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        internal Exception? LostReadFault { get; set; }

        internal TaskCompletionSource LostRead { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            var read = inner.ReadAsync(cancellationToken).AsTask();
            var lost = LostRead.Task;
            if (await Task.WhenAny(read, lost).ConfigureAwait(false) == lost)
            {
                throw LostReadFault ?? new IOException("The transport lost the control stream.");
            }

            return await read.ConfigureAwait(false);
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }
}
