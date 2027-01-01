using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-264: a client whose control stream is lost to a failure of its own transport, or whose write of a control frame
// fails, ends the session as a lost connection: no session close code is sent, the session is reported closed going-away,
// a call opened afterwards fails at once and writes nothing, and the error of the write is not the failure of a refresh.
internal sealed partial class ClientRefreshFaultTests
{
    private static readonly TimeSpan LostWait = TimeSpan.FromSeconds(10);

    private static readonly Open LostCall = new("v1/items/get/{id}", []);

    private static SessionClient LostClient(
        IDuplexSession transport,
        ManualTimeProvider time,
        bool auto
    ) =>
        new(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = auto,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );

    // The connection was ended through the transport's lost-connection capability (no close code is sent); the peer reads
    // it as going-away.
    private static async Task ExpectLostWithNoCodeAsync(
        MemoryDuplexPair pair,
        HeldWriteSession transport
    )
    {
        // The peer reads the end of the connection when its transport has seen it, not at the moment the client ends it.
        await pair.Server.WhenClosed.WaitAsync(LostWait).ConfigureAwait(false);
        Expect.That(
            transport.LostConnections == 1,
            $"lost connections {transport.LostConnections}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.GoingAway,
            $"the server read {pair.Server.CloseCode?.ToReason() ?? "null"}"
        );
    }

