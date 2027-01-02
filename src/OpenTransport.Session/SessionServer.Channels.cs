// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

public sealed partial class SessionServer
{
    /// <summary>
    /// Queues one server-to-client call on the open client channel of its hub (OT-SES-611, OT-SES-613).
    /// This returns when the call is queued or refused. It does not wait for the peer to read.
    /// </summary>
    /// <param name="operationKey">The <c>push</c> operation key.</param>
    /// <param name="write">Writes the response value. A refusal is not queued.</param>
    /// <param name="cancellationToken">Cancels before the call is queued. A queued call is not cancelled.</param>
    /// <returns>What happened to the call.</returns>
    public ValueTask<ClientPushResult> PushAsync(
        string operationKey,
        ClientPushWrite write,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !_catalog.TryGet(operationKey, out var descriptor)
            || descriptor is null
            || descriptor.Shape != CallShape.Push
            || string.IsNullOrEmpty(descriptor.HubKey)
        )
        {
            return new ValueTask<ClientPushResult>(ClientPushResult.Closed);
        }

        var value = new ArrayBufferWriter<byte>();
        var valueReason = write(_transport.Codec, value);
        if (valueReason != WireReason.None)
        {
            return new ValueTask<ClientPushResult>(ClientPushResult.Refused);
        }

        var payload = new ArrayBufferWriter<byte>();
        var pushReason = ProtocolCodec.WritePush(
            _transport.Codec,
            payload,
            operationKey,
            value.WrittenSpan
        );
        if (pushReason != WireReason.None || payload.WrittenCount > SessionLimits.MessagePayload)
        {
            return new ValueTask<ClientPushResult>(ClientPushResult.Refused);
        }

        var frame = FrameBytes.Encode(new SessionFrame(FrameType.Push, payload.WrittenMemory));
        var note = new ChannelNote
        {
            Frame = frame,
            Charge = payload.WrittenCount + SessionLimits.HeldFrameOverhead,
            PayloadBytes = payload.WrittenCount,
        };
        lock (_gate)
        {
            if (
                !_channels.TryGetValue(descriptor.HubKey, out var found)
                || found.Channel is not { } box
                || !box.Ready
                || box.Stopped
                || box.HubEnded
            )
            {
                return new ValueTask<ClientPushResult>(ClientPushResult.Closed);
            }

            if (box.Terminal)
            {
                return new ValueTask<ClientPushResult>(ClientPushResult.Closed);
            }

            var nextCalls = box.Calls + 1;
            var nextBytes = box.PayloadBytes + note.PayloadBytes;
            if (
                nextCalls > SessionLimits.ClientChannelQueueCalls
                || nextBytes > SessionLimits.ClientChannelQueueBytes
            )
            {
                box.Terminal = true;
                // The queue reached its limit: the PROBLEM 503 that ends the channel has the terminal write deadline from now
                // (OT-SES-613, OT-SES-944).
                found.ArmEndingDeadline();
                PulseChannel(box);
                return new ValueTask<ClientPushResult>(ClientPushResult.Closed);
            }

            if (!TryReserveLocked(note.Charge))
            {
                CloseFireAndForget(SessionCloseCode.Overloaded);
                return new ValueTask<ClientPushResult>(ClientPushResult.Closed);
            }

            box.Pending.Enqueue(note);
            box.Calls = nextCalls;
            box.PayloadBytes = nextBytes;
            if (
                box.Calls == SessionLimits.ClientChannelQueueCalls
                || box.PayloadBytes == SessionLimits.ClientChannelQueueBytes
            )
            {
                box.Terminal = true;
                found.ArmEndingDeadline();
            }

            PulseChannel(box);
        }

