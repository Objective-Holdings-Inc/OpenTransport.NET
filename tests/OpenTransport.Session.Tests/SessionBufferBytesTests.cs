using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-930 and section 12: the per-session byte budget is the server option <c>sessionBufferBytes</c>, 16 MiB by
/// default, which a server may lower and never raise.
/// </summary>
internal sealed class SessionBufferBytesTests
{
    private const int SixteenMebibytes = 16 * 1024 * 1024;

    [Test]
    public void OtSes930_TheDefaultIsSixteenMebibytes()
    {
        Expect.That(
            new SessionOptions().SessionBufferBytes == SixteenMebibytes,
            $"{new SessionOptions().SessionBufferBytes}"
        );
    }

    [Test]
    public void OtSes930_AValueFromOneByteToSixteenMebibytesIsAccepted()
    {
        new SessionOptions { SessionBufferBytes = 1 }.Validate();
        new SessionOptions { SessionBufferBytes = SixteenMebibytes }.Validate();
    }

    [Test]
    public void OtSes930_AValueAboveSixteenMebibytesOrBelowOneIsRefusedBeforeServe()
    {
        int[] refused = [SixteenMebibytes + 1, 0, -1, int.MinValue, int.MaxValue];
        foreach (var value in refused)
        {
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                new SessionOptions { SessionBufferBytes = value }.Validate()
            );
            var pair = new MemoryDuplexPair();
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                _ = new SessionServer(
                    pair.Server,
                    new SessionOptions { SessionBufferBytes = value },
                    new FixtureValidator(),
                    new DeskCatalog()
                )
            );
        }
    }

    /// <summary>
    /// A change to a record that the session has to hold and that does not fit the option closes the session
    /// <c>overloaded</c> (OT-SES-930); the same change fits the default budget.
    /// </summary>
    [Test]
    public async Task OtSes930_AChangePastTheOptionClosesOverloaded()
    {
        var title = new string('x', 4096);
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var small = SessionHarness.StartReady(
            recordHubs: [hub],
            sessionBufferBytes: 2048
        );
        await small.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(small, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(small, stream, BoardHub.PlanId, "Plan", 0)
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        small.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            LongLivedTests.Board(BoardHub.PlanId, title, 2)
        );
        await small.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes930_TheSameChangeFitsTheDefaultBudget()
    {
        var title = new string('x', 4096);
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        harness.Server.PublishRecord(
            BoardHub.Key,
            BoardHub.PlanId,
            LongLivedTests.Board(BoardHub.PlanId, title, 2)
        );
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, title, 2)
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }
}
