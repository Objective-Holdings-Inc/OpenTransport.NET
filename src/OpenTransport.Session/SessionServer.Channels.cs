using System;
using System.Buffers;
using System.Collections.Generic;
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
            Charge = frame.Length,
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
            }

            PulseChannel(box);
        }

        return new ValueTask<ClientPushResult>(ClientPushResult.Queued);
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
            if (!_channels.TryGetValue(hubKey, out var found) || found.Channel is not { } box)
            {
                return;
            }

            if (box.Stopped || box.Terminal)
            {
                return;
            }

            box.HubEnded = true;
            PulseChannel(box);
        }
    }

    private async Task DriveClientChannelAsync(
        IDuplexStream stream,
        OperationDescriptor descriptor,
        Action<LiveStream> register,
        CancellationToken cancellationToken
    )
    {
        var hubKey = descriptor.HubKey;
        if (string.IsNullOrEmpty(hubKey))
        {
            await WriteStreamProblemAsync(stream, ProblemCodes.InvalidData, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var box = new ClientChannelBox(hubKey);
        var occupied = false;
        LiveStream? opened = null;
        lock (_gate)
        {
            if (_channels.ContainsKey(hubKey))
            {
                occupied = true;
            }
            else
            {
                opened = CreateLive(descriptor, stream);
                opened.Channel = box;
                register(opened);
                _live.Add(opened);
                _channels.Add(hubKey, opened);
            }
        }

        if (occupied)
        {
            await WriteStreamProblemAsync(stream, ProblemCodes.ClientAlreadyOpen, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (opened is null)
        {
            throw new InvalidOperationException("The client channel was not registered.");
        }

        // The call token is what a refresh re-judge cancels (OT-SES-253). The session token stays up.
        using var callStop = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            opened.CallCts.Token
        );
        var end = await ReadUntilClientEndAsync(stream, callStop.Token).ConfigureAwait(false);
        if (!end)
        {
            return;
        }

        lock (_gate)
        {
            box.Ready = true;
            PulseChannel(box);
        }

        ChannelReady?.TrySetResult();

        using var tailStop = CancellationTokenSource.CreateLinkedTokenSource(callStop.Token);
        var tail = ReadChannelTailAsync(opened, tailStop.Token);
        try
        {
            await WriteChannelAsync(opened, callStop.Token).ConfigureAwait(false);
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
        IDuplexStream stream,
        CancellationToken cancellationToken
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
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
                await stream
                    .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
                    .ConfigureAwait(false);
                return false;
            }

            if (frame.Type == FrameType.End)
            {
                return true;
            }

            // OT-SES-320: a client channel carries no request.
            await stream
                .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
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

                await live
                    .Inner.ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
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
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                    .Gated.WriteTerminalAsync(problem, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (hubEnded)
            {
                await live
                    .Gated.WriteTerminalAsync(
                        FrameBytes.Encode(SessionFrame.End),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            var frame =
                note.Frame ?? throw new InvalidOperationException("A queued call has no frame.");
            try
            {
                await live
                    .Gated.WriteChargedAsync(frame, note.Charge, cancellationToken)
                    .ConfigureAwait(false);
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
