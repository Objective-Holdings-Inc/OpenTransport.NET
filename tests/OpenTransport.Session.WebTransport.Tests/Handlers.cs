using System;
using System.IO;
using System.Threading;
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
/// Writes one large <c>MESSAGE</c> on a long-lived stream and then returns. The write blocks while the peer
/// does not read, because the frame is larger than the stream window. An abort of that write ends the call.
/// </summary>
internal sealed class UnreadFloodHandler : IOperationHandler
{
    private readonly TaskCompletionSource _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal Task Started => _started.Task;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        var blocked = FrameBytes.Encode(
            new SessionFrame(FrameType.Message, new byte[8 * 1024 * 1024])
        );
        try
        {
            await operation.Stream.WriteAsync(blocked, cancellationToken).ConfigureAwait(false);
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
