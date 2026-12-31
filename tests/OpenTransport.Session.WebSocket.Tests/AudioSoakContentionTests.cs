// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// Bidirectional raw-byte (audio-style) soak under drained sibling load, and a stalled sibling that fills the
/// 16 MiB session budget to <c>overloaded</c> (OT-SES-930, OT-SES-950, OT-SES-613).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AudioSoakContentionTests
{
    /// <summary>One 20 ms frame of 16 kHz mono PCM16.</summary>
    private const int AudioFrameBytes = 640;

    private const int RoundTrips = 100;

    private const int StallChats = 5;

    private const int HeavyPayloadBytes = 64 * 1024;

    /// <summary>Loopback round-trip ceiling; a hang fails the soak, not ordinary jitter.</summary>
    private static readonly TimeSpan FrameLatencyBound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task OtSes930_950_BidirectionalRawBytesSoakUnderDrainedContention()
    {
        var handler = new AudioSoakHandler(HeavyPayloadBytes);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await BudgetTests.WaitAtRest(connected.Server).ConfigureAwait(false);
        var baseline = connected.Server.BufferedBytes;
        var peak = baseline;
        var drainedMessages = 0;

        var heavy = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .AsTask()
            .Within("heavy open")
            .ConfigureAwait(false);
        await heavy
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .AsTask()
            .Within("heavy OPEN")
            .ConfigureAwait(false);
        await handler.HeavyStarted.Within("heavy started").ConfigureAwait(false);
        using var drainStop = new CancellationTokenSource();
        var drain = DrainMessagesAsync(
            heavy,
            () => RaisePeak(ref peak, connected.Server.BufferedBytes),
            () => Interlocked.Increment(ref drainedMessages),
            drainStop.Token
        );

        var audio = await OpenChatAsync(connected).ConfigureAwait(false);
        await handler.AudioStarted.Within("audio started").ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => Volatile.Read(ref drainedMessages) > 0, "sibling traffic started")
            .ConfigureAwait(false);
        var drainedAtAudioStart = Volatile.Read(ref drainedMessages);

        var payload = new byte[AudioFrameBytes];
        var maxLatency = TimeSpan.Zero;
        for (var i = 0; i < RoundTrips; i++)
        {
            payload[0] = (byte)i;
            payload[^1] = (byte)(i ^ 0xff);
            var started = Stopwatch.GetTimestamp();
            await audio
                .WriteAsync(
                    FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                    CancellationToken.None
                )
                .AsTask()
                .Within($"audio write {i}")
                .ConfigureAwait(false);
            var echo = Frames.Read(
                await audio
                    .ReadAsync(CancellationToken.None)
                    .AsTask()
                    .Within($"audio echo {i}")
                    .ConfigureAwait(false)
            );
            var latency = Stopwatch.GetElapsedTime(started);
            Expect.That(echo.Type == FrameType.Message, $"audio {i} got {echo.Type}");
            Expect.That(echo.Payload.Span.SequenceEqual(payload), $"audio {i} payload");
            Expect.That(
                latency <= FrameLatencyBound,
                $"audio {i} took {latency.TotalMilliseconds:0} ms"
            );
            if (latency > maxLatency)
            {
                maxLatency = latency;
            }

            RaisePeak(ref peak, connected.Server.BufferedBytes);
        }

        var drainedAtAudioEnd = Volatile.Read(ref drainedMessages);
        Expect.That(
            drainedAtAudioEnd > drainedAtAudioStart,
            $"sibling drained {drainedAtAudioEnd} frames across the soak (started at {drainedAtAudioStart})"
        );
        Expect.That(
            peak < SessionLimits.SessionBufferedBytes,
            $"peak budget {peak} reached the session cap"
        );
        Expect.That(
            maxLatency <= FrameLatencyBound,
            $"max audio latency {maxLatency.TotalMilliseconds:0} ms"
        );
        Expect.That(connected.Client.Client.CloseCode is null, "client closed during soak");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed during soak");

        await audio
            .WriteAsync(Frames.End(), CancellationToken.None)
            .AsTask()
            .Within("audio END")
            .ConfigureAwait(false);
        var end = Frames.Read(
            await audio
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .Within("audio END answer")
                .ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"audio end got {end.Type}");
        await drainStop.CancelAsync().ConfigureAwait(false);
        await heavy
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .Within("heavy reset")
            .ConfigureAwait(false);
        await drain.Within("heavy drain").ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => connected.Server.BufferedBytes <= baseline, "budget after soak")
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.BufferedBytes <= baseline,
            $"budget {connected.Server.BufferedBytes} after soak (baseline {baseline}, peak {peak})"
        );
    }

    [Test]
    public async Task OtSes930_950_StalledSiblingFillsTheSessionCapToOverloaded()
    {
        var handler = new AudioStallHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await BudgetTests.WaitAtRest(connected.Server).ConfigureAwait(false);

        var audio = await OpenChatAsync(connected).ConfigureAwait(false);
        await handler.AudioStarted.Within("audio started").ConfigureAwait(false);
        var probe = new byte[AudioFrameBytes];
        probe[0] = 7;
        await audio
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, probe)),
                CancellationToken.None
            )
            .AsTask()
            .Within("audio probe write")
            .ConfigureAwait(false);
        var echoed = Frames.Read(
            await audio
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .Within("audio probe echo")
                .ConfigureAwait(false)
        );
        Expect.That(
            echoed.Type == FrameType.Message && echoed.Payload.Span.SequenceEqual(probe),
            "audio probe"
        );

        // Fill the 16 MiB cap with held chats only. An unread board flood can block the write lock and force
        // CloseSendTimeout to AbortWire without a close frame, so the client never sees "overloaded".
        var chats = new IDuplexStream[StallChats];
        for (var i = 0; i < chats.Length; i++)
        {
            chats[i] = await OpenChatAsync(connected).ConfigureAwait(false);
        }

        await BudgetTests
            .WaitUntil(() => handler.Holds >= chats.Length, "hold handlers")
            .ConfigureAwait(false);
        var payload = new byte[SessionLimits.MessagePayload];
        var writes = Task.Run(async () =>
        {
            try
            {
                foreach (var chat in chats)
                {
                    await chat.WriteAsync(
                            FrameBytes.Encode(new SessionFrame(FrameType.Message, payload)),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The session close cancelled the write that passed the 16 MiB cap.
            }
        });

        // No unread server flood holds _write, so CloseOutputAsync can send the close frame without the
        // CloseSendTimeout abort. Do not advance the session clock until after the client has read that frame:
        // advancing early races AbortWire() against the close and leaves CloseStatusDescription null.
        await BudgetTests
            .WaitUntil(
                () => connected.Server.Transport.CloseCode == SessionCloseCode.Overloaded,
                "the server claimed overloaded"
            )
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
        await connected.Client.Transport.WhenClosed.Within("client closed").ConfigureAwait(false);
        Expect.That(
            connected.Client.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client {connected.Client.Client.CloseCode?.ToReason() ?? "null"}"
        );
        Expect.That(
            connected.Client.Socket.CloseStatusDescription
                == SessionCloseCode.Overloaded.ToReason(),
            $"client reason \"{connected.Client.Socket.CloseStatusDescription}\""
        );

        // Client writes may still be blocked on the wire; AcknowledgeCloseAsync's CloseSendTimeout (on loop.Time)
        // releases them and lets dispose finish.
        await BudgetTests
            .WaitUntil(
                () =>
                {
                    if (writes.IsCompleted)
                    {
                        return true;
                    }

                    loop.Time.AdvanceIfTimerDueWithin(WebSocketDuplex.CloseSendTimeout);
                    return writes.IsCompleted;
                },
                "writes"
            )
            .ConfigureAwait(false);
        await writes.Bound().ConfigureAwait(false);

        var dispose = connected.DisposeAsync().AsTask();
        await BudgetTests
            .WaitUntil(
                () =>
                {
                    if (dispose.IsCompleted)
                    {
                        return true;
                    }

                    loop.Time.AdvanceIfTimerDueWithin(WebSocketDuplex.CloseSendTimeout);
                    return dispose.IsCompleted;
                },
                "connected dispose"
            )
            .ConfigureAwait(false);
        await dispose.Bound().ConfigureAwait(false);
        Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
    }

    private static Task<IDuplexStream> OpenChatAsync(Connected connected) =>
        connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/chat/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .Within("chat open");

    private static void RaisePeak(ref int peak, int value)
    {
        var observed = Volatile.Read(ref peak);
        while (value > observed)
        {
            var prior = Interlocked.CompareExchange(ref peak, value, observed);
            if (prior == observed)
            {
                return;
            }

            observed = prior;
        }
    }

    private static async Task DrainMessagesAsync(
        IDuplexStream stream,
        Action onProgress,
        Action onMessage,
        CancellationToken cancellationToken
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            onProgress();
            ReadOnlyMemory<byte> raw;
            try
            {
                raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (raw.Length == 0)
            {
                return;
            }

            var frame = Frames.Read(raw);
            if (frame.Type == FrameType.Message)
            {
                onMessage();
            }

            onProgress();
        }
    }
}

