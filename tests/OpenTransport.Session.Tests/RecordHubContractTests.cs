// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>What a record hub may answer with, and what the session does when it answers with something else.</summary>
internal sealed class RecordHubContractTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// OT-SES-703: a refusal of one client message ends the stream with a <c>PROBLEM</c> of status 400, 403, 409 or 422.
    /// The factory refuses any other status, so a hub cannot end a stream with one the wire does not allow.
    /// </summary>
    [Test]
    [Arguments(400, true)]
    [Arguments(403, true)]
    [Arguments(409, true)]
    [Arguments(422, true)]
    [Arguments(401, false)]
    [Arguments(404, false)]
    [Arguments(413, false)]
    [Arguments(429, false)]
    [Arguments(500, false)]
    [Arguments(503, false)]
    public void OtSes703_ARefusalOfOneMessageHasOneOfTheFourStatuses(int status, bool allowed)
    {
        var problem = ProblemCodes.Create(status, "refused");
        if (allowed)
        {
            var result = RecordApplyResult.Fault(problem);
            Expect.That(
                result.Kind == RecordApplyKind.Fault && ReferenceEquals(result.Problem, problem),
                $"the fault of status {status} was not kept"
            );
            return;
        }

        Expect.Throws<ArgumentOutOfRangeException>(() => RecordApplyResult.Fault(problem));
    }

    /// <summary>
    /// An in-band response or a snapshot is an encoded value, and no encoded value is empty. A hub that answers with
    /// an empty payload broke its contract: the stream ends with <c>PROBLEM</c> 500 <c>internal-error</c>
    /// (OT-SES-410) instead of an empty <c>MESSAGE</c> that costs nothing against the queue.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes410_AnEmptyAnswerOfTheHubIsAnInternalError(bool inBand)
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .ConfigureAwait(false);
        if (inBand)
        {
            hub.InBand = [];
        }
        else
        {
            hub.EmptySnapshot = true;
        }

        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("Plan B", null))
            .ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 500 && body.Title == "internal-error", body.Title);
        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-SES-700: a create the hub refuses (the principal may not create) is <c>PROBLEM</c> 403 <c>forbidden</c>, and
    /// the session stops reading the stream. The role gate has its own test; this is the hub's answer.
    /// </summary>
    [Test]
    public async Task OtSes700_ACreateTheHubRefusesIsForbidden()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack) { AllowCreate = false };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Cancel).ConfigureAwait(false);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }
}
