using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-263: a token provider that fails in an automatic refresh. The client sends no frame for that attempt, reports it
// once, and tries again after 5, 10, 20 and 40 s, then every 60 s, counting refusals and failures together. The clock is a
// test clock: the schedule is read off it, not waited for.
internal sealed partial class ClientRefreshFaultTests
{
    private const string ProviderSecret = "secret-credential-text-from-the-provider";

    // A short wait for something that must not happen. When the code is wrong it happens at once.
    private static readonly TimeSpan ProviderQuiet = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan ProviderWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The provider throws (at once, then from a faulted task) and returns no token, in the first three attempts of the
    /// automatic refresh. Each attempt is reported once and sends nothing; the fourth gets a token and the client
    /// sends the REFRESH after 5, 10 and 20 s.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_AFailingProviderIsReportedOncePerAttemptAndRetriedOnTheSchedule()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) =>
            {
                var call = Interlocked.Increment(ref calls);
                return call switch
                {
                    1 => new ValueTask<string?>("member"),
                    2 => throw new InvalidOperationException(ProviderSecret),
                    3 => ValueTask.FromException<string?>(new IOException(ProviderSecret)),
                    4 => ValueTask.FromResult<string?>(null),
                    _ => new ValueTask<string?>("member-renewed"),
                };
            }
        );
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
        var refreshed = new TaskCompletionSource<TimeSpan>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        client.AuthenticationRefreshed += lifetime => refreshed.TrySetResult(lifetime);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        // The refresh is due at 150 s (OT-SES-258).
        time.Advance(TimeSpan.FromMilliseconds(149_999));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == 1, $"provider calls {calls} before the due time");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        Expect.That(Volatile.Read(ref calls) == 2, $"provider calls {calls}");

        await ExpectNextAttemptAfterAsync(
                time,
                TimeSpan.FromSeconds(5),
                () => Volatile.Read(ref calls),
                expectedBefore: 2,
                reported
            )
            .ConfigureAwait(false);
        await ExpectNextAttemptAfterAsync(
                time,
                TimeSpan.FromSeconds(10),
                () => Volatile.Read(ref calls),
                expectedBefore: 3,
                reported
            )
            .ConfigureAwait(false);

        time.Advance(TimeSpan.FromMilliseconds(19_999));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == 4, $"provider calls {calls} before 20 s");
        time.Advance(TimeSpan.FromMilliseconds(1));

        // Nothing was written for the failed attempts: the REFRESH is the first control frame after the handshake.
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        await refreshed.Task.WaitAsync(ProviderWait).ConfigureAwait(false);

        lock (problems)
        {
            Expect.That(problems.Count == 3, $"reported {problems.Count} failed attempts");
            foreach (var problem in problems)
            {
                Expect.That(
                    problem
                        is {
                            Status: 503,
                            Title: "token-provider-failed",
                            Detail: null,
                            Errors.Count: 0,
                        }
                        && problem.Type == ProblemCodes.TypePrefix + "token-provider-failed",
                    $"{problem?.Status} {problem?.Title} {problem?.Detail}"
                );
            }
        }

        Expect.That(pair.Client.CloseCode is null, $"client closed {pair.Client.CloseCode}");
    }

    /// <summary>
    /// A provider that always fails: the delays are 5, 10, 20 and 40 s and then 60 s for every later attempt, and the
    /// failure of the provider stays out of the application's way (no exception from <c>DisposeAsync</c>).
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_TheDelayGrowsToSixtySecondsAndStays()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) =>
                Interlocked.Increment(ref calls) == 1
                    ? new ValueTask<string?>("member")
                    : throw new InvalidOperationException(ProviderSecret)
        );
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += _ => reported.Release();
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        var expectedCalls = 2;
        foreach (var delay in new[] { 5, 10, 20, 40, 60, 60, 60 })
        {
            await ExpectNextAttemptAfterAsync(
                    time,
                    TimeSpan.FromSeconds(delay),
                    () => Volatile.Read(ref calls),
                    expectedCalls,
                    reported
                )
                .ConfigureAwait(false);
            expectedCalls++;
        }

        Expect.That(pair.Client.CloseCode is null, $"client closed {pair.Client.CloseCode}");
    }

    /// <summary>
    /// A refused REFRESH and a failed provider are counted together: the provider fails once (5 s), the next attempt is
    /// refused by the server, and the delay after that refusal is the second step, 10 s. A refresh that succeeds then
    /// resets the schedule, so the next failure waits 5 s again.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_RefusalsAndProviderFailuresAreCountedTogetherAndASuccessResets()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) =>
            {
                var call = Interlocked.Increment(ref calls);
                return call switch
                {
                    2 or 5 => throw new InvalidOperationException(ProviderSecret),
                    _ => new ValueTask<string?>("member-" + call),
                };
            }
        );
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += _ => reported.Release();
        using var refreshed = new SemaphoreSlim(0);
        client.AuthenticationRefreshed += _ => refreshed.Release();
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        Expect.That(Volatile.Read(ref calls) == 2, $"provider calls {calls}");

        // 5 s after the failed provider the client asks again and sends the REFRESH, which the server refuses.
        time.Advance(TimeSpan.FromSeconds(5));
        var first = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(first.Type == FrameType.Refresh, $"got {first.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Problem,
                (c, o) => ProtocolCodec.WriteProblem(c, o, ProblemCodes.Unauthenticated)
            )
            .ConfigureAwait(false);
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );

        // The refusal is the second failed attempt: the next one is 10 s later and not 5 s.
        time.Advance(TimeSpan.FromMilliseconds(9_999));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == 3, $"provider calls {calls} before 10 s");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var second = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(second.Type == FrameType.Refresh, $"got {second.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        Expect.That(
            await refreshed.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the refresh was not answered"
        );

        // The success reset the schedule: the refresh is due 150 s later, the provider fails (call 5), and the next
        // attempt is 5 s after that and not 20 s.
        time.Advance(TimeSpan.FromSeconds(150));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        Expect.That(Volatile.Read(ref calls) == 5, $"provider calls {calls}");
        time.Advance(TimeSpan.FromMilliseconds(4_999));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == 5, $"provider calls {calls} before 5 s");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var third = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(third.Type == FrameType.Refresh, $"got {third.Type}");
    }

    /// <summary>
    /// A call of <c>RefreshAuthenticationAsync</c> is not an automatic attempt: the application that called it gets the
    /// provider's own exception, nothing is reported and no schedule starts.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_ACallerOfRefreshAuthenticationGetsTheProvidersException()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: false,
            (_, _) =>
                Interlocked.Increment(ref calls) == 1
                    ? new ValueTask<string?>("member")
                    : throw new InvalidOperationException(ProviderSecret)
        );
        var reports = 0;
        client.AuthenticationRefreshFailed += _ => Interlocked.Increment(ref reports);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var failure = await Catch(
                client.RefreshAuthenticationAsync(CancellationToken.None).AsTask()
            )
            .ConfigureAwait(false);
        Expect.That(
            failure is InvalidOperationException { Message: ProviderSecret },
            $"the call ended with {D(failure)}"
        );
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref reports) == 0, $"reported {reports}");
        Expect.That(Volatile.Read(ref calls) == 2, $"provider calls {calls}");
    }

    /// <summary>A provider that returns an empty token returned no token: a failed attempt, nothing is written.</summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_AnEmptyTokenIsNoToken()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) => new ValueTask<string?>(Interlocked.Increment(ref calls) == 1 ? "member" : "")
        );
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += _ => reported.Release();
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        var nothing = pair.Server.Control.ReadAsync(CancellationToken.None).AsTask();
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(!nothing.IsCompleted, "a frame was written for the empty token");
    }

    /// <summary>
    /// The event is raised after the refresh gate is let go: a handler that waits for another refresh does not deadlock the
    /// refresh that reported to it.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes263_AHandlerThatWaitsForARefreshDoesNotDeadlockTheReport()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) =>
                Interlocked.Increment(ref calls) == 1
                    ? new ValueTask<string?>("member")
                    : throw new InvalidOperationException(ProviderSecret)
        );
        var handled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        client.AuthenticationRefreshFailed += _ =>
        {
            // The handler blocks on a refresh of its own, as an application that retries from the event would.
            var again = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
            handled.TrySetResult(
                ((IAsyncResult)again).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5))
            );
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        var finished = await handled.Task.WaitAsync(ProviderWait).ConfigureAwait(false);
        Expect.That(
            finished,
            "the refresh of the handler waited for the gate of the refresh that reported"
        );
    }

    /// <summary>
    /// A client decides on the <c>type</c> of a refusal, never on its <c>title</c> (OT-SES-403): an application problem that
    /// is titled <c>subject-changed</c> is an ordinary refusal and the automatic refresh tries again after 5 s.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes403_ARefusalIsToldByItsTypeAndNotByItsTitle()
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: true,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        using var reported = new SemaphoreSlim(0);
        client.AuthenticationRefreshFailed += _ => reported.Release();
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        var problem = new Problem(
            null,
            [],
            403,
            "subject-changed",
            "https://app.example/problems/subject-changed"
        );
        await WriteServerControlAsync(
                pair,
                FrameType.Problem,
                (c, o) => ProtocolCodec.WriteProblem(c, o, problem)
            )
            .ConfigureAwait(false);
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the refusal was not reported"
        );

        time.Advance(TimeSpan.FromSeconds(5));
        var retried = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(retried.Type == FrameType.Refresh, $"got {retried.Type}");
    }

    // The wait before an attempt is exactly `delay`: nothing happens one millisecond short of it, and the attempt
    // fails (and is reported) at it.
    private static async Task ExpectNextAttemptAfterAsync(
        ManualTimeProvider time,
        TimeSpan delay,
        Func<int> calls,
        int expectedBefore,
        SemaphoreSlim reported
    )
    {
        time.Advance(delay - TimeSpan.FromMilliseconds(1));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(calls() == expectedBefore, $"provider calls {calls()} before {delay}");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Expect.That(
            await reported.WaitAsync(ProviderWait).ConfigureAwait(false),
            "the failed attempt was not reported"
        );
        Expect.That(
            calls() == expectedBefore + 1,
            $"provider calls {calls()} after {delay}, expected {expectedBefore + 1}"
        );
    }
}