/// <summary>
/// Echoes raw <c>MESSAGE</c> payloads on <c>v1/items/chat/{id}</c> and keeps flooding a drained
/// <c>v1/boards/open/{id}</c> sibling until cancelled.
/// </summary>
internal sealed class AudioSoakHandler : IOperationHandler
{
    private readonly RawByteEchoHandler _audio = new("v1/items/chat/{id}");
    private readonly ContinuousFloodHandler _heavy;

    internal AudioSoakHandler(int payloadBytes) =>
        _heavy = new ContinuousFloodHandler(payloadBytes);

    internal Task AudioStarted => _audio.Started;

    internal Task HeavyStarted => _heavy.Started;

    public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key == "v1/boards/open/{id}")
        {
            return _heavy.HandleAsync(operation, cancellationToken);
        }

        if (operation.Operation.Key == "v1/items/chat/{id}")
        {
            return _audio.HandleAsync(operation, cancellationToken);
        }

        return new ItemHandler().HandleAsync(operation, cancellationToken);
    }
}

/// <summary>
/// Echoes the first <c>v1/items/chat/{id}</c> and holds later chats so inbound frames stay queued against the
/// shared session budget.
/// </summary>
internal sealed class AudioStallHandler : IOperationHandler
{
    private readonly RawByteEchoHandler _audio = new("v1/items/chat/{id}");
    private readonly HoldHandler _hold = new();
    private int _chats;

