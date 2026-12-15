using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-930, section 12: a frame the server holds counts its payload plus 64 bytes against the per-session byte budget. The
/// pushes a hub queues for a client channel are such frames (#210): many tiny ones must not hold more memory than the budget
/// admits.
/// </summary>
internal sealed class ClientChannelBudgetTests
{
    private const string ItemsHub = "v1/items";

    private const string ItemsClient = "v1/items/client";

    private const string Notify = "v1/items/notify";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private static ValueTask<ClientPushResult> PushAsync(SessionHarness harness) =>
        harness.Server.PushAsync(
            Notify,
            (codec, output) => ProtocolCodec.WriteTick(codec, output, 1),
            CancellationToken.None
        );

    [Test]
    public async Task OtSes930_ThePushesOfAClientChannelAreChargedTheirPayloadPlus64Bytes()
    {
        var value = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(SessionCodecKind.MessagePack, value, 1) == WireReason.None,
            "tick"
        );
        var push = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WritePush(SessionCodecKind.MessagePack, push, Notify, value.WrittenSpan)
                == WireReason.None,
            "push"
        );
        var charge = push.WrittenCount + SessionLimits.HeldFrameOverhead;
        const int fits = 10;
        var buffer = new LocalSessionBuffer(fits * charge + charge - 1);
        await using var harness = SessionHarness.StartReady(buffer: buffer);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "ready");

        // The writer of the channel is held on its first frame, so every push stays queued and charged.
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var results = new List<ClientPushResult>();
        for (var i = 0; i <= fits; i++)
        {
            results.Add(await PushAsync(harness).ConfigureAwait(false));
        }

        for (var i = 0; i < fits; i++)
        {
            Expect.That(results[i] == ClientPushResult.Queued, $"push {i}: {results[i]}");
        }

        Expect.That(
            results[fits] == ClientPushResult.Closed,
            $"push {fits} was {results[fits]}: the budget holds {fits} pushes of {charge} bytes, not more"
        );
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
    }

    /// <summary>
    /// The record a hub holds for a stream counts its payload plus 64 bytes while the transport has not taken it
    /// (OT-SES-930), as every other held frame does (#143).
    /// </summary>
    [Test]
    public async Task OtSes930_TheRecordAHubHoldsIsChargedItsPayloadPlus64Bytes()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HoldNextOperationWrite = hold;
        harness.HeldOperationWriteEntered = entered;
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var held = harness.Server.QueuedBytes;

        hold.SetResult();
        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Message }, $"got {frame?.Type}");
        var expected = frame!.Payload.Length + SessionLimits.HeldFrameOverhead;
        Expect.That(held == expected, $"the record held {held} bytes, expected {expected}");
    }
}
