using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Bounded pre-session handshake retry on HTTP/3 <c>H3_SETTINGS_ERROR</c> (<c>265</c> / <c>0x109</c>)
/// in <see cref="WebTransportSessionConnector"/>.
/// </summary>
internal sealed class ConnectSettingsRetryTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    // Unidirectional control stream (0x00) + SETTINGS frame (0x04, len 9):
    //   SETTINGS_ENABLE_CONNECT_PROTOCOL (0x08) = 1
    //   SETTINGS_H3_DATAGRAM             (0x33) = 1
    //   SETTINGS_WT_MAX_SESSIONS   (0x14E9CD29) = 1 (Draft 13)
    private static readonly byte[] ServerControlSettingsFrame =
    [
        0x00,
        0x04,
        0x09,
        0x08,
        0x01,
        0x33,
        0x01,
        0x94,
        0xE9,
        0xCD,
        0x29,
        0x01,
    ];

    [Test]
    public async Task ConnectSessionAsync_TransientSettingsErrorRecoversWithinCap()
    {
        var clock = new RetryTestClock();
        var created = new List<FakeSession>();
        var attempts = 0;

        var connectTask = WebTransportSessionConnector
            .ConnectSessionAsync(
                async ct =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt < WebTransportSessionConnector.MaxSettingsErrorConnectAttempts)
                    {
                        await using var failed = new FakeSession();
                        created.Add(failed);
                        throw CreateSettingsErrorException($"transient-{attempt}");
                    }

                    ct.ThrowIfCancellationRequested();
                    var winner = new FakeSession();
                    created.Add(winner);
                    return winner;
                },
                clock,
                CancellationToken.None
            )
            .AsTask();

        var firstDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            firstDelay == WebTransportSessionConnector.FirstSettingsErrorRetryDelay,
            $"expected first delay {WebTransportSessionConnector.FirstSettingsErrorRetryDelay}, got {firstDelay}"
        );
        Expect.That(Volatile.Read(ref attempts) == 1, $"expected 1 attempt, got {attempts}");
        Expect.That(
            created.Count == 1 && created[0].IsDisposed,
            "attempt 1 resource was not disposed before retry 1"
        );

        clock.Advance(firstDelay);

        var secondDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            secondDelay == WebTransportSessionConnector.SecondSettingsErrorRetryDelay,
            $"expected second delay {WebTransportSessionConnector.SecondSettingsErrorRetryDelay}, got {secondDelay}"
        );
        Expect.That(Volatile.Read(ref attempts) == 2, $"expected 2 attempts, got {attempts}");
        Expect.That(
            created.Count == 2 && created[1].IsDisposed,
            "attempt 2 resource was not disposed before retry 2"
        );

        clock.Advance(secondDelay);

        await using var session = await connectTask
            .Within("transient H3_SETTINGS_ERROR recovery")
            .ConfigureAwait(false);

        Expect.That(Volatile.Read(ref attempts) == 3, $"expected 3 attempts, got {attempts}");
        Expect.That(created.Count == 3, $"expected 3 created sessions, got {created.Count}");
        Expect.That(
            ReferenceEquals(session, created[2]),
            "returned session was not attempt 3's session"
        );
        Expect.That(!session.IsDisposed, "winning session should remain open");
        Expect.That(
            created[0].IsDisposed && created[1].IsDisposed,
            "failed attempt resources were not disposed"
        );
        Expect.That(
            clock.ArmedDelayCount == 2,
            $"expected 2 backoff delays, got {clock.ArmedDelayCount}"
        );
    }

    [Test]
    public async Task ConnectSessionAsync_PersistentSettingsErrorSurfacesErrorAfterCapExhausted()
    {
        var clock = new RetryTestClock();
        var created = new List<FakeSession>();
        var attempts = 0;

        var connectTask = WebTransportSessionConnector
            .ConnectSessionAsync<FakeSession>(
                async _ =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    await using var failed = new FakeSession();
                    created.Add(failed);
                    throw CreateSettingsErrorException($"persistent-{attempt}");
                },
                clock,
                CancellationToken.None
            )
            .AsTask();

        var firstDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            firstDelay == WebTransportSessionConnector.FirstSettingsErrorRetryDelay,
            $"expected first delay {WebTransportSessionConnector.FirstSettingsErrorRetryDelay}, got {firstDelay}"
        );
        Expect.That(
            created.Count == 1 && created[0].IsDisposed,
            "attempt 1 resource was not disposed before retry 1"
        );
        clock.Advance(firstDelay);

        var secondDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            secondDelay == WebTransportSessionConnector.SecondSettingsErrorRetryDelay,
            $"expected second delay {WebTransportSessionConnector.SecondSettingsErrorRetryDelay}, got {secondDelay}"
        );
        Expect.That(
            created.Count == 2 && created[1].IsDisposed,
            "attempt 2 resource was not disposed before retry 2"
        );
        clock.Advance(secondDelay);

        WebTransportException? thrown = null;
        try
        {
            await using var unused = await connectTask
                .Within("persistent H3_SETTINGS_ERROR exhaustion")
                .ConfigureAwait(false);
        }
        catch (WebTransportException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null,
            "expected WebTransportException after retry cap exhaustion"
        );
        Expect.That(
            WebTransportSessionConnector.IsHttp3SettingsError(thrown!),
            "surfaced exception was not H3_SETTINGS_ERROR (265)"
        );
        Expect.That(
            thrown!.InnerException
                is QuicException
                {
                    QuicError: QuicError.StreamAborted,
                    ApplicationErrorCode: WebTransportSessionConnector.Http3SettingsErrorCode,
                },
            $"unexpected inner exception: {thrown.InnerException?.GetType().Name ?? "null"}"
        );
        Expect.That(
            thrown.Message.Contains("persistent-3", StringComparison.Ordinal),
            $"expected final attempt's exception, got '{thrown.Message}'"
        );
        Expect.That(
            Volatile.Read(ref attempts)
                == WebTransportSessionConnector.MaxSettingsErrorConnectAttempts,
            $"expected {WebTransportSessionConnector.MaxSettingsErrorConnectAttempts} attempts, got {attempts}"
        );
        Expect.That(
            created.Count == WebTransportSessionConnector.MaxSettingsErrorConnectAttempts
                && created.TrueForAll(static s => s.IsDisposed),
            "every failed attempt resource must be disposed before exiting"
        );
        Expect.That(
            clock.ArmedDelayCount == 2,
            $"expected 2 backoff delays, got {clock.ArmedDelayCount}"
        );
    }

    [Test]
    public async Task ConnectSessionAsync_NonSettingsErrorsFailImmediatelyOnAttemptOne()
    {
        WebTransportException[] nonRetryable =
        [
            new(
                WebTransportError.ConnectionFailed,
                "connection aborted with 265",
                new QuicException(
                    QuicError.ConnectionAborted,
                    WebTransportSessionConnector.Http3SettingsErrorCode,
                    "connection aborted"
                )
            ),
            new(
                WebTransportError.ConnectionFailed,
                "missing settings",
                new QuicException(QuicError.StreamAborted, 0x10A, "H3_MISSING_SETTINGS")
            ),
            new(WebTransportError.SessionRejected, "service unavailable") { StatusCode = 503 },
            new(WebTransportError.NotSupported, "no shared draft"),
        ];

        foreach (var expected in nonRetryable)
        {
            var clock = new RetryTestClock();
            var attempts = 0;
            FakeSession? attemptSession = null;
            WebTransportException? thrown = null;

            try
            {
                await using var unused = await WebTransportSessionConnector
                    .ConnectSessionAsync<FakeSession>(
                        async _ =>
                        {
                            Interlocked.Increment(ref attempts);
                            await using var failed = new FakeSession();
                            attemptSession = failed;
                            throw expected;
                        },
                        clock,
                        CancellationToken.None
                    )
                    .Within("non-265 immediate failure")
                    .ConfigureAwait(false);
            }
            catch (WebTransportException ex)
            {
                thrown = ex;
            }

            Expect.That(
                ReferenceEquals(thrown, expected),
                $"expected exact exception '{expected.Message}', got '{thrown?.Message ?? "null"}'"
            );
            Expect.That(
                attempts == 1,
                $"non-265 error '{expected.Message}' retried ({attempts} attempts)"
            );
            Expect.That(
                clock.ArmedDelayCount == 0,
                $"non-265 error '{expected.Message}' armed {clock.ArmedDelayCount} delay timers"
            );
            Expect.That(
                attemptSession is { IsDisposed: true },
                $"failed attempt resource for '{expected.Message}' was not disposed"
            );
        }
    }

    [Test]
    public async Task ConnectSessionAsync_PreCanceledTokenAbortsImmediatelyWithoutRetry()
    {
        var clock = new RetryTestClock();
        var attempts = 0;
        FakeSession? attemptSession = null;
        WebTransportException? thrown = null;

        try
        {
            await using var unused = await WebTransportSessionConnector
                .ConnectSessionAsync<FakeSession>(
                    async _ =>
                    {
                        Interlocked.Increment(ref attempts);
                        await using var failed = new FakeSession();
                        attemptSession = failed;
                        throw CreateSettingsErrorException("canceled-before-retry");
                    },
                    clock,
                    new CancellationToken(canceled: true)
                )
                .Within("pre-canceled connect")
                .ConfigureAwait(false);
        }
        catch (WebTransportException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "expected exception from canceled attempt");
        Expect.That(attempts == 1, $"expected 1 attempt with pre-canceled token, got {attempts}");
        Expect.That(
            clock.ArmedDelayCount == 0,
            $"expected 0 backoff delays, got {clock.ArmedDelayCount}"
        );
        Expect.That(attemptSession is { IsDisposed: true }, "attempt resource was not disposed");
    }

    [Test]
    public async Task ConnectSessionAsync_CancellationDuringBackoffAbortsImmediatelyWithoutRetry()
    {
        var clock = new RetryTestClock();
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        FakeSession? attemptSession = null;

        var connectTask = WebTransportSessionConnector
            .ConnectSessionAsync<FakeSession>(
                async _ =>
                {
                    Interlocked.Increment(ref attempts);
                    await using var failed = new FakeSession();
                    attemptSession = failed;
                    throw CreateSettingsErrorException("cancel-during-backoff");
                },
                clock,
                cts.Token
            )
            .AsTask();

        var firstDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            firstDelay == WebTransportSessionConnector.FirstSettingsErrorRetryDelay,
            $"expected first delay {WebTransportSessionConnector.FirstSettingsErrorRetryDelay}, got {firstDelay}"
        );
        Expect.That(attemptSession is { IsDisposed: true }, "attempt 1 resource was not disposed");

        await cts.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            await using var unused = await connectTask
                .Within("cancellation during backoff")
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "expected OperationCanceledException during backoff");
        Expect.That(Volatile.Read(ref attempts) == 1, $"expected 1 attempt, got {attempts}");
        Expect.That(
            clock.ArmedDelayCount == 1,
            $"expected 1 armed delay, got {clock.ArmedDelayCount}"
        );
    }

    [Test]
    public async Task ConnectSessionAsync_CancellationRacingWithConnectDisposesSessionAndThrows()
    {
        var clock = new RetryTestClock();
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        FakeSession? returned = null;

        OperationCanceledException? thrown = null;
        try
        {
            await using var unused = await WebTransportSessionConnector
                .ConnectSessionAsync(
                    async _ =>
                    {
                        Interlocked.Increment(ref attempts);
                        await cts.CancelAsync().ConfigureAwait(false);
                        var candidate = new FakeSession();
                        returned = candidate;
                        return candidate;
                    },
                    clock,
                    cts.Token
                )
                .Within("cancellation racing with connect")
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "expected OperationCanceledException when canceled");
        Expect.That(attempts == 1, $"expected 1 attempt, got {attempts}");
        Expect.That(
            returned is { IsDisposed: true },
            "returned session was not disposed on cancel"
        );
        Expect.That(
            clock.ArmedDelayCount == 0,
            $"expected 0 backoff delays, got {clock.ArmedDelayCount}"
        );
    }

    [Test]
    public void IsHttp3SettingsError_MatchesOnlyQuicStreamAbortedWithCode265()
    {
        Expect.That(
            WebTransportSessionConnector.IsHttp3SettingsError(
                CreateSettingsErrorException("wrapped")
            ),
            "wrapped QuicException(StreamAborted, 0x109) must match"
        );
        Expect.That(
            WebTransportSessionConnector.IsHttp3SettingsError(
                new QuicException(
                    QuicError.StreamAborted,
                    WebTransportSessionConnector.Http3SettingsErrorCode,
                    "direct"
                )
            ),
            "direct QuicException(StreamAborted, 0x109) must match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(
                new QuicException(
                    QuicError.ConnectionAborted,
                    WebTransportSessionConnector.Http3SettingsErrorCode,
                    "connection abort"
                )
            ),
            "QuicError.ConnectionAborted with 0x109 must not match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(
                new QuicException(QuicError.StreamAborted, 0x10A, "H3_MISSING_SETTINGS")
            ),
            "H3_MISSING_SETTINGS (0x10A) must not match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(
                new QuicException(QuicError.StreamAborted, 0x100, "H3_NO_ERROR")
            ),
            "H3_NO_ERROR (0x100) must not match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(
                new QuicException(QuicError.StreamAborted, null, "no code")
            ),
            "null ApplicationErrorCode must not match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(
                new WebTransportException(WebTransportError.SessionRejected, "rejected")
            ),
            "SessionRejected must not match"
        );
        Expect.That(
            !WebTransportSessionConnector.IsHttp3SettingsError(new OperationCanceledException()),
            "OperationCanceledException must not match"
        );
    }

    [Test]
    [NotInParallel("session-webtransport")]
    public async Task ConnectAsync_LoopbackRetriesWhenFirstConnectStreamAbortsWithSettingsError()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var cts = new CancellationTokenSource(TestBounds.Limit);

        await using var listener = await QuicListener
            .ListenAsync(
                new QuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                    ConnectionOptionsCallback = (_, _, _) =>
                        ValueTask.FromResult(
                            new QuicServerConnectionOptions
                            {
                                DatagramReceiveEnabled = true,
                                MaxInboundBidirectionalStreams = 16,
                                MaxInboundUnidirectionalStreams = 16,
                                DefaultCloseErrorCode = 0x100,
                                DefaultStreamErrorCode = 0x100,
                                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                                {
                                    ServerCertificate = certificate,
                                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                                },
                            }
                        ),
                },
                cts.Token
            )
            .Within("start loopback QUIC listener")
            .ConfigureAwait(false);

        var acceptedConnections = 0;
        var firstConnectionClosedCleanly = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondConnectionReady = new TaskCompletionSource<QuicConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var serverKeepAlive = new List<IAsyncDisposable>();

        var serverTask = Task.Run(
            async () =>
            {
                // Attempt 1: send valid HTTP/3 SETTINGS, then abort only the CONNECT stream with H3_SETTINGS_ERROR (0x109).
                var first = await listener.AcceptConnectionAsync(cts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref acceptedConnections);
                await using (first.ConfigureAwait(false))
                {
                    var attempt1Streams = new List<IAsyncDisposable>();
                    try
                    {
                        await using var control1 = await first
                            .OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cts.Token)
                            .ConfigureAwait(false);
                        await control1
                            .WriteAsync(
                                ServerControlSettingsFrame,
                                completeWrites: false,
                                cts.Token
                            )
                            .ConfigureAwait(false);

                        await using var connect1 = await AcceptBidirectionalStreamAsync(
                                first,
                                attempt1Streams,
                                cts.Token
                            )
                            .ConfigureAwait(false);
                        var probe = new byte[1];
                        _ = await connect1.ReadAsync(probe, cts.Token).ConfigureAwait(false);
                        connect1.Abort(
                            QuicAbortDirection.Both,
                            WebTransportSessionConnector.Http3SettingsErrorCode
                        );

                        // Verify the client closes the failed connection cleanly (H3_NO_ERROR = 0x100) before retrying.
                        try
                        {
                            while (true)
                            {
                                var extra = await first
                                    .AcceptInboundStreamAsync(cts.Token)
                                    .ConfigureAwait(false);
                                attempt1Streams.Add(extra);
                            }
                        }
                        catch (QuicException ex)
                            when (ex.QuicError == QuicError.ConnectionAborted
                                && ex.ApplicationErrorCode == 0x100
                            )
                        {
                            firstConnectionClosedCleanly.TrySetResult(true);
                        }
                    }
                    finally
                    {
                        for (var i = attempt1Streams.Count - 1; i >= 0; i--)
                        {
                            await attempt1Streams[i].DisposeAsync().ConfigureAwait(false);
                        }
                    }
                }

                // Attempt 2: send valid HTTP/3 SETTINGS and accept the CONNECT request with 200 OK.
                var second = await listener.AcceptConnectionAsync(cts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref acceptedConnections);
                serverKeepAlive.Add(second);

                var control2 = await second
                    .OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cts.Token)
                    .ConfigureAwait(false);
                serverKeepAlive.Add(control2);
                await control2
                    .WriteAsync(ServerControlSettingsFrame, completeWrites: false, cts.Token)
                    .ConfigureAwait(false);

                var connect2 = await AcceptBidirectionalStreamAsync(
                        second,
                        serverKeepAlive,
                        cts.Token
                    )
                    .ConfigureAwait(false);
                serverKeepAlive.Add(connect2);
                var reqProbe = new byte[1];
                _ = await connect2.ReadAsync(reqProbe, cts.Token).ConfigureAwait(false);
                await connect2
                    .WriteAsync(
                        BuildConnectOkHeadersFrame(ProtocolTokens.MessagePack),
                        completeWrites: false,
                        cts.Token
                    )
                    .ConfigureAwait(false);

                secondConnectionReady.TrySetResult(second);
            },
            cts.Token
        );

        try
        {
            var transportOptions = new WebTransportClientOptions();
            transportOptions.ServerCertificateHashes.Add(hash);
            var sessionOptions = new SessionClientOptions
            {
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            };
            var uri = new Uri($"https://127.0.0.1:{listener.LocalEndPoint.Port}/desk");

            await using var client = await WebTransportSessionConnector
                .ConnectAsync(
                    uri,
                    transportOptions,
                    sessionOptions,
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    cts.Token
                )
                .Within("loopback ConnectAsync retry on H3_SETTINGS_ERROR")
                .ConfigureAwait(false);

            await serverTask.Within("loopback server").ConfigureAwait(false);
            var closedCleanly = await firstConnectionClosedCleanly
                .Task.Within("first connection clean close")
                .ConfigureAwait(false);
            _ = await secondConnectionReady
                .Task.Within("second connection ready")
                .ConfigureAwait(false);

            Expect.That(
                closedCleanly,
                "failed first connection did not close cleanly with H3_NO_ERROR"
            );
            Expect.That(
                Volatile.Read(ref acceptedConnections) == 2,
                $"expected 2 connection attempts, got {acceptedConnections}"
            );
            Expect.That(
                string.Equals(
                    client.Session.Protocol,
                    ProtocolTokens.MessagePack,
                    StringComparison.Ordinal
                ),
                $"expected negotiated protocol '{ProtocolTokens.MessagePack}', got '{client.Session.Protocol ?? "null"}'"
            );
        }
        finally
        {
            for (var i = serverKeepAlive.Count - 1; i >= 0; i--)
            {
                await serverKeepAlive[i].DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<QuicStream> AcceptBidirectionalStreamAsync(
        QuicConnection connection,
        List<IAsyncDisposable> keepAlive,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var stream = await connection
                .AcceptInboundStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            if (stream.Type == QuicStreamType.Bidirectional)
            {
                return stream;
            }

            keepAlive.Add(stream);
        }
    }

    private static byte[] BuildConnectOkHeadersFrame(string protocol)
    {
        var name = Encoding.ASCII.GetBytes("wt-protocol");
        var value = Encoding.ASCII.GetBytes($"\"{protocol}\"");
        var payload = new List<byte>
        {
            0x00, // QPACK Required Insert Count = 0
            0x00, // QPACK Delta Base = 0
            0xD9, // Indexed static table entry 25 (:status: 200)
            0x27, // Literal field line with literal name (N=0, H=0, 3-bit prefix max 7)
            (byte)(name.Length - 7),
        };
        payload.AddRange(name);
        payload.Add((byte)value.Length);
        payload.AddRange(value);

        var frame = new byte[2 + payload.Count];
        frame[0] = 0x01; // HTTP/3 HEADERS frame
        frame[1] = (byte)payload.Count;
        payload.CopyTo(frame, 2);
        return frame;
    }

    private static WebTransportException CreateSettingsErrorException(string label) =>
        new(
            WebTransportError.ConnectionFailed,
            $"The CONNECT stream was aborted with H3_SETTINGS_ERROR ({label}).",
            new QuicException(
                QuicError.StreamAborted,
                WebTransportSessionConnector.Http3SettingsErrorCode,
                "Stream aborted by peer (265)."
            )
        );

    private sealed class FakeSession : IAsyncDisposable
    {
        private int _disposed;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RetryTestClock : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new(BaseTime);
        private readonly Channel<TimeSpan> _armedDelays = Channel.CreateUnbounded<TimeSpan>();
        private int _armedDelayCount;

        internal int ArmedDelayCount => Volatile.Read(ref _armedDelayCount);

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _armedDelayCount);
            _armedDelays.Writer.TryWrite(dueTime);
            return timer;
        }

        internal Task<TimeSpan> WaitForArmedDelayAsync() =>
            _armedDelays.Reader.ReadAsync().AsTask().Within("retry backoff timer");

        internal void Advance(TimeSpan delta) => _inner.Advance(delta);
    }
}