    internal Task AudioStarted => _audio.Started;

    internal int Holds => _hold.Holds;

    public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key == "v1/items/chat/{id}")
        {
            if (Interlocked.Increment(ref _chats) == 1)
            {
                return _audio.HandleAsync(operation, cancellationToken);
            }

            return _hold.HandleAsync(operation, cancellationToken);
        }

        return new ItemHandler().HandleAsync(operation, cancellationToken);
    }
}

/// <summary>Echoes each inbound raw <c>MESSAGE</c> payload until <c>END</c> or cancel.</summary>
internal sealed class RawByteEchoHandler : IOperationHandler
{
    private readonly string _key;
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal RawByteEchoHandler(string key) => _key = key;

    internal Task Started => _started.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key != _key)
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        _started.TrySetResult();
        while (true)
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.Length == 0)
            {
                return;
            }

            var reason = FrameCodec.TryRead(
                raw.Span,
                operation.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            );
            Expect.That(
                reason == FrameReason.None && frame is not null && consumed == raw.Length,
                $"echo read {reason}"
            );
            if (frame!.Type == FrameType.End)
            {
                await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            Expect.That(frame.Type == FrameType.Message, $"echo got {frame.Type}");
            await operation
                .WriteMessageAsync(frame.Payload, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>Writes modest <c>MESSAGE</c> frames until cancelled so sibling load lasts the whole soak.</summary>
internal sealed class ContinuousFloodHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly int _payloadBytes;

    internal ContinuousFloodHandler(int payloadBytes) => _payloadBytes = payloadBytes;

    internal Task Started => _started.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        var payload = new byte[_payloadBytes];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await operation.WriteMessageAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The peer reset the stream, or the session closed.
        }
    }
}
