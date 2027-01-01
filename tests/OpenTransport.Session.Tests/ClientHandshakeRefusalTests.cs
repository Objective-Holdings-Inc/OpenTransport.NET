using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// What a client does with the <c>PROBLEM</c> that refuses its <c>AUTHENTICATE</c> (OT-SES-221, OT-SES-228). The
/// server's frames are queued before the handshake starts, so the client reads each without waiting and every step is
/// in a fixed order. A refused handshake always throws <see cref="HandshakeFailedException"/>.
/// </summary>
internal sealed class ClientHandshakeRefusalTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task OtSes221_ClientLeavesTheCloseOfARefusedTokenToTheServer(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        var pair = new MemoryDuplexPair(transport, codec);
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await using var client = NewClient(pair);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        Expect.That(pair.Client.CloseCode is null, $"the client closed {pair.Client.CloseCode}");
        await pair
            .Server.CloseAsync(SessionCloseCode.Unauthenticated, CancellationToken.None)
            .ConfigureAwait(false);
        var thrown = await CatchHandshakeAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown is { Problem: not null }, $"handshake threw {thrown}");
        Expect.That(
            thrown!.Problem!.Status == 401 && IsUnauthenticated(thrown.Problem),
            $"problem {ProblemCodes.Describe(thrown.Problem)}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.Unauthenticated,
            $"client close code {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.Unauthenticated,
            $"server close code {pair.Server.CloseCode}"
        );
    }

    /// <summary>
    /// The server decides on a client whose provider returned <see langword="null"/> (OT-SES-226): one that refuses
    /// anonymous sessions refuses it like a bad token, and the handshake fails with that problem.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes226_TheServerMayRefuseAClientWhoseProviderReturnsNoToken(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport);
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await using var client = NewClient(pair, token: null);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await pair
            .Server.CloseAsync(SessionCloseCode.Unauthenticated, CancellationToken.None)
            .ConfigureAwait(false);
        var thrown = await CatchHandshakeAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.Unauthenticated,
            $"client close code {client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes412_ARefusalOfAReservedTypeIsAProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(
                pair,
                ProblemCodes.Create(503, ProblemCodes.ConnectionLostCode)
            )
            .ConfigureAwait(false);

        await HandshakeClosesProtocolViolationAsync(pair).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes202_AFrameAfterTheRefusalIsAProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await WriteAsync(pair, FrameBytes.Encode(SessionFrame.End)).ConfigureAwait(false);

        await using var client = NewClient(pair);
        var thrown = await CatchHandshakeAsync(
                client.HandshakeAsync(CancellationToken.None).AsTask()
            )
            .ConfigureAwait(false);

        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"client close code {client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes201_AControlStreamThatEndsAfterTheRefusalWithoutACloseIsAProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await pair.Server.Control.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await using var client = NewClient(pair);
        var thrown = await CatchHandshakeAsync(
                client.HandshakeAsync(CancellationToken.None).AsTask()
            )
            .ConfigureAwait(false);

        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"client close code {client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes228_AServerThatDoesNotCloseAfterTheRefusalIsClosedAfterTheHandshakeBudget()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await using var client = NewClient(pair, time);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(9999));
        Expect.That(pair.Client.CloseCode is null, $"closed early: {pair.Client.CloseCode}");
        Expect.That(!handshake.IsCompleted, "returned before the budget passed");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchHandshakeAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client close code {client.CloseCode}"
        );
        Expect.That(client.RunToken.IsCancellationRequested, "the run token is not cancelled");
    }

    [Test]
    [Arguments(SessionCloseCode.Done)]
    [Arguments(SessionCloseCode.ProtocolViolation)]
    [Arguments(SessionCloseCode.VersionMismatch)]
    [Arguments(SessionCloseCode.AuthExpired)]
    [Arguments(SessionCloseCode.GoingAway)]
    [Arguments(SessionCloseCode.InternalError)]
    [Arguments(SessionCloseCode.HandshakeTimeout)]
    [Arguments(SessionCloseCode.Overloaded)]
    [Arguments(SessionCloseCode.SubjectChanged)]
    public async Task OtSes242_AnotherCloseAfterTheRefusalIsReportedAsTheServerSentIt(
        SessionCloseCode code
    )
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await using var client = NewClient(pair);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await pair.Server.CloseAsync(code, CancellationToken.None).ConfigureAwait(false);
        var thrown = await CatchHandshakeAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");
        Expect.That(client.CloseCode == code, $"client close code {client.CloseCode}");
    }

    [Test]
    [Arguments(400, "invalid-data")]
    [Arguments(401, "subject-changed")]
    [Arguments(403, "forbidden")]
    [Arguments(404, "record-not-found")]
    [Arguments(405, "not-allowed")]
    [Arguments(409, "stale-credential")]
    [Arguments(413, "payload-too-large")]
    [Arguments(422, "validation")]
    [Arguments(429, "too-many-calls")]
    [Arguments(500, "internal-error")]
    [Arguments(503, "unavailable")]
    [Arguments(403, "unauthenticated")]
    public async Task OtSes221_AnotherProblemThanTheRefusalIsAProtocolViolation(
        int status,
        string code
    )
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Create(status, code))
            .ConfigureAwait(false);

        await HandshakeClosesProtocolViolationAsync(pair).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes241_NothingIsWrittenAfterARefusedHandshake()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        var provided = 0;
        await using var client = NewClient(pair, provided: () => provided++);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await pair
            .Server.CloseAsync(SessionCloseCode.Unauthenticated, CancellationToken.None)
            .ConfigureAwait(false);
        var thrown = await CatchHandshakeAsync(handshake).ConfigureAwait(false);
        Expect.That(thrown?.Problem is not null, $"handshake threw {thrown}");

        await RefreshFailsClosedAsync(client, SessionCloseCode.Unauthenticated)
            .ConfigureAwait(false);
        Expect.That(provided == 1, $"the token was asked for {provided} times");
    }

    [Test]
    public async Task OtSes241_ACancelledWaitForTheCloseEndsTheSession()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        var provided = 0;
        await using var client = NewClient(pair, provided: () => provided++);
        using var cancel = new CancellationTokenSource();

        var handshake = client.HandshakeAsync(cancel.Token).AsTask();
        await cancel.CancelAsync().ConfigureAwait(false);
        var cancelled = false;
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "the cancelled handshake did not throw");
        await RefreshFailsClosedAsync(client, null).ConfigureAwait(false);
        Expect.That(provided == 1, $"the token was asked for {provided} times");
    }

    private static async Task RefreshFailsClosedAsync(SessionClient client, SessionCloseCode? code)
    {
        Expect.That(client.RunToken.IsCancellationRequested, "the run token is not cancelled");
        SessionClosedException? closed = null;
        try
        {
            await client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (SessionClosedException ex)
        {
            closed = ex;
        }

        Expect.That(closed is not null, "REFRESH on a failed handshake did not fail closed");
        Expect.That(closed!.CloseCode == code, $"refresh failed with {closed.CloseCode}");
    }

    [Test]
    [Arguments("unexpected-end")]
    [Arguments("malformed-frame")]
    [Arguments("provider-throws")]
    [Arguments("control-write-throws")]
    public async Task FailHandshakeEndsTheSessionEvenWhenCloseThrows(string kind)
    {
        var pair = new MemoryDuplexPair();
        if (kind is "unexpected-end" or "malformed-frame")
        {
            // Either an unexpected End frame (FailHandshakeAsync) or a malformed control frame with an unknown
            // type byte (ReadControlAsync's own close) triggers a close that throws.
            ReadOnlyMemory<byte> frame =
                kind == "malformed-frame"
                    ? new byte[] { 0xff, 0x00 }
                    : FrameBytes.Encode(SessionFrame.End);
            await WriteAsync(pair, frame).ConfigureAwait(false);
        }

        var throwing = new ThrowingCloseSession(
            pair.Client,
            throwOnControlWrite: kind == "control-write-throws"
        );
        var providerCalls = 0;
        await using var client = new SessionClient(
            throwing,
            new SessionClientOptions
            {
                TimeProvider = new ManualTimeProvider(
                    new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                ),
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                providerCalls++;
                return kind == "provider-throws"
                    ? ValueTask.FromException<string?>(
                        new InvalidOperationException("provider failed")
                    )
                    : new ValueTask<string?>("member");
            }
        );

        Exception? fault = null;
        try
        {
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HandshakeFailedException)
        {
            fault = ex;
        }

        var expectedProviderCalls = kind == "control-write-throws" ? 0 : 1;
        Expect.That(fault is not null, $"{kind}: handshake did not throw");
        Expect.That(
            client.RunToken.IsCancellationRequested,
            $"{kind}: run token was not cancelled"
        );
        Expect.That(
            providerCalls == expectedProviderCalls,
            $"{kind}: provider called {providerCalls} times during handshake"
        );

        // A later refresh must fail immediately without calling the token provider again.
        SessionClosedException? refreshClosed = null;
        try
        {
            await client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
        }
        catch (SessionClosedException ex)
        {
            refreshClosed = ex;
        }

        Expect.That(
            refreshClosed is not null,
            $"{kind}: refresh did not fail with SessionClosedException"
        );
        Expect.That(
            providerCalls == expectedProviderCalls,
            $"{kind}: provider was called again after failed handshake ({providerCalls})"
        );
    }

    private sealed class ThrowingCloseSession(IDuplexSession inner, bool throwOnControlWrite)
        : IDuplexSession
    {
        private readonly IDuplexStream _control = throwOnControlWrite
            ? new ThrowingWriteStream(inner.Control)
            : inner.Control;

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
            ValueTask.FromException(new InvalidOperationException("close failed"));
    }

    private sealed class ThrowingWriteStream(IDuplexStream inner) : IDuplexStream
    {
        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => ValueTask.FromException(new InvalidOperationException("write failed"));

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private static async Task HandshakeClosesProtocolViolationAsync(MemoryDuplexPair pair)
    {
        await using var client = NewClient(pair);
        var thrown = await CatchHandshakeAsync(
                client.HandshakeAsync(CancellationToken.None).AsTask()
            )
            .ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.ProtocolViolation,
            $"handshake threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"client close code {client.CloseCode}"
        );
    }

    private static async Task<HandshakeFailedException?> CatchHandshakeAsync(Task handshake)
    {
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
            return null;
        }
        catch (HandshakeFailedException ex)
        {
            return ex;
        }
    }

    private static bool IsUnauthenticated(Problem problem) =>
        string.Equals(
            problem.Type,
            ProblemCodes.TypePrefix + "unauthenticated",
            StringComparison.Ordinal
        );

    // The clock never moves unless the test moves it, so the client's handshake budget passes only when the test says so.
    private static SessionClient NewClient(
        MemoryDuplexPair pair,
        ManualTimeProvider? time = null,
        Action? provided = null,
        string? token = "refused"
    ) =>
        new(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider =
                    time
                    ?? new ManualTimeProvider(
                        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
                    ),
                CatalogVersion = new DeskCatalog().Version,
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                provided?.Invoke();
                return new ValueTask<string?>(token);
            }
        );

    private static async Task WriteHelloAndProblemAsync(MemoryDuplexPair pair, Problem problem)
    {
        await WriteAsync(
                pair,
                FrameBytes.Encode(
                    FrameType.Hello,
                    pair.Server.Codec,
                    static (codec, output) =>
                        ProtocolCodec.WriteHello(
                            codec,
                            output,
                            new Hello(new DeskCatalog().Version)
                        )
                )
            )
            .ConfigureAwait(false);
        await WriteAsync(
                pair,
                FrameBytes.Encode(
                    FrameType.Problem,
                    pair.Server.Codec,
                    (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
                )
            )
            .ConfigureAwait(false);
    }

    private static ValueTask WriteAsync(MemoryDuplexPair pair, ReadOnlyMemory<byte> frame) =>
        pair.Server.Control.WriteAsync(frame, CancellationToken.None);
}
