using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-265: a client that refreshes by itself sends its first automatic REFRESH no sooner than 10 s after it read
// AUTHENTICATED, and each later one no sooner than 10 s after it sent the previous REFRESH when that was answered with
// REFRESHED. A lifetime the peer sends does not move the floor; after a refusal the backoff applies and not the floor.
internal sealed partial class ClientRefreshFaultTests
{
    private static readonly TimeSpan Floor = TimeSpan.FromSeconds(10);

    private static SessionClient FloorClient(
        MemoryDuplexPair pair,
        ManualTimeProvider time,
        Func<int> counter
    ) =>
        Client(
            pair,
            time,
            auto: true,
            (_, _) =>
            {
                _ = counter();
                return new ValueTask<string?>("member-" + Guid.NewGuid());
            }
        );

    // The control loop applies the lifetime and raises the event after the timer is armed, so the event is the moment the
    // clock may be moved without racing the arming of the next refresh.
    private static async Task AnswerRefreshedAsync(
        MemoryDuplexPair pair,
        SessionClient client,
        long microseconds
    )
    {
        using var applied = new SemaphoreSlim(0);
        void On(TimeSpan lifetime) => applied.Release();
        client.AuthenticationRefreshed += On;
        try
        {
            await WriteServerControlAsync(
                    pair,
                    FrameType.Refreshed,
                    (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(microseconds))
                )
                .ConfigureAwait(false);
            Expect.That(
                await applied.WaitAsync(ProviderWait).ConfigureAwait(false),
                "the REFRESHED was not applied"
            );
        }
        finally
        {
            client.AuthenticationRefreshed -= On;
        }
    }

    private static async Task RefuseAsync(MemoryDuplexPair pair, SessionClient client)
    {
        using var refused = new SemaphoreSlim(0);
        void On(Problem? problem) => refused.Release();
        client.AuthenticationRefreshFailed += On;
        try
        {
            await WriteServerControlAsync(
                    pair,
                    FrameType.Problem,
                    (c, o) => ProtocolCodec.WriteProblem(c, o, ProblemCodes.Unauthenticated)
                )
                .ConfigureAwait(false);
            Expect.That(
                await refused.WaitAsync(ProviderWait).ConfigureAwait(false),
                "the refusal was not applied"
            );
        }
        finally
        {
            client.AuthenticationRefreshFailed -= On;
        }
    }

    /// <summary>A first lifetime of one second is refreshed at 10 s, not at its half (scenario <c>client-refresh-floor-after-a-short-first-lifetime</c>).</summary>
    [Test]
    public async Task OtSes265_TheFirstAutomaticRefreshWaitsTenSecondsAfterAuthenticated()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = FloorClient(pair, time, () => Interlocked.Increment(ref calls));
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        var before = Volatile.Read(ref calls);

        time.Advance(Floor - TimeSpan.FromMilliseconds(1));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == before, "the refresh went before the floor");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
    }

    /// <summary>
    /// A REFRESHED whose lifetime is one microsecond does not drive the token source at the rate of a round trip: the next
    /// automatic REFRESH is 10 s after the previous one was sent (scenario <c>client-refresh-floor-after-a-short-lifetime</c>).
    /// </summary>
    [Test]
    public async Task OtSes265_ALifetimeThePeerSendsDoesNotMoveTheFloor()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = FloorClient(pair, time, () => Interlocked.Increment(ref calls));
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await AnswerRefreshedAsync(pair, client, 1).ConfigureAwait(false);
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        var before = Volatile.Read(ref calls);

        time.Advance(Floor - TimeSpan.FromMilliseconds(1));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == before, "the refresh went before the floor");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
    }

    /// <summary>The floor counts from the moment the REFRESH was sent, not from the answer: an answer 3 s late leaves 7 s.</summary>
    [Test]
    public async Task OtSes265_TheFloorCountsFromTheSendAndNotFromTheAnswer()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = FloorClient(pair, time, () => Interlocked.Increment(ref calls));
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(3));
        await AnswerRefreshedAsync(pair, client, 1).ConfigureAwait(false);
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        var before = Volatile.Read(ref calls);

        // 10 s after the send is 7 s after the answer.
        time.Advance(TimeSpan.FromSeconds(7) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == before, "the refresh went before the floor");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
    }

    /// <summary>An answer later than the floor leaves no wait: the schedule of the short lifetime applies.</summary>
    [Test]
    public async Task OtSes265_AnAnswerLaterThanTheFloorLeavesNoWait()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = FloorClient(pair, time, () => Interlocked.Increment(ref calls));
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        time.Advance(Floor + TimeSpan.FromSeconds(1));
        await AnswerRefreshedAsync(pair, client, 1).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
    }

    /// <summary>
    /// After a refusal the backoff of 5 s applies and not the floor: the REFRESH that follows a short lifetime waits the 10 s
    /// of the floor, and when that one is refused the next goes 5 s later, not 10 s (scenario
    /// <c>client-refresh-backoff-after-a-refusal-is-not-the-floor</c>).
    /// </summary>
    [Test]
    public async Task OtSes265_AfterARefusalTheBackoffAppliesAndNotTheFloor()
    {
        var time = Clock();
        var pair = Pair();
        var calls = 0;
        await using var client = FloorClient(pair, time, () => Interlocked.Increment(ref calls));
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await AnswerRefreshedAsync(pair, client, 1).ConfigureAwait(false);
        time.Advance(Floor);
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        await RefuseAsync(pair, client).ConfigureAwait(false);
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        var before = Volatile.Read(ref calls);

        time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(ProviderQuiet).ConfigureAwait(false);
        Expect.That(Volatile.Read(ref calls) == before, "the retry went before the backoff");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
    }
}
