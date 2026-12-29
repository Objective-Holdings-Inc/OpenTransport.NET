// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>OT-SES-410: a record hub whose <c>OpenAsync</c> fails is a 500, whatever exception type it fails with.</summary>
internal sealed class RecordOpenFaultTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A hub that throws a cancellation of its own (a timeout it applies itself) while the call token is not
    /// cancelled has failed; the stream ends with <c>PROBLEM</c> 500 <c>internal-error</c>. The call token cancelling is
    /// what the re-judge, a reset and the end of the session do, and those own the ending.
    /// </summary>
    [Test]
    public async Task OtSes410_AHubOpenThatCancelsItselfIsAnInternalError()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new BoardHub(SessionCodecKind.MessagePack) { OpenGate = gate };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        gate.SetCanceled();

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 500 && body.Title == "internal-error", body.Title);
        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// No encoded value is empty, so a hub that opens a record with an empty first message has broken its contract: the
    /// stream ends with <c>PROBLEM</c> 500 <c>internal-error</c> and the empty message is never sent (OT-SES-410), as an
    /// empty answer of an apply does.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes410_AHubOpenWithAnEmptyRecordIsAnInternalError(bool create)
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack) { EmptyOpen = true };
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                BoardHub.Key,
                new OpenParameter(
                    "id",
                    create ? SlotValue.NullValue.Instance : new SlotValue.UuidValue(BoardHub.PlanId)
                )
            )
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
    /// A snapshot is an encoded value and no encoded value is empty: the host API refuses an empty one at the call
    /// instead of queueing a note that costs nothing.
    /// </summary>
    [Test]
    public async Task OtSes701_PublishRecordRefusesAnEmptySnapshot()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);

        ArgumentException? refused = null;
        try
        {
            harness.Server.PublishRecord(BoardHub.Key, BoardHub.PlanId, ReadOnlyMemory<byte>.Empty);
        }
        catch (ArgumentException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "an empty snapshot was accepted");
        Expect.That(refused!.ParamName == "payload", $"param {refused.ParamName}");
    }
}
