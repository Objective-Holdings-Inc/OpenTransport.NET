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
            (_, _) => new ValueTask<string?>("member-" + Interlocked.Increment(ref calls))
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

    /// <summary>
    /// OT-SES-945: a client <c>REFRESH</c> the transport does not take closes <c>overloaded</c> at 30 s (not
    /// <c>going-away</c> of OT-SES-264).
    /// </summary>
    [Test]
    public async Task OtSes945_StalledRefreshWriteClosesOverloadedAtThirtySeconds()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );

        // HELLO and AUTHENTICATE are the first two control writes; the third is the REFRESH.
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        await using var client = NewClient(transport, time, autoRefresh: false, out _);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await transport.Holding.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            time.Advance(
                TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(
                transport.CloseCode is null && client.CloseCode is null,
                "closed before the 30 s bound"
            );

            time.Advance(TimeSpan.FromMilliseconds(1));
            Exception? ended = null;
            try
            {
                _ = await refresh.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (SessionClosedException ex)
            {
                ended = ex;
            }

            Expect.That(
                ended is SessionClosedException { CloseCode: SessionCloseCode.Overloaded },
                $"refresh ended with {ended?.GetType().Name}: {(ended as SessionClosedException)?.CloseCode}"
            );
            Expect.That(
                transport.CloseCode == SessionCloseCode.Overloaded
                    || client.CloseCode == SessionCloseCode.Overloaded,
                $"session closed {transport.CloseCode ?? client.CloseCode}"
            );
        }
        finally
        {
            transport.FailHeldWrite();
        }
    }

    /// <summary>
    /// OT-SES-945 / OT-SES-266: when the 30 s control-write bound closes <c>overloaded</c>, the client must
    /// cancel <c>_runCts</c> so ControlLoop / AcceptPeerStreams / abandoned write stop without waiting for dispose.
    /// </summary>
    [Test]
    public async Task OtSes945_StalledRefreshWriteCancelsRunToken()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );

        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        await using var client = NewClient(transport, time, autoRefresh: false, out _);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await transport.Holding.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            Expect.That(
                !client.RunToken.IsCancellationRequested,
                "run token cancelled before the 30 s bound"
            );
            time.Advance(TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds));
            Exception? ended = null;
            try
            {
                _ = await refresh.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (SessionClosedException ex)
            {
                ended = ex;
            }

            Expect.That(
                ended is SessionClosedException { CloseCode: SessionCloseCode.Overloaded },
                $"refresh ended with {ended?.GetType().Name}: {(ended as SessionClosedException)?.CloseCode}"
            );
            Expect.That(
                client.RunToken.IsCancellationRequested,
                "run token was not cancelled after OT-SES-945 overloaded close"
            );
        }
        finally
        {
            transport.FailHeldWrite();
        }
    }

    /// <summary>
    /// OT-SES-945: a stalled automatic <c>REFRESH</c> write closes <c>overloaded</c> and raises
    /// <c>AuthenticationRefreshFailed</c> once with no local problem.
    /// </summary>
    [Test]
    public async Task OtSes945_StalledAutomaticRefreshReportsAuthenticationRefreshFailedOnce()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );

        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        var calls = 0;
        await using var client = new SessionClient(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = true,
            },
            (_, _) => new ValueTask<string?>("member-" + Interlocked.Increment(ref calls))
        );
        var problems = new System.Collections.Generic.List<Problem?>();
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += problem =>
        {
            lock (problems)
            {
                problems.Add(problem);
            }

            reported.Release();
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        await transport.Holding.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            time.Advance(TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds));
            Expect.That(
                await reported.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false),
                "AuthenticationRefreshFailed was not raised"
            );
            lock (problems)
            {
                Expect.That(problems.Count == 1, $"reported {problems.Count} times");
                Expect.That(problems[0] is null, "expected no local problem");
            }

            Expect.That(
                transport.CloseCode == SessionCloseCode.Overloaded
                    || client.CloseCode == SessionCloseCode.Overloaded,
                $"session closed {transport.CloseCode ?? client.CloseCode}"
            );
        }
        finally
        {
            transport.FailHeldWrite();
        }
    }

    /// <summary>
    /// OT-SES-945 / OT-SES-266: a 30 s control-write timeout cancels <c>_loopCts</c> (the token passed to
    /// <c>AcceptStreamsAsync</c> / control reads) without <see cref="SessionClient.DisposeAsync"/>.
    /// </summary>
    [Test]
    public async Task OtSes945_StalledRefreshWriteWakesQueuedRefreshWithoutDispose()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        // Pending CloseAsync keeps CloseFireAndForget from tearing the in-memory channel down synchronously.
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3, holdClose: true);
        SessionClient? client = null;
        try
        {
            client = NewClient(transport, time, autoRefresh: false, out _);
            await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
            await transport
                .AcceptTokenCaptured.Task.WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
            Expect.That(
                !transport.AcceptToken.IsCancellationRequested,
                "loop token cancelled before the 30 s bound"
            );

            var first = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
            await transport.Holding.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();

            time.Advance(TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds));
            Expect.That(
                transport.AcceptToken.IsCancellationRequested,
                "loop token (_loopCts) was not cancelled after OT-SES-945 overloaded close"
            );
            Expect.That(
                client.RunToken.IsCancellationRequested,
                "run token was not cancelled after OT-SES-945 overloaded close"
            );

            Exception? firstEnded = null;
            Exception? secondEnded = null;
            try
            {
                _ = await first.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                firstEnded = ex;
            }

            try
            {
                _ = await second.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                secondEnded = ex;
            }

            Expect.That(
                firstEnded is SessionClosedException { CloseCode: SessionCloseCode.Overloaded },
                $"first refresh ended with {firstEnded}"
            );
            Expect.That(
                secondEnded is SessionClosedException or OperationCanceledException,
                $"queued refresh did not wake ({secondEnded})"
            );
        }
        finally
        {
            transport.FailHeldWrite();
            transport.EndClose(null);
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A faulted fire-and-forget close (post-handshake datagram) must be observed so it never reaches
    /// <see cref="TaskScheduler.UnobservedTaskException"/>.
    /// </summary>
    [Test]
    [NotInParallel]
    public async Task OtSes228_CloseFireAndForgetFaultIsObserved()
    {
        await ExpectNoUnobservedAsync(async () =>
            {
                var pair = new MemoryDuplexPair(
                    SessionTransportKind.WebTransport,
                    SessionCodecKind.MessagePack
                );
                var closeFault = new InvalidOperationException("close-boom");
                var transport = new ThrowingCloseDuplex(pair.Client, closeFault);
                await using var client = NewClient(
                    transport,
                    new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
                    autoRefresh: false,
                    out _
                );
                await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
                transport.RaiseDatagram(new byte[] { 1 });
                await Task.Yield();
            })
            .ConfigureAwait(false);
    }

    private sealed class ThrowingCloseDuplex(IDuplexSession inner, Exception fault) : IDuplexSession
    {
        private Action<ReadOnlyMemory<byte>>? _datagramReceived;

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => _datagramReceived += value;
            remove => _datagramReceived -= value;
        }

        internal void RaiseDatagram(ReadOnlyMemory<byte> payload) =>
            _datagramReceived?.Invoke(payload);

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            ValueTask.FromException(fault);
    }

    /// <summary>A session whose control stream holds one write, then fails it with an <see cref="IOException"/>.</summary>
    private sealed class HeldWriteSession(
        IDuplexSession inner,
        int heldWrite,
        bool holdClose = false
    ) : IDuplexSession, ILostConnection
    {
        private readonly HeldWriteStream _control = new(inner.Control, heldWrite);
        private readonly TaskCompletionSource _closeEnd = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private CancellationToken _acceptToken;

        internal Task Holding => _control.Holding.Task;

        internal TaskCompletionSource AcceptTokenCaptured { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancellationToken AcceptToken => _acceptToken;

        internal void FailHeldWrite() => _control.Release.TrySetResult();

        internal void EndClose(Exception? fault)
        {
            if (fault is null)
            {
                _closeEnd.TrySetResult();
            }
            else
            {
                _closeEnd.TrySetException(fault);
            }
        }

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
        )
        {
            _acceptToken = cancellationToken;
            AcceptTokenCaptured.TrySetResult();
            return inner.AcceptStreamsAsync(cancellationToken);
        }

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

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            if (holdClose)
            {
                await _closeEnd.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await inner.CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }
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
