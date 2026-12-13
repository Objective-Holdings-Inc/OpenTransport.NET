// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// <see cref="SessionServer.WhenClientChannelReadyAsync"/>: the moment the server has read the client channel's
/// <c>END</c> (OT-SES-610), from which <see cref="SessionServer.PushAsync"/> queues (OT-SES-613).
/// </summary>
internal sealed class ClientChannelReadyTests
{
    private const string ItemsHub = "v1/items";

    private const string ItemsClient = "v1/items/client";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    [Test]
    public async Task OtSes610_AWaitStartedBeforeTheOpenCompletesWhenTheServerReadsEnd()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);

        // The client has not written END, so the server cannot have read it.
        Expect.That(!ready.IsCompleted, "the wait completed before END");
        var early = await PushAsync(harness, 1).ConfigureAwait(false);
        Expect.That(early == ClientPushResult.Closed, early.ToString());

        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "ready");
        var queued = await PushAsync(harness, 2).ConfigureAwait(false);
        Expect.That(queued == ClientPushResult.Queued, queued.ToString());
        await ExpectPushAsync(harness, stream, 2).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes610_AChannelAlreadyReadyCompletesTrueAtOnce()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await OpenReadyAsync(harness).ConfigureAwait(false);
        var again = harness.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None);
        Expect.That(again.IsCompletedSuccessfully, "the wait did not complete at once");
        Expect.That(await again.ConfigureAwait(false), "ready");
    }

    [Test]
    public async Task AThousandWaitersRegisteredBeforeEndAllCompleteTrue()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var waits = new Task<bool>[1000];

        // Registered from many threads; Parallel.For returns only when every wait is registered.
        Parallel.For(
            0,
            waits.Length,
            i =>
                waits[i] = harness
                    .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
                    .AsTask()
        );
        Expect.That(waits.All(w => !w.IsCompleted), "a wait completed before the channel opened");
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var results = await Task.WhenAll(waits).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(results.All(r => r), "a waiter completed false");
    }

    [Test]
    public async Task OtSes230_AReadyChannelDoesNotAnswerAWaitOnceTheSessionDrains()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyAsync(harness).ConfigureAwait(false);

        // The open channel keeps the drain waiting, so the channel is still registered and ready.
        var drain = harness.Server.DrainAsync(CancellationToken.None).AsTask();
        var drainFrame = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(drainFrame is { Type: FrameType.Drain }, $"got {drainFrame?.Type}");
        var late = harness.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None);
        Expect.That(late.IsCompletedSuccessfully, "a wait while draining did not complete at once");
        Expect.That(!await late.ConfigureAwait(false), "ready while draining");
        Expect.That(!drain.IsCompleted, "the drain did not wait for the open channel");
        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await drain.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task TheSessionEndingFirstCompletesFalse()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(!await ready.WaitAsync(Wait).ConfigureAwait(false), "ready after the close");
        var late = harness.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None);
        Expect.That(late.IsCompletedSuccessfully, "a wait after the close did not complete");
        Expect.That(!await late.ConfigureAwait(false), "ready after the close");
    }

    [Test]
    public async Task ThePeerClosingFirstCompletesFalse()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(!await ready.WaitAsync(Wait).ConfigureAwait(false), "ready after the close");
    }

    [Test]
    public async Task DisposingAServerThatNeverRanCompletesFalse()
    {
        var harness = SessionHarness.Create();
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        await harness.DisposeAsync().ConfigureAwait(false);
        Expect.That(!await ready.WaitAsync(Wait).ConfigureAwait(false), "ready after dispose");
    }

    [Test]
    public async Task OtSes230_ADrainCompletesFalseBeforeTheSessionCloses()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.Holds["v1/items/watch/{id}"] = hold;
        await harness
            .OpenOperationAsync(
                "v1/items/watch/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Wait).ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var drain = harness.Server.DrainAsync(CancellationToken.None).AsTask();
        try
        {
            Expect.That(!await ready.WaitAsync(Wait).ConfigureAwait(false), "ready while draining");
            Expect.That(!drain.IsCompleted, "the drain did not wait for the open operation");
            Expect.That(harness.Server.CloseCode is null, "closed before the drain finished");
        }
        finally
        {
            hold.TrySetResult();
        }

        await drain.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes613_TheHubEndingFirstCompletesFalse()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        harness.Server.EndClientChannel(ItemsHub);
        Expect.That(
            !await ready.WaitAsync(Wait).ConfigureAwait(false),
            "ready after the hub ended"
        );
    }

    [Test]
    public async Task OtSes613_AChannelWhoseHubEndedIsNotReady()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenReadyAsync(harness).ConfigureAwait(false);
        harness.Server.EndClientChannel(ItemsHub);
        var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");

        // The ended channel takes no push, so it cannot answer a new wait; the next channel does.
        var later = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        Expect.That(!later.IsCompleted, "the ended channel reported ready");
        var pushed = await PushAsync(harness, 3).ConfigureAwait(false);
        Expect.That(pushed == ClientPushResult.Closed, pushed.ToString());
    }

    [Test]
    public async Task CancellationEndsOnlyThatWait()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();
        var cancelled = harness.Server.WhenClientChannelReadyAsync(ItemsHub, cancel.Token).AsTask();
        var other = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        await cancel.CancelAsync().ConfigureAwait(false);
        var thrown = false;
        try
        {
            await cancelled.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            thrown = true;
        }

        Expect.That(thrown, "the cancelled wait did not throw OperationCanceledException");
        Expect.That(!other.IsCompleted, "the other wait completed");
        await OpenReadyAsync(harness).ConfigureAwait(false);
        Expect.That(await other.WaitAsync(Wait).ConfigureAwait(false), "ready");
    }

    [Test]
    public async Task AnAlreadyCancelledTokenThrows()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync().ConfigureAwait(false);
        var thrown = false;
        try
        {
            await harness
                .Server.WhenClientChannelReadyAsync(ItemsHub, cancel.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            thrown = true;
        }

        Expect.That(thrown, "an already cancelled token did not throw");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("v1/nothing")]
    [Arguments("v1/items/client")]
    [Arguments("v1/boards")]
    [Arguments("v1/items/notify")]
    public async Task AKeyThatIsNotAClientChannelHubIsRefused(string? hubKey)
    {
        await using var harness = SessionHarness.StartReady();
        var thrown = false;
        try
        {
            await harness
                .Server.WhenClientChannelReadyAsync(hubKey!, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            thrown = true;
        }

        Expect.That(thrown, $"'{hubKey}' was accepted");
    }

    [Test]
    public async Task OtSes612_AWaitAfterTheChannelEndedWaitsForTheNewChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.ChannelEnded = ended;
        var first = await OpenReadyAsync(harness).ConfigureAwait(false);
        await first
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await ended.Task.WaitAsync(Wait).ConfigureAwait(false);

        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        Expect.That(!ready.IsCompleted, "the ended channel answered the wait");
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);
        Expect.That(!ready.IsCompleted, "the wait completed before the new channel read END");
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "ready");
        var queued = await PushAsync(harness, 7).ConfigureAwait(false);
        Expect.That(queued == ClientPushResult.Queued, queued.ToString());
        await ExpectPushAsync(harness, stream, 7).ConfigureAwait(false);
    }

    private static async Task<IDuplexStream> OpenReadyAsync(SessionHarness harness)
    {
        var ready = harness
            .Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
            .AsTask();
        var stream = await harness.OpenOperationAsync(ItemsClient).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "ready");
        return stream;
    }

    private static ValueTask<ClientPushResult> PushAsync(SessionHarness harness, long count) =>
        harness.Server.PushAsync(
            "v1/items/notify",
            (codec, output) => ProtocolCodec.WriteTick(codec, output, count),
            CancellationToken.None
        );

    private static async Task ExpectPushAsync(
        SessionHarness harness,
        IDuplexStream stream,
        long count
    )
    {
        var frame = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        var reason = ProtocolCodec.ReadPush(
            harness.Duplex.Client.Codec,
            frame!.Payload.Span,
            out var push
        );
        Expect.That(reason == WireReason.None && push is not null, reason.ToString());
        var expected = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteTick(harness.Duplex.Client.Codec, expected, count)
                == WireReason.None,
            "tick"
        );
        Expect.That(push!.ValuePayload.Span.SequenceEqual(expected.WrittenSpan), "value");
    }
}
