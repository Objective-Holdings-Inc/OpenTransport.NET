// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A RESET ends its own stream only (OT-SES-253, OT-SES-501, OT-SES-920): the answer to a peer RESET of
/// stream A waits for the frame of stream B on the wire and never cuts it (OpenTransport.NET-archive#142). A
/// <see cref="TransportGate"/> holds B's frame in the Kestrel transport while the peer resets A.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class CrossStreamResetTests
{
    [Test]
    public async Task OtSes920_APeerResetOfOneStreamDoesNotCutAnotherStreamsFrameOnTheWire()
    {
        var handler = new TwoStreamHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var b = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await b.WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.FirstStarted.Bound().ConfigureAwait(false);
            var a = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await a.WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.SecondStarted.Bound().ConfigureAwait(false);

            // B's frame is on the transport; the peer resets A.
            gate.Arm();
            handler.Next();
            await gate.Holding.Bound().ConfigureAwait(false);
            await a.ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await Task.WhenAny(handler.SecondCancelled, connected.Server.Transport.WhenClosed)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode} at the reset of the other stream"
            );
            gate.Release();

            var message = Frames.Read(
                await b.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(message.Type == FrameType.Message, $"got {message.Type}");
            Expect.That(
                message.Payload.Length == PacedHandler.PayloadBytes,
                $"payload {message.Payload.Length}"
            );
            await BudgetTests
                .WaitUntil(
                    () => a.PeerReset is not null || connected.Client.Client.CloseCode is not null,
                    "reset answer or close"
                )
                .ConfigureAwait(false);
            Expect.That(a.PeerReset == StreamResetCode.Cancel, $"answer {a.PeerReset}");
            Expect.That(
                connected.Client.Client.CloseCode is null,
                $"client closed {connected.Client.Client.CloseCode}"
            );
            Expect.That(
                connected.Server.Server.CloseCode is null,
                $"server closed {connected.Server.Server.CloseCode}"
            );
            await LoopbackTests.RoundTripAsync(connected.Client).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The first board call writes a 64 KiB frame on each <see cref="Next"/>; the second waits for its cancel.
    /// </summary>
    private sealed class TwoStreamHandler : IOperationHandler
    {
        private readonly Channel<bool> _next = Channel.CreateUnbounded<bool>();
        private readonly TaskCompletionSource _firstStarted = NewSignal();
        private readonly TaskCompletionSource _secondStarted = NewSignal();
        private readonly TaskCompletionSource _secondCancelled = NewSignal();
        private int _calls;

        internal Task FirstStarted => _firstStarted.Task;

        internal Task SecondStarted => _secondStarted.Task;

        internal Task SecondCancelled => _secondCancelled.Task;

        internal void Next() => _next.Writer.TryWrite(true);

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

            if (Interlocked.Increment(ref _calls) == 2)
            {
                using var registration = cancellationToken.Register(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    _secondCancelled
                );
                _secondStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return;
            }

            _firstStarted.TrySetResult();
            var payload = new byte[PacedHandler.PayloadBytes];
            while (true)
            {
                await _next.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                await operation.WriteMessageAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
