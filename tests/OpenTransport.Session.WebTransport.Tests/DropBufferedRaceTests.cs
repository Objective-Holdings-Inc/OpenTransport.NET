// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// <c>ResetAsync</c> must release the stream's held budget promptly while a concurrent <c>ReadAsync</c> owns the
/// receive buffer: it must never return a truncated frame (<c>frame UnderRead</c>) and must never let
/// <c>Compact</c> observe a negative remaining length.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class DropBufferedRaceTests
{
    private const int Idle = 1;

    /// <summary>Larger than one QUIC read chunk so receive buffering and <c>Compact</c> stay busy.</summary>
    private const int PayloadBytes = 64 * 1024;

    /// <summary>Repeated ReadAsync/ResetAsync rounds on one session to catch cumulative budget leaks.</summary>
    private const int RaceRounds = 40;

    /// <summary>Whole frames read before reset so <c>_offset</c> has moved and <c>Compact</c> is in play.</summary>
    private const int FramesBeforeReset = 3;

    /// <summary>
    /// One session, many open/reset rounds: racing <c>ReadAsync</c> with <c>ResetAsync</c> never returns a truncated
    /// frame, and the session budget is back at rest after every round and at the end (no cumulative charge leak).
    /// </summary>
    [Test]
    public async Task ResetAsyncRacingReadAsyncNeverReturnsATruncatedFrameAndReleasesBudget()
    {
        var handler = new ContinuousFloodHandler(PayloadBytes);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var client = (WebTransportDuplex)connected.Client.Transport;
        var server = (WebTransportDuplex)connected.Server.Transport;
        await AtRestAsync(client).ConfigureAwait(false);
        await AtRestAsync(server).ConfigureAwait(false);

        for (var round = 0; round < RaceRounds; round++)
        {
            await RaceOnceAsync(connected, client, handler, round).ConfigureAwait(false);
            await LoopbackTests
                .WaitForSlotsAsync(connected.Server.Server, 0)
                .Bound()
                .ConfigureAwait(false);
            await AtRestAsync(client).ConfigureAwait(false);
            await AtRestAsync(server).ConfigureAwait(false);
        }

        Expect.That(
            client.BufferedBytes == Idle,
            $"client budget {client.BufferedBytes} after {RaceRounds} rounds (wanted {Idle})"
        );
        Expect.That(
            server.BufferedBytes == Idle,
            $"server budget {server.BufferedBytes} after {RaceRounds} rounds (wanted {Idle})"
        );
    }

    /// <summary>
    /// Pauses <c>ReadAsync</c> on the handler's first byte (<see cref="WebTransportDuplex.StreamBytesBuffered"/>,
    /// before the 63-byte rest charge) so <c>ResetAsync</c> runs while the reader is still in flight: budget drops
    /// promptly before the reader exits, and <c>TryCommitCharge(Rest)</c> refuses with no 63-byte leak.
    /// </summary>
    [Test]
    public async Task ResetAsyncDuringStartedFrameReadReleasesBudgetWithoutTruncatedFrame()
    {
        var handler = new ReadingResetHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var server = (WebTransportDuplex)connected.Server.Transport;
        await AtRestAsync(server).ConfigureAwait(false);

        using var releaseGate = new ManualResetEventSlim(false);
        using var paused = new ManualResetEventSlim(false);
        var pauseArmed = 0;
        server.StreamBytesBuffered = buffered =>
        {
            // SessionServer reads OPEN first (Stream not set yet). The handler's first Quic read is the MESSAGE
            // startsFrame byte: StreamBytesBuffered runs before TryCommitCharge(Rest). Compact leaves _offset at
            // the OPEN size when under CompactAt, so _count is not 1 — arm on the first callback after Stream.
            if (
                buffered <= 0
                || !handler.Stream.Task.IsCompleted
                || Interlocked.Exchange(ref pauseArmed, 1) != 0
            )
            {
                return;
            }

            paused.Set();
            if (!releaseGate.Wait(TestBounds.Limit))
            {
                throw new TimeoutException(
                    $"StreamBytesBuffered release gate did not open within {TestBounds.Seconds} s."
                );
            }
        };

        try
        {
            var whole = FrameBytes.Encode(
                new SessionFrame(FrameType.Message, new byte[PayloadBytes])
            );
            // OPEN plus a partial MESSAGE: the handler's ReadAsync owns the buffer and hits StreamBytesBuffered.
            await using var raw = await OpenRawAsync(
                    connected,
                    [.. Frames.Board(), .. whole.AsSpan(0, 20 * 1024).ToArray()]
                )
                .ConfigureAwait(false);
            var serverStream = await handler
                .Stream.Task.Within("server stream")
                .ConfigureAwait(false);

            if (!await Task.Run(() => paused.Wait(TestBounds.Limit)).ConfigureAwait(false))
            {
                throw new TimeoutException(
                    $"ReadAsync did not pause on the startsFrame byte within {TestBounds.Seconds} s."
                );
            }

            Expect.That(
                !handler.Outcome.Task.IsCompleted,
                "reader must still be paused inside StreamBytesBuffered"
            );
            var heldBeforeReset = server.BufferedBytes;
            Expect.That(
                heldBeforeReset > Idle,
                $"expected held budget before reset, held {heldBeforeReset}"
            );

            await serverStream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .AsTask()
                .Within("server reset")
                .ConfigureAwait(false);

            Expect.That(
                !handler.Outcome.Task.IsCompleted,
                "reader must still be in flight after ResetAsync (prompt-budget window)"
            );
            Expect.That(
                server.BufferedBytes <= Idle,
                $"budget still held after ResetAsync before reader exit: {server.BufferedBytes} (was {heldBeforeReset})"
            );
        }
        finally
        {
            releaseGate.Set();
        }

        var outcome = await handler
            .Outcome.Task.Within("server reader outcome")
            .ConfigureAwait(false);
        Expect.That(outcome is null, outcome?.ToString() ?? "server reader fault");
        Expect.That(
            server.BufferedBytes <= Idle,
            $"budget {server.BufferedBytes} after reader joined"
        );
    }

    private static async Task RaceOnceAsync(
        Connected connected,
        WebTransportDuplex client,
        ContinuousFloodHandler handler,
        int round
    )
    {
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/boards/open/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .AsTask()
            .Within($"round {round} open")
            .ConfigureAwait(false);

        // ContinuousFloodHandler.Started completes on the first call; later rounds reuse the same handler instance
        // so wait only for the first arming of traffic via frames read.
        if (round == 0)
        {
            await handler.Started.Within($"round {round} heavy started").ConfigureAwait(false);
        }

        var frames = 0;
        var readFault = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var readTask = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    ReadOnlyMemory<byte> raw;
                    try
                    {
                        raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (WebTransportException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        readFault.TrySetResult(ex);
                        throw;
                    }

                    if (raw.Length == 0)
                    {
                        return;
                    }

                    var reason = FrameCodec.TryRead(
                        raw.Span,
                        SessionTransportKind.WebTransport,
                        SessionLimits.MessagePayload,
                        out var frame,
                        out var consumed
                    );
                    if (reason != FrameReason.None || frame is null || consumed != raw.Length)
                    {
                        var fault = new InvalidOperationException(
                            $"round {round}: ReadAsync returned a truncated frame ({reason}, length {raw.Length})"
                        );
                        readFault.TrySetResult(fault);
                        throw fault;
                    }

                    Interlocked.Increment(ref frames);
                }
            }
            catch (Exception ex)
            {
                readFault.TrySetResult(ex);
                throw;
            }
            finally
            {
                readFault.TrySetResult(null);
            }
        });

        var reset = false;
        try
        {
            await WaitUntilAsync(
                    () => Volatile.Read(ref frames) >= FramesBeforeReset,
                    $"round {round}: {FramesBeforeReset} frames before reset"
                )
                .ConfigureAwait(false);

            await stream
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .AsTask()
                .Within($"round {round} reset")
                .ConfigureAwait(false);
            reset = true;

            // Prompt release on the client stream budget before joining the reader.
            await WaitUntilAsync(
                    () => client.BufferedBytes <= Idle,
                    $"round {round}: budget after reset (held {client.BufferedBytes})"
                )
                .ConfigureAwait(false);
        }
        catch
        {
            // If WaitUntilAsync failed before ResetAsync, unblock readTask so the original failure is not masked.
            if (!reset)
            {
                try
                {
                    await stream
                        .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                        .AsTask()
                        .ConfigureAwait(false);
                }
                catch (WebTransportException)
                {
                    // Best-effort unblock of readTask after a setup failure.
                }
                catch (ObjectDisposedException)
                {
                    // The stream was already gone.
                }
                catch (OperationCanceledException)
                {
                    // The reset raced a closed stream.
                }
            }

            var joinTask = readTask.Within($"round {round} reader");
            await joinTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (joinTask.Exception is { } readerFault)
            {
                readFault.TrySetResult(readerFault.GetBaseException());
            }

            throw;
        }

        try
        {
            await readTask.Within($"round {round} reader").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            readFault.TrySetResult(ex);
            throw;
        }

        var fault = await readFault.Task.ConfigureAwait(false);
        Expect.That(fault is null, fault?.ToString() ?? "reader fault");
        Expect.That(
            client.BufferedBytes <= Idle,
            $"round {round}: budget {client.BufferedBytes} after reader joined"
        );
    }

    private static async Task<WebTransportStream> OpenRawAsync(Connected connected, byte[] bytes)
    {
        var raw = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await raw.WriteAsync(bytes, CancellationToken.None).Bound().ConfigureAwait(false);
        return raw;
    }

    private static Task AtRestAsync(WebTransportDuplex duplex) =>
        WaitUntilAsync(() => duplex.BufferedBytes == Idle, "session at rest");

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

    /// <summary>
    /// Exposes the server call stream, reads until empty or a stream fault, and records truncated-frame or compact faults.
    /// </summary>
    private sealed class ReadingResetHandler : IOperationHandler
    {
        internal TaskCompletionSource<IDuplexStream> Stream { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<Exception?> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (operation.Operation.Key != "v1/boards/open/{id}")
            {
                await new ItemHandler()
                    .HandleAsync(operation, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            Stream.TrySetResult(operation.Stream);
            try
            {
                while (true)
                {
                    ReadOnlyMemory<byte> raw;
                    try
                    {
                        raw = await operation
                            .Stream.ReadAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Outcome.TrySetResult(null);
                        return;
                    }
                    catch (WebTransportException)
                    {
                        Outcome.TrySetResult(null);
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        Outcome.TrySetResult(null);
                        return;
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        Outcome.TrySetResult(ex);
                        return;
                    }

                    if (raw.Length == 0)
                    {
                        Outcome.TrySetResult(null);
                        return;
                    }

                    var reason = FrameCodec.TryRead(
                        raw.Span,
                        SessionTransportKind.WebTransport,
                        SessionLimits.MessagePayload,
                        out var frame,
                        out var consumed
                    );
                    if (reason != FrameReason.None || frame is null || consumed != raw.Length)
                    {
                        Outcome.TrySetResult(
                            new InvalidOperationException(
                                $"ReadAsync returned a truncated frame ({reason}, length {raw.Length})"
                            )
                        );
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Outcome.TrySetResult(ex);
                throw;
            }
        }
    }
}
