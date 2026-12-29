using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// What a client does with the <c>PROBLEM</c> that refuses its <c>AUTHENTICATE</c> (OT-SES-221). The server's frames are
/// queued before the handshake starts, so the client reads each without waiting and every step is in a fixed order.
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
        await handshake.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            client.CloseCode == SessionCloseCode.Unauthenticated,
            $"client close code {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.Unauthenticated,
            $"server close code {pair.Server.CloseCode}"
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

        await HandshakeClosesProtocolViolationAsync(pair).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes201_AControlStreamThatEndsAfterTheRefusalWithoutACloseIsAProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        await WriteHelloAndProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await pair.Server.Control.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await HandshakeClosesProtocolViolationAsync(pair).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes222_AServerThatDoesNotCloseAfterTheRefusalIsClosedAfterTheHandshakeBudget()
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
        await handshake.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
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
        await handshake.WaitAsync(Wait).ConfigureAwait(false);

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
        await handshake.WaitAsync(Wait).ConfigureAwait(false);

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

    private static async Task HandshakeClosesProtocolViolationAsync(MemoryDuplexPair pair)
    {
        await using var client = NewClient(pair);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"client close code {client.CloseCode}"
        );
    }

    // The clock never moves unless the test moves it, so the client's handshake budget passes only when the test says so.
    private static SessionClient NewClient(
        MemoryDuplexPair pair,
        ManualTimeProvider? time = null,
        Action? provided = null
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
                return new ValueTask<string>("refused");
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
