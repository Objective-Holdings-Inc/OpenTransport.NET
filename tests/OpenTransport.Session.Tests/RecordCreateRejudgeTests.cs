// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-253, OT-SES-700: a record hub stream is re-judged at <c>REFRESHED</c>, and the record read check runs only
/// once the stream has a record id. A create has none while the hub's <c>OpenAsync</c> runs, so the open itself checks
/// the principal that holds the session when the id appears.
/// </summary>
internal sealed class RecordCreateRejudgeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A refresh lands while a create is in <c>OpenAsync</c>: the new principal still holds the role, so the role gate
    /// passes, and the read check cannot run (no id yet). When the hub returns the new record the open checks the
    /// principal that holds the session now: a principal that may read it gets the record; one that may not gets the
    /// one <c>PROBLEM</c> 403 and nothing else; a read check that fails is a 500 (OT-SES-410), whether it throws or
    /// cancels itself.
    /// </summary>
    [Test]
    [Arguments("allowed", 0)]
    [Arguments("denied", 403)]
    [Arguments("throws", 500)]
    [Arguments("cancels", 500)]
    public async Task OtSes253_700_ACreateThatOutlastsARefreshIsReadCheckedWhenItsIdAppears(
        string readCheck,
        int status
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var create = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await hub.OpenEntered!.Task.WaitAsync(Wait).ConfigureAwait(false);

        // The refresh drops the admin role. The admin-only channel opened after the create is re-judged and ended:
        // the re-judge walks the streams in the order they opened, so by the time it has finished that stream it
        // has passed the create.
        var admin = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.LiveCount == 2).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Wait).ConfigureAwait(false);
        var adminEnd = await harness.ReadStreamAsync(admin).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(adminEnd is { Type: FrameType.Problem }, $"got {adminEnd?.Type}");

        // What the principal that holds the session now may do with the record the hub is about to create.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        switch (readCheck)
        {
            case "denied":
                hub.DenyRead = true;
                break;
            case "throws":
                gate.SetException(new InvalidOperationException("The read check failed."));
                hub.MayReadGate = gate;
                break;
            case "cancels":
                gate.SetCanceled();
                hub.MayReadGate = gate;
                break;
            default:
                break;
        }

        hub.OpenGate.SetResult();

        var first = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
        if (status == 0)
        {
            Expect.That(first is { Type: FrameType.Message }, $"got {first?.Type}");
            Expect.That(harness.Server.CloseCode is null, "session closed");
            return;
        }

        Expect.That(first is { Type: FrameType.Problem }, $"the create sent {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == status, $"{body.Status} {body.Title}");
        var next = await harness.ReadStreamAsync(create).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }
}