    private static async Task ExpectCallFailsAtOnceAsync(
        SessionClient client,
        HeldWriteSession transport
    )
    {
        var opened = transport.StreamsOpened;
        var failure = await Catch(client.OpenCallAsync(LostCall, CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        Expect.That(
            failure is SessionClosedException { CloseCode: SessionCloseCode.GoingAway },
            $"the call ended with {D(failure)}"
        );
        Expect.That(transport.StreamsOpened == opened, "the call opened a stream");
    }

    /// <summary>
    /// The transport loses the control stream (no reset and no FIN from the server): the session is reported closed
    /// going-away with no close code sent, and a call opened afterwards fails at once and opens no stream.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes264_ALostControlStreamEndsTheSessionAsAGoingAwayWithNoCloseCode()
    {
        var time = Clock();
        var pair = Pair();
        var transport = new HeldWriteSession(pair.Client, heldWrite: 0);
        await using var client = LostClient(transport, time, auto: false);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        transport.LoseControl();
        await pair.Client.WhenClosed.WaitAsync(LostWait).ConfigureAwait(false);

        Expect.That(
            client.CloseCode == SessionCloseCode.GoingAway,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        await ExpectLostWithNoCodeAsync(pair, transport).ConfigureAwait(false);
        await ExpectCallFailsAtOnceAsync(client, transport).ConfigureAwait(false);

        var refresh = await Catch(
                client.RefreshAuthenticationAsync(CancellationToken.None).AsTask()
            )
            .ConfigureAwait(false);
        Expect.That(
            refresh is SessionClosedException { CloseCode: SessionCloseCode.GoingAway },
            $"the refresh ended with {D(refresh)}"
        );
    }

    /// <summary>
    /// A failure of the transport that is not one a transport reports for a lost connection is a defect of the binding: the
    /// session still ends going-away, and the failure is kept for <c>DisposeAsync</c> so it is never lost.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asserts which exception DisposeAsync raises; whatever it raises must be reported."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself, which is what it observes."
    )]
    public async Task OtSes264_AnUnknownTransportFailureEndsTheSessionAndIsKept()
    {
        var time = Clock();
        var pair = Pair();
        var transport = new HeldWriteSession(pair.Client, heldWrite: 0);
        var client = LostClient(transport, time, auto: false);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        transport.LoseControl(new InvalidOperationException("a defect of the binding"));
        await pair.Client.WhenClosed.WaitAsync(LostWait).ConfigureAwait(false);
        Expect.That(
            client.CloseCode == SessionCloseCode.GoingAway,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        var raised = await Catch(client.DisposeAsync()).ConfigureAwait(false);
        Expect.That(
            raised is InvalidOperationException { Message: "a defect of the binding" },
            $"dispose raised {D(raised)}"
        );
    }

    /// <summary>
    /// The write of a REFRESH fails: the call that waits for its answer fails with the report of the closed session, not
    /// with the error of the write, no close code is sent, and later calls fail at once.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes264_AFailedRefreshWriteEndsTheSessionAndFailsTheRefreshWithTheReport()
    {
        var time = Clock();
        var pair = Pair();

        // HELLO and AUTHENTICATE are the first two control writes; the third is the REFRESH.
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        await using var client = LostClient(transport, time, auto: false);
        var failed = 0;
        client.AuthenticationRefreshFailed += _ => Interlocked.Increment(ref failed);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await transport.Holding.WaitAsync(LostWait).ConfigureAwait(false);
        transport.FailHeldWrite();
        var ended = await Catch(refresh).ConfigureAwait(false);

        Expect.That(
            ended is SessionClosedException { CloseCode: SessionCloseCode.GoingAway },
            $"the refresh ended with {D(ended)}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.GoingAway,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        await ExpectLostWithNoCodeAsync(pair, transport).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref failed) == 0, "a manual refresh reported a failed attempt");
        await ExpectCallFailsAtOnceAsync(client, transport).ConfigureAwait(false);
    }

    /// <summary>
    /// An automatic refresh whose write fails reports <c>AuthenticationRefreshFailed</c> once, and then the session is
    /// closed going-away; the write error is not kept for <c>DisposeAsync</c>.
    /// </summary>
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
    public async Task OtSes264_AnAutomaticRefreshThatLosesTheConnectionReportsOnceThenTheClosedSession()
    {
        var time = Clock();
        var pair = Pair();
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        var client = LostClient(transport, time, auto: true);
        var problems = new List<Problem?>();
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
        await transport.Holding.WaitAsync(LostWait).ConfigureAwait(false);
        transport.FailHeldWrite();
        await pair.Client.WhenClosed.WaitAsync(LostWait).ConfigureAwait(false);
        // The automatic refresh classifies its failure and reports after the transport closed; a dispose that comes first
        // stops it, so the report is awaited before the client is disposed.
        Expect.That(
            await reported.WaitAsync(LostWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        await ExpectCallFailsAtOnceAsync(client, transport).ConfigureAwait(false);

        var dispose = await Catch(client.DisposeAsync()).ConfigureAwait(false);
        Expect.That(dispose is null, $"dispose raised {D(dispose)}");
        lock (problems)
        {
            Expect.That(problems.Count == 1, $"reported {problems.Count} failed attempts");
            Expect.That(
                problems[0] is { Status: 503, Title: "connection-lost", Detail: null },
                $"{problems[0]?.Status} {problems[0]?.Title}"
            );
        }

        Expect.That(
            client.CloseCode == SessionCloseCode.GoingAway,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        await ExpectLostWithNoCodeAsync(pair, transport).ConfigureAwait(false);
    }

    /// <summary>
    /// A dispose that cancels the wait for the write the lost connection left held does not lose the report of the failed
    /// attempt (OT-SES-264, #219). The order is fixed: the connection is lost while the refresh write is still held, and only
    /// then does the dispose cancel the refresh's wait for that write.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself, which is what it observes."
    )]
    public async Task OtSes264_ADisposeThatCancelsTheWaitAfterTheLostConnectionStillReportsTheFailedAttemptOnce()
    {
        var time = Clock();
        var pair = Pair();
        var transport = new HeldWriteSession(pair.Client, heldWrite: 3);
        var client = LostClient(transport, time, auto: true);
        var problems = new List<Problem?>();
        client.AuthenticationRefreshFailed += problem =>
        {
            lock (problems)
            {
                problems.Add(problem);
            }
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        await transport.Holding.WaitAsync(LostWait).ConfigureAwait(false);
        transport.LoseControl();
        await transport.Lost.WaitAsync(LostWait).ConfigureAwait(false);

        await client.DisposeAsync().ConfigureAwait(false);
        transport.FailHeldWrite();

        lock (problems)
        {
            Expect.That(problems.Count == 1, $"reported {problems.Count} failed attempts");
            Expect.That(
                problems[0] is { Status: 503, Title: "connection-lost" },
                $"{problems[0]?.Status} {problems[0]?.Title}"
            );
        }
    }
}
