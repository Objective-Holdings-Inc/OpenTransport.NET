using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-412: a PROBLEM that answers a REFRESH and whose type is one of the two local types is refused as a status outside
// OT-SES-401 is (OT-SES-403, reason `range`): the session closes protocol-violation, a refresh that awaits the answer fails
// with the report of the closed session, and an automatic refresh reports once with no problem and keeps no schedule.
internal sealed partial class ClientRefreshFaultTests
{
    private static Task WriteServerProblemAsync(
        MemoryDuplexPair pair,
        int status,
        string title,
        string type
    ) =>
        WriteServerControlAsync(
            pair,
            FrameType.Problem,
            (c, o) => ProtocolCodec.WriteProblem(c, o, new Problem(null, [], status, title, type))
        );

    /// <summary>A refresh that a PROBLEM of a reserved type answers closes the session and fails with the closed session.</summary>
    [Test]
    [Arguments("https://opentransport.dev/problems/connection-lost", 503, "connection-lost")]
    [Arguments(
        "https://opentransport.dev/problems/token-provider-failed",
        503,
        "token-provider-failed"
    )]
    [Arguments("https://opentransport.dev/problems/connection-lost", 400, "anything")]
    public async Task OtSes412_AReservedProblemThatAnswersARefreshClosesTheSessionProtocolViolation(
        string type,
        int status,
        string title
    )
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: false,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += _ => reported.Release();
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await WriteServerProblemAsync(pair, status, title, type).ConfigureAwait(false);

        var failure = await Catch(refresh).ConfigureAwait(false);
        Expect.That(
            failure is SessionClosedException { CloseCode: SessionCloseCode.ProtocolViolation },
            $"the refresh ended with {D(failure)}"
        );
        await pair.Client.WhenClosed.WaitAsync(ProviderWait).ConfigureAwait(false);
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        Expect.That(
            !await reported.WaitAsync(ProviderQuiet).ConfigureAwait(false),
            "a local problem that a peer wrote was given to the application"
        );
    }

    /// <summary>
    /// The type is compared byte for byte: a fragment, a trailing path or another case is another type, and the problem is
    /// an ordinary refusal that the application is told about.
    /// </summary>
    [Test]
    [Arguments("https://opentransport.dev/problems/connection-lost#x")]
    [Arguments("https://opentransport.dev/problems/connection-lost/more")]
    [Arguments("https://opentransport.dev/problems/Connection-Lost")]
    public async Task OtSes412_AnotherTypeThatAnswersARefreshIsAnOrdinaryRefusal(string type)
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: false,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        var told = new System.Collections.Generic.List<Problem?>();
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += p =>
        {
            lock (told)
            {
                told.Add(p);
            }

            reported.Release();
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await WriteServerProblemAsync(pair, 503, "connection-lost", type).ConfigureAwait(false);

        var failure = await Catch(refresh).ConfigureAwait(false);
        Expect.That(
            failure is not null and not SessionClosedException,
            $"the refresh ended with {D(failure)}"
        );
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the refusal was not reported"
        );
        lock (told)
        {
            Expect.That(
                told.Count == 1 && told[0]?.Type == type,
                "the refusal was not reported with its type"
            );
        }

        Expect.That(client.CloseCode is null, "the session closed");
    }

    /// <summary>
    /// The automatic refresh is answered with a reserved problem: the session closes protocol-violation, the failed refresh
    /// is reported once with no problem, and the schedule of OT-SES-263 ends with the session (no REFRESH follows the next
    /// delay).
    /// </summary>
    [Test]
    [Arguments("https://opentransport.dev/problems/token-provider-failed", "token-provider-failed")]
    [Arguments("https://opentransport.dev/problems/connection-lost", "connection-lost")]
    public async Task OtSes412_AReservedProblemThatAnswersAnAutomaticRefreshClosesTheSessionAndIsReportedOnceWithNoProblem(
        string type,
        string title
    )
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        var told = new System.Collections.Generic.List<Problem?>();
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += problem =>
        {
            lock (told)
            {
                told.Add(problem);
            }

            reported.Release();
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteServerProblemAsync(pair, 503, title, type).ConfigureAwait(false);

        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed refresh was not reported"
        );
        await pair.Client.WhenClosed.WaitAsync(ProviderWait).ConfigureAwait(false);
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        time.Advance(TimeSpan.FromSeconds(65));
        Expect.That(
            !await reported.WaitAsync(ProviderQuiet).ConfigureAwait(false),
            "the failed refresh was reported twice, or a retry followed the closed session"
        );
        lock (told)
        {
            Expect.That(told.Count == 1 && told[0] is null, $"told {told.Count}");
        }
    }

    /// <summary>
    /// A REFRESH of the application that its caller stopped waiting for is still due an answer (OT-SES-262): the automatic
    /// refresh waits for it. When that answer is a reserved local problem, the automatic refresh reports once with no
    /// problem, as it does for a REFRESH of its own.
    /// </summary>
    [Test]
    public async Task OtSes412_AnAutomaticRefreshThatWaitsForTheRefreshOfACallReportsAReservedAnswerOnce()
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        var told = new System.Collections.Generic.List<Problem?>();
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += problem =>
        {
            lock (told)
            {
                told.Add(problem);
            }

            reported.Release();
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnWaitingForOutstandingRefresh = () => waiting.TrySetResult();

        using var stop = new CancellationTokenSource();
        var manual = client.RefreshAuthenticationAsync(stop.Token).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await stop.CancelAsync().ConfigureAwait(false);
        var stopped = await Catch(manual).ConfigureAwait(false);
        Expect.That(stopped is OperationCanceledException, $"the call ended with {D(stopped)}");

        time.Advance(TimeSpan.FromSeconds(150));
        // The automatic refresh waits for the REFRESH of the call, which still has no answer: it adopts it.
        await waiting.Task.WaitAsync(ProviderWait).ConfigureAwait(false);
        await WriteServerProblemAsync(
                pair,
                503,
                "connection-lost",
                "https://opentransport.dev/problems/connection-lost"
            )
            .ConfigureAwait(false);

        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the automatic refresh reported nothing"
        );
        await pair.Client.WhenClosed.WaitAsync(ProviderWait).ConfigureAwait(false);
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"closed {client.CloseCode?.ToReason() ?? "null"}"
        );
        Expect.That(
            !await reported.WaitAsync(ProviderQuiet).ConfigureAwait(false),
            "the failed refresh was reported twice"
        );
        lock (told)
        {
            Expect.That(told.Count == 1 && told[0] is null, $"told {told.Count}");
        }
    }
}
