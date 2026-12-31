// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Bidirectional raw-byte (audio-style) soak under drained sibling load, and a stalled sibling that fills the
/// 16 MiB session budget to <c>overloaded</c> (OT-SES-930, OT-SES-950, OT-SES-613).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class AudioSoakContentionTests
{
    /// <summary>
    /// A WebTransport session at rest holds one byte on the control stream waiting for its next frame
    /// (<see cref="HeldFrameChargeTests"/>).
    /// </summary>
    private const int Idle = 1;

    /// <summary>One 20 ms frame of 16 kHz mono PCM16.</summary>
    private const int AudioFrameBytes = 640;

    private const int RoundTrips = 100;

    /// <summary>Six incomplete 4 MiB claims exceed the 16 MiB session cap (same count as OtSes950_SessionBufferCap).</summary>
    private const int StallStreams = 6;

    private const int HeavyPayloadBytes = 64 * 1024;

    /// <summary>Loopback round-trip ceiling; a hang fails the soak, not ordinary jitter.</summary>
    private static readonly TimeSpan FrameLatencyBound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task OtSes930_950_BidirectionalRawBytesSoakUnderDrainedContention()
    {
        var handler = new AudioSoakHandler(HeavyPayloadBytes);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await AtRestAsync(connected.Server).ConfigureAwait(false);
        var baseline = connected.Server.BufferedBytes;
        var peak = baseline;
        var drainedMessages = 0;

        var heavy = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/boards/open/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .Within("heavy open")
            .ConfigureAwait(false);
        await handler.HeavyStarted.Within("heavy started").ConfigureAwait(false);
        using var drainStop = new CancellationTokenSource();
        var drain = DrainMessagesAsync(
            heavy,
            () => RaisePeak(ref peak, connected.Server.BufferedBytes),
            () => Interlocked.Increment(ref drainedMessages),
            drainStop.Token
        );

        var audio = await connected
            .Client.Client.OpenCallAsync(new Open("v1/items/sync", []), CancellationToken.None)
            .AsTask()
            .Within("audio open")
            .ConfigureAwait(false);
        await handler.AudioStarted.Within("audio started").ConfigureAwait(false);
        await WaitUntilAsync(
                () => Volatile.Read(ref drainedMessages) > 0,
                "sibling traffic started"
            )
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
        await WaitUntilAsync(() => connected.Server.BufferedBytes <= baseline, "budget after soak")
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
        await AtRestAsync(connected.Server).ConfigureAwait(false);

        var audio = await connected
            .Client.Client.OpenCallAsync(new Open("v1/items/sync", []), CancellationToken.None)
            .AsTask()
            .Within("audio open")
            .ConfigureAwait(false);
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

        // Incomplete claimed MESSAGE frames on sibling streams: the server holds each partial frame on the session
        // budget (OT-SES-930) until the shared 16 MiB cap closes overloaded (same pattern as OtSes950_SessionBufferCap).
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armedCount = 0;
        connected.Server.Server.OnOpenDeadlineArmed = () =>
        {
            if (Interlocked.Increment(ref armedCount) == StallStreams)
            {
                armed.TrySetResult();
            }
        };
        var stalled = new IDuplexStream[StallStreams];
        for (var i = 0; i < stalled.Length; i++)
        {
            stalled[i] = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .AsTask()
                .Within($"stall open {i}")
                .ConfigureAwait(false);
        }

        await armed.Task.Within("open deadlines armed").ConfigureAwait(false);
        var header = ClaimIncompleteFrame(FrameType.Message, SessionLimits.MessagePayload);
        var chunk = new byte[3 * 1024 * 1024];
        try
        {
            foreach (var stream in stalled)
            {
                await stream
                    .WriteAsync(header, CancellationToken.None)
                    .AsTask()
                    .Within("stall header")
                    .ConfigureAwait(false);
                await stream
                    .WriteAsync(chunk, CancellationToken.None)
                    .AsTask()
                    .Within("stall payload")
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The session close cancelled the write that passed the 16 MiB cap.
        }
        catch (WebTransportException)
        {
            // The session close aborted the write that passed the 16 MiB cap.
        }

        await WaitForCloseAsync(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
        await WaitForCloseAsync(connected.Client.Transport, SessionCloseCode.Overloaded, "client")
            .ConfigureAwait(false);
        var closed = await connected
            .Server.Session.Closed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            closed.ErrorCode == (uint)SessionCloseCode.Overloaded
                && closed.Reason == SessionCloseCode.Overloaded.ToReason(),
            $"{closed.ErrorCode} \"{closed.Reason}\""
        );
        Expect.That(
            connected.Client.Client.CloseCode == SessionCloseCode.Overloaded,
            $"client {connected.Client.Client.CloseCode?.ToReason() ?? "null"}"
        );

        await connected.DisposeAsync().ConfigureAwait(false);
        await WaitUntilAsync(() => loop.TrackedSessions == 0, "tracked sessions released")
            .ConfigureAwait(false);
    }

    private static Task AtRestAsync(WebTransportServerSession server) =>
        WaitUntilAsync(() => server.BufferedBytes == Idle, "budget at rest");

    private static byte[] ClaimIncompleteFrame(FrameType type, int length)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var head = buffer.GetSpan(1);
        head[0] = (byte)type;
        buffer.Advance(1);
        SessionVarint.Write(buffer, (ulong)length);
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task WaitForCloseAsync(
        IDuplexSession transport,
        SessionCloseCode code,
        string who
    )
    {
        await transport.WhenClosed.Within($"{who} close").ConfigureAwait(false);
        Expect.That(
            transport.CloseCode == code,
            $"{who} close {transport.CloseCode?.ToReason() ?? "null"}"
        );
    }

    private static async Task WaitUntilAsync(Func<bool> done, string what)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        while (!done())
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException($"{what} did not happen within {TestBounds.Seconds} s.");
            }

            await Task.Yield();
        }
    }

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
            catch (WebTransportException)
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
/// Echoes raw <c>MESSAGE</c> payloads on <c>v1/items/sync</c> and keeps flooding a drained
/// <c>v1/boards/open/{id}</c> sibling until cancelled.
/// </summary>
internal sealed class AudioSoakHandler : IOperationHandler
{
    private readonly RawByteEchoHandler _audio = new("v1/items/sync");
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

        if (operation.Operation.Key == "v1/items/sync")
        {
            return _audio.HandleAsync(operation, cancellationToken);
        }

        return new ItemHandler().HandleAsync(operation, cancellationToken);
    }
}

/// <summary>Echoes <c>v1/items/sync</c>; sibling overload uses incomplete frames on raw streams, not this handler.</summary>
internal sealed class AudioStallHandler : IOperationHandler
{
    private readonly RawByteEchoHandler _audio = new("v1/items/sync");

    internal Task AudioStarted => _audio.Started;

    public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key == "v1/items/sync")
        {
            return _audio.HandleAsync(operation, cancellationToken);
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
