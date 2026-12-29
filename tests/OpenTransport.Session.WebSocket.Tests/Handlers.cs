// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>Answers <c>v1/items/get/{id}</c> and <c>v1/items/remove/{id}</c> with one item and <c>END</c>.</summary>
internal sealed class ItemHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        // Drain the client's END before answering (as generated unary dispatchers do) so two-way END calls end cleanly
        // without racing the WebSocket stop-sending RESET of OT-SES-332 (#223).
        _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (operation.Operation.Key == "v1/items/remove/{id}")
        {
            await operation
                .WriteMessageAsync(ReadOnlyMemory<byte>.Empty, cancellationToken)
                .ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var payload = new System.Buffers.ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteItem(operation.Codec, payload, Frames.ItemId, "desk");
        Expect.That(reason == WireReason.None, reason.ToString());
        await operation
            .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
            .ConfigureAwait(false);
        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Holds the call until cancelled. Used for RESET (OT-SES-920).</summary>
internal sealed class HoldHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _cancelled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _holds;
    private int _ended;

    internal Task Started => _started.Task;

    internal Task Cancelled => _cancelled.Task;

    internal int Holds => Volatile.Read(ref _holds);

    /// <summary>The calls that were held and have ended.</summary>
    internal int Ended => Volatile.Read(ref _ended);

    /// <summary>The peer's reset code the held call saw when it was cancelled.</summary>
    internal StreamResetCode? PeerReset { get; private set; }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key != "v1/items/chat/{id}")
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref _holds);
        _started.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PeerReset = operation.Stream.PeerReset;
            _cancelled.TrySetResult();
            throw;
        }
        finally
        {
            Interlocked.Increment(ref _ended);
        }
    }
}

/// <summary>
/// Writes many modest <c>MESSAGE</c> frames on a long-lived stream. A peer that never reads fills the
/// inbound queue; the receive loop must still run (OT-SES-930, OT-SES-253).
/// </summary>
internal sealed class FloodHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _written = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly int _payloadBytes;
    private readonly int _messages;

    internal FloodHandler(int payloadBytes = 64 * 1024, int messages = 8)
    {
        _payloadBytes = payloadBytes;
        _messages = messages;
    }

    internal Task Started => _started.Task;

    /// <summary>Completes once every frame has been handed to the transport and no write is in flight.</summary>
    internal Task Written => _written.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        var payload = new byte[_payloadBytes];
        try
        {
            for (var i = 0; i < _messages; i++)
            {
                await operation.WriteMessageAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            _written.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The re-judge cancelled the call, or the peer reset the stream.
        }
    }
}

/// <summary>
/// Floods <c>v1/boards/open/{id}</c> so a never-reading peer holds the send lock, and holds
/// <c>v1/items/chat/{id}</c> so inbound frames stay queued (OT-SES-930, OT-SES-950).
/// </summary>
internal sealed class StallHandler : IOperationHandler
{
    private readonly FloodHandler _flood = new(SessionLimits.MessagePayload, messages: 1);
    private readonly HoldHandler _hold = new();

    internal Task FloodStarted => _flood.Started;

    internal Task HoldStarted => _hold.Started;

    internal int Holds => _hold.Holds;

    public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key == "v1/boards/open/{id}")
        {
            return _flood.HandleAsync(operation, cancellationToken);
        }

        if (operation.Operation.Key == "v1/items/chat/{id}")
        {
            return _hold.HandleAsync(operation, cancellationToken);
        }

        return new ItemHandler().HandleAsync(operation, cancellationToken);
    }
}

/// <summary>
/// Writes one <c>MESSAGE</c> on <c>v1/boards/open/{id}</c> each time the test calls <see cref="Next"/>, so the
/// test knows which frame a <see cref="TransportGate"/> holds (OT-SES-253, OT-SES-920).
/// </summary>
internal sealed class PacedHandler : IOperationHandler
{
    internal const int PayloadBytes = 64 * 1024;
    private readonly Channel<bool> _next = Channel.CreateUnbounded<bool>();
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _callCancelled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _returned = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal Task Started => _started.Task;

    /// <summary>Completes when the call token is cancelled, even while a write of the call is in flight.</summary>
    internal Task CallCancelled => _callCancelled.Task;

    internal Task Returned => _returned.Task;

    internal void Next() => _next.Writer.TryWrite(true);

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key != "v1/boards/open/{id}")
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            _callCancelled
        );
        _started.TrySetResult();
        var payload = new byte[PayloadBytes];
        try
        {
            while (true)
            {
                await _next.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                await operation.WriteMessageAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _returned.TrySetResult();
        }
    }
}
