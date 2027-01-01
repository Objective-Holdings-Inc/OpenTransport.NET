// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>Answers <c>v1/items/get/{id}</c> with one item and <c>END</c>.</summary>
internal sealed class ItemHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        var payload = new System.Buffers.ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteItem(operation.Codec, payload, Frames.ItemId, "desk");
        Expect.That(reason == WireReason.None, reason.ToString());
        await operation
            .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
            .ConfigureAwait(false);
        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Hands the test what the first read after <c>OPEN</c> returns, then what the second returns.</summary>
internal sealed class ReadTwiceHandler : IOperationHandler
{
    internal TaskCompletionSource<byte[]> First { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<byte[]> Second { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What the stream reports as the peer's reset once the second read returned.</summary>
    internal TaskCompletionSource<StreamResetCode?> ResetSeen { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        First.TrySetResult(
            (await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray()
        );
        Second.TrySetResult(
            (await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray()
        );
        ResetSeen.TrySetResult(operation.Stream.PeerReset);
    }
}

/// <summary>Reads one frame after <c>OPEN</c> and then returns. The read is what a stalled frame blocks on.</summary>
internal sealed class ReadOnceHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal Task Started => _started.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Writes large <c>MESSAGE</c>s on a long-lived stream until cancelled, to a peer that does not read.
/// <see cref="Full"/> completes once the stream takes no more: a write of 8 MiB was accepted, which is far more
/// than the peer's stream window of 64 KiB, and the write after it, <see cref="Blocked"/>, is pending. An abort of
/// that write ends the call.
/// </summary>
internal sealed class UnreadFloodHandler : IOperationHandler
{
    private readonly TaskCompletionSource _full = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal Task Full => _full.Task;

    /// <summary>The write that found the stream full. Set before <see cref="Full"/> completes.</summary>
    internal Task? Blocked { get; private set; }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        var message = FrameBytes.Encode(
            new SessionFrame(FrameType.Message, new byte[8 * 1024 * 1024])
        );
        try
        {
            // The transport takes one write of this size into its send buffer and finishes it at once, whatever the
            // peer reads. What it then holds cannot drain past the peer's window, so the next write stays pending.
            await operation.Stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var write = operation.Stream.WriteAsync(message, cancellationToken).AsTask();
                if (!write.IsCompleted && Blocked is null)
                {
                    Blocked = write;
                    _full.TrySetResult();
                }

                await write.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The re-judge cancelled the call while the write was blocked.
        }
        catch (IOException)
        {
            // The reset aborted the write, or the peer closed the session.
        }
    }
}

/// <summary>
/// Writes one large <c>MESSAGE</c> on a long-lived stream and then waits. The write blocks when the peer
/// stops reading, because the stream window is smaller than the frame. The wait ends when the call is
/// cancelled or the peer closes the session.
/// </summary>
internal sealed class StallHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal Task Started => _started.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        var frame = FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[256 * 1024]));
        try
        {
            await operation.Stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The peer closed the session while the write was blocked on the stream window.
        }
    }
}

/// <summary>
/// Reads a number of frames (or the client direction to its end), signals <see cref="Entered"/>, waits on a gate the
/// test holds, then answers with <c>END</c> or, with <c>writeUntilRefused</c>, writes <c>MESSAGE</c> frames until a
/// write is refused. Each call ends exactly one of <see cref="Completed"/>, <see cref="Cancelled"/> and
/// <see cref="Failed"/>.
/// </summary>
internal sealed class GateHandler : IOperationHandler
{
    /// <summary>Reads the client direction to its end.</summary>
    internal const int ToEnd = -1;

    private readonly int _readFrames;
    private readonly bool _writeUntilRefused;
    private int _calls;

    internal GateHandler(int readFrames = 0, bool writeUntilRefused = false)
    {
        _readFrames = readFrames;
        _writeUntilRefused = writeUntilRefused;
    }

    /// <summary>The handler runs: the server has read <c>OPEN</c>.</summary>
    internal TaskCompletionSource Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource Entered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource Gate { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource Completed { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource Cancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Any other end: an exception the call token did not cause.</summary>
    internal TaskCompletionSource<Exception> Failed { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Ended => Task.WhenAny(Completed.Task, Cancelled.Task, Failed.Task);

    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>The stream's peer reset when the call was cancelled.</summary>
    internal StreamResetCode? ResetSeen { get; private set; }

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Started.TrySetResult();
        try
        {
            for (var read = 0; _readFrames == ToEnd || read < _readFrames; read++)
            {
                var frame = await operation
                    .Stream.ReadAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (frame.IsEmpty)
                {
                    break;
                }
            }

            Entered.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_writeUntilRefused)
            {
                while (true)
                {
                    await operation
                        .WriteMessageAsync(new byte[64], cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            Completed.TrySetResult();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested
                || operation.Stream.PeerReset is not null
            )
        {
            // Peer abort may mark Stopping and queue CancelCall on the pool before CallCts cancels
            // (OT-SES-253/410); a write OCE in that window still ends as owner cancel, not a handler fault.
            ResetSeen = operation.Stream.PeerReset;
            Cancelled.TrySetResult();
            throw;
        }
        catch (Exception ex)
        {
            Failed.TrySetResult(ex);
            throw;
        }
    }
}

/// <summary>
/// One gated call per <c>OPEN</c>, handed to the test through <see cref="Calls"/>, so one session can race many
/// resets against many returns. Each call ends once, as answered, cancelled or failed.
/// </summary>
internal sealed class RaceHandler : IOperationHandler
{
    private readonly Channel<RaceCall> _calls = Channel.CreateUnbounded<RaceCall>();
    private int _invocations;

    internal ChannelReader<RaceCall> Calls => _calls.Reader;

    /// <summary>How many times the session ran the handler: once per call, never twice for one stream.</summary>
    internal int Invocations => Volatile.Read(ref _invocations);

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _invocations);
        var call = new RaceCall();
        _calls.Writer.TryWrite(call);
        try
        {
            await call.Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            call.End(RaceEnd.Completed, null);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested
                || operation.Stream.PeerReset is not null
            )
        {
            call.End(RaceEnd.Cancelled, null);
            throw;
        }
        catch (Exception ex)
        {
            call.End(RaceEnd.Failed, ex);
            throw;
        }
    }
}

internal enum RaceEnd
{
    Completed,
    Cancelled,
    Failed,
}

internal sealed class RaceCall
{
    private int _ends;

    internal TaskCompletionSource Gate { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<RaceEnd> Ended { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Exception? Failure { get; private set; }

    internal int Ends => Volatile.Read(ref _ends);

    internal void End(RaceEnd end, Exception? failure)
    {
        Failure = failure;
        Interlocked.Increment(ref _ends);
        Ended.TrySetResult(end);
    }
}