        return new ValueTask<ClientPushResult>(ClientPushResult.Queued);
    }

    /// <summary>
    /// Waits until the client channel of a hub can take calls: the server has read the channel's <c>END</c>
    /// (OT-SES-610), and from then on <see cref="PushAsync"/> queues (OT-SES-613). A channel that is already ready
    /// completes at once. A channel that ended, or whose hub ended, does not answer: a later wait waits for the next
    /// channel the client opens (OT-SES-612).
    /// </summary>
    /// <param name="hubKey">The hub path, the catalog key without <c>/client</c>.</param>
    /// <param name="cancellationToken">Cancels this wait only.</param>
    /// <returns>
    /// True when the channel is ready. False when the session closes, drains or is disposed first, or the hub ends
    /// first (<see cref="EndClientChannel"/>).
    /// </returns>
    /// <remarks>
    /// True is a snapshot: the channel can end (a reset, <c>client-too-slow</c>, the hub or the session ending) before
    /// the caller resumes, so a later <see cref="PushAsync"/> can still return <see cref="ClientPushResult.Closed"/>.
    /// Await the returned task once.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="hubKey"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="hubKey"/> is empty, or the catalog has no client channel <c>hubKey/client</c> of that hub.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<bool> WhenClientChannelReadyAsync(
        string hubKey,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(hubKey);
        if (
            !_catalog.TryGet(hubKey + "/client", out var descriptor)
            || descriptor is null
            || descriptor.Shape != CallShape.ClientChannel
            || !string.Equals(descriptor.HubKey, hubKey, StringComparison.Ordinal)
        )
        {
            throw new ArgumentException(
                "The catalog has no client channel of this hub.",
                nameof(hubKey)
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        Task<bool> wait;
        lock (_gate)
        {
            // A session that closes, drains or is disposed answers false, even while a ready channel is still registered.
            if (_channelWaitsEnded)
            {
                return new ValueTask<bool>(false);
            }

            if (
                _channels.TryGetValue(hubKey, out var found)
                && found.Channel is { } box
                && TakesCalls(box)
            )
            {
                return new ValueTask<bool>(true);
            }

            if (!_channelWaits.TryGetValue(hubKey, out var pending))
            {
                pending = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _channelWaits.Add(hubKey, pending);
            }

            wait = pending.Task;
        }

        return new ValueTask<bool>(wait.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// The hub has ended. The open channel sends the calls already queued, then <c>END</c> (OT-SES-613).
    /// A channel already ending for <c>client-too-slow</c> keeps that ending.
    /// </summary>
    /// <param name="hubKey">The hub path, the catalog key without <c>/client</c>.</param>
    public void EndClientChannel(string hubKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(hubKey);
        lock (_gate)
        {
            CompleteChannelWaitLocked(hubKey, ready: false);
            if (!_channels.TryGetValue(hubKey, out var found) || found.Channel is not { } box)
            {
                return;
            }

            if (box.Stopped || box.Terminal)
            {
                return;
            }

            box.HubEnded = true;
            if (box.Ready)
            {
                // The channel's writer runs: the END has the deadline from now. A channel that is not ready yet gets it
                // when the writer starts.
                found.ArmEndingDeadline();
            }

            PulseChannel(box);
        }
    }

    /// <summary>
    /// Resets the open client channel of <paramref name="hubKey"/> with <c>internal-error</c> so the client
    /// reopens and reloads (OT-SES-612, OT-SES-613). Safe to call when no channel is open or one is already ending.
    /// </summary>
    /// <param name="hubKey">The hub path, the catalog key without <c>/client</c>.</param>
    internal void ResetClientChannel(string hubKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(hubKey);
        ClientChannelBox boxToPulse;
        LiveStream? found;
        lock (_gate)
        {
            if (
                !_channels.TryGetValue(hubKey, out found)
                || found.Channel is not { } box
                || box.Stopped
            )
            {
                return;
            }

            box.Stopped = true;
            ReleaseChannelLocked(box);
            boxToPulse = box;
        }

        // Claim ServerEnded and StreamResetCode.InternalError before waking WriteChannelAsync so the
        // peer observes internal-error rather than cancel on WebTransport.
        _ = ResetClientChannelFireAndForgetAsync(found);
        lock (_gate)
        {
            PulseChannel(boxToPulse);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Resetting a client channel from group delivery must not throw back to the backplane subscriber; transport failures during teardown are observed here."
    )]
    private async Task ResetClientChannelFireAndForgetAsync(LiveStream live)
    {
        try
        {
            await AbandonAndStopWebSocketClientSendingAsync(live, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The stream is already stopped and released; a transport failure during reset cannot be surfaced to the subscriber.
        }
    }

    private async Task DriveClientChannelAsync(
        LiveStream opened,
        OperationDescriptor descriptor,
        long principalVersion,
        Action onJoinedLive,
        CancellationToken cancellationToken
    )
    {
        // Step 5 (OT-SES-313) claimed _channels[hubKey] before OT-SES-317. Here we finish joining _live
        // (re-checking authorization if a REFRESH raced) and read the client's END (OT-SES-610, OT-SES-613).
        var box =
            opened.Channel
            ?? throw new InvalidOperationException("The client channel has no state.");
        var hubKey = box.HubKey;
        var stream = opened.Inner;

        var authOutcome = AuthorizationOutcome.Allow;
        var checkedVersion = principalVersion;
        BeforeLiveJoin?.Invoke();
        while (true)
        {
            SessionPrincipal? stored = null;
            long storedVersion = 0;
            Task? refreshing;
            lock (_gate)
            {
                if (IsEnding())
                {
                    authOutcome = AuthorizationOutcome.Ending;
                    break;
                }

                refreshing = _scopeRefreshPending?.Task;
                if (refreshing is null)
                {
                    stored = StoredSinceLocked(descriptor, checkedVersion);
                    if (stored is not null)
                    {
                        storedVersion = _principalVersion;
                    }
                    else if (stream.PeerReset is not null)
                    {
                        authOutcome = AuthorizationOutcome.Ending;
                        break;
                    }
                    else
                    {
                        _live.Add(opened);
                        break;
                    }
                }
            }

            if (refreshing is not null)
            {
                await refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            authOutcome = await AuthorizeAsync(stored, descriptor, cancellationToken)
                .ConfigureAwait(false);
            if (authOutcome != AuthorizationOutcome.Allow)
            {
                break;
            }

            checkedVersion = storedVersion;
        }

        if (authOutcome == AuthorizationOutcome.Ending)
        {
            ReleaseChannelClaim(hubKey, opened);
            return;
        }

        // OT-SES-253: a refresh stored after the open was judged and took its snapshot without this stream.
        if (authOutcome != AuthorizationOutcome.Allow)
        {
            ReleaseChannelClaim(hubKey, opened);
            await WriteStreamProblemAsync(
                    stream,
                    authOutcome == AuthorizationOutcome.Deny
                        ? ProblemCodes.Forbidden
                        : ProblemCodes.InternalError,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        onJoinedLive();

        // The call token is what a refresh re-judge cancels (OT-SES-253). The session token stays up.
        using var callStop = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            opened.CallCts.Token
        );
        var end = await ReadUntilClientEndAsync(opened, callStop.Token).ConfigureAwait(false);
        if (!end)
        {
            return;
        }

        lock (_gate)
        {
            box.Ready = true;
            if (box.HubEnded)
            {
                opened.ArmEndingDeadline();
            }

            PulseChannel(box);
            if (TakesCalls(box))
            {
                CompleteChannelWaitLocked(hubKey, ready: true);
            }
        }

        using var tailStop = CancellationTokenSource.CreateLinkedTokenSource(callStop.Token);
        var tail = ReadChannelTailAsync(opened, tailStop.Token);
        try
        {
            await WriteChannelAsync(opened, callStop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && opened.ServerEnded)
        {
            // The transport failed the terminal frame or a later step of it, and the stream gate has ended the stream
            // (the reset of OT-SES-259, or the frame that went out): the stream has its one ending, and the failure is
            // observed here instead of faulting the operation task, which nobody awaits. An exception from the queue's
            // own invariants finds the stream not ended and goes on.
        }
        finally
        {
            await tailStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await tail.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The tail stops when the writer finishes or the session ends.
            }
        }
    }

    private async Task<bool> ReadUntilClientEndAsync(
        LiveStream live,
        CancellationToken cancellationToken
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var raw = await live.Inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0)
            {
                return false;
            }

            var reason = FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            if (reason != FrameReason.None || frame is null || consumed != raw.Length)
            {
                await ResetOnceAsync(live, StreamResetCode.FrameError, CancellationToken.None)
                    .ConfigureAwait(false);
                return false;
            }

            if (frame.Type == FrameType.End)
            {
                return true;
            }

            // OT-SES-320: a client channel carries no request.
            await ResetOnceAsync(live, StreamResetCode.FrameError, CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }

        return false;
    }

    private async Task ReadChannelTailAsync(LiveStream live, CancellationToken cancellationToken)
    {
        var box = live.Channel ?? throw new InvalidOperationException("The channel has no queue.");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var raw = await live.Inner.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (raw.Length == 0)
                {
                    if (live.Inner.PeerReset is not null)
                    {
                        lock (_gate)
                        {
                            box.Stopped = true;
                            PulseChannel(box);
                        }
                    }

                    return;
                }

                lock (_gate)
                {
                    box.Stopped = true;
                    PulseChannel(box);
                }

                await ResetOnceAsync(live, StreamResetCode.FrameError, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The writer finished, or the session is closing.
        }
    }

    private async Task WriteChannelAsync(LiveStream live, CancellationToken cancellationToken)
    {
        // OT-SES-944, OT-SES-613: the PROBLEM 503 of a full queue, and the END of a hub that ended, have the terminal write
        // deadline counted from the moment the ending is decided; every write of the writer is cut off at it, so a peer that
        // never reads cannot hold the stream or its queue.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            live.EndingToken
        );
        var token = linked.Token;
        var box = live.Channel ?? throw new InvalidOperationException("The channel has no queue.");
        while (!cancellationToken.IsCancellationRequested)
        {
            ChannelNote note = default;
            Task? wait = null;
            var terminal = false;
            var hubEnded = false;
            lock (_gate)
            {
                if (box.Stopped || live.Inner.PeerReset is not null)
                {
                    return;
                }

                if (box.Pending.Count > 0)
                {
                    note = box.Pending.Dequeue();
                }
                else if (box.Terminal)
                {
                    terminal = true;
                }
                else if (box.HubEnded)
                {
                    hubEnded = true;
                }
                else
                {
                    wait = box.Signal.Task;
                }
            }

            if (wait is not null)
            {
                await wait.WaitAsync(token).ConfigureAwait(false);
                continue;
            }

            if (terminal)
            {
                var problem = FrameBytes.Encode(
                    FrameType.Problem,
                    _transport.Codec,
                    (codec, output) =>
                        ProtocolCodec.WriteProblem(codec, output, ProblemCodes.ClientTooSlow)
                );
                await live
                    .Gated.WriteTerminalAsync(problem, frameWritten: null, token)
                    .ConfigureAwait(false);
                return;
            }

            if (hubEnded)
            {
                await live
                    .Gated.WriteTerminalAsync(
                        FrameBytes.Encode(SessionFrame.End),
                        frameWritten: null,
                        token
                    )
                    .ConfigureAwait(false);
                return;
            }

            var frame =
                note.Frame ?? throw new InvalidOperationException("A queued call has no frame.");
            try
            {
                await live.Gated.WriteChargedAsync(frame, note.Charge, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (live.NoOneElseEnds(ex))
            {
                // The transport failed a write of the channel (an invariant of the queue is not caught here). The
                // stream ends with the reset of OT-SES-259, which is its one ending (OT-SES-330), and the writer
                // stops: the failure is handled, so it is not left to the operation task, which nobody observes.
                await AbandonAndStopWebSocketClientSendingAsync(live, token).ConfigureAwait(false);
                return;
            }
            finally
            {
                if (note.Charge > 0)
                {
                    lock (_gate)
                    {
                        ReleaseReservedLocked(note.Charge);
                    }
                }
            }

            if (live.Inner.PeerReset is not null)
            {
                return;
            }

            lock (_gate)
            {
                box.Calls -= 1;
                box.PayloadBytes -= note.PayloadBytes;
                if (box.Calls < 0)
                {
                    box.Calls = 0;
                }

                if (box.PayloadBytes < 0)
                {
                    box.PayloadBytes = 0;
                }
            }
        }
    }

    private void ReleaseChannelLocked(ClientChannelBox box)
    {
        while (box.Pending.Count > 0)
        {
            var note = box.Pending.Dequeue();
            ReleaseReservedLocked(note.Charge);
        }
    }

    private static bool TakesCalls(ClientChannelBox box) =>
        box.Ready && !box.Stopped && !box.Terminal && !box.HubEnded;

    private void CompleteChannelWaitLocked(string hubKey, bool ready)
    {
        if (_channelWaits.Remove(hubKey, out var pending))
        {
            pending.TrySetResult(ready);
        }
    }

    /// <summary>The session closes, drains or is disposed: every wait completes false, and so does every later one.</summary>
    private void EndChannelWaitsLocked()
    {
        _channelWaitsEnded = true;
        foreach (var pending in _channelWaits.Values)
        {
            pending.TrySetResult(false);
        }

        _channelWaits.Clear();
    }

    private void EndChannelWaits()
    {
        lock (_gate)
        {
            EndChannelWaitsLocked();
        }
    }

    private static void PulseChannel(ClientChannelBox box)
    {
        box.Signal.TrySetResult();
        box.Signal = NewSignal();
    }

    private sealed class ClientChannelBox
    {
        internal ClientChannelBox(string hubKey) => HubKey = hubKey;

        internal string HubKey { get; }

        internal bool Ready;

        internal bool Stopped;

        internal bool Terminal;

        internal bool HubEnded;

        internal int Calls;

        internal int PayloadBytes;

        internal readonly Queue<ChannelNote> Pending = new();

        internal TaskCompletionSource Signal = NewSignal();
    }

    private struct ChannelNote
    {
        internal byte[]? Frame;
        internal int Charge;
        internal int PayloadBytes;
    }
}
