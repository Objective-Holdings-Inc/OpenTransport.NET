using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// The streams a server has read an <c>OPEN</c> for and the protocol layer has not yet taken (OT-SES-930). It holds at most
/// its capacity, and a stream the peer resets leaves it at once, which is why it is not a channel: a channel cannot give an
/// item back, so reset streams would fill it and close a session whose peer keeps within the operation cap.
/// </summary>
internal sealed class AcceptQueue(int capacity)
{
    private readonly object _gate = new();
    private readonly LinkedList<(ulong Id, WebSocketDuplex.WebSocketMuxStream Stream)> _order =
        new();
    private readonly Dictionary<
        ulong,
        LinkedListNode<(ulong Id, WebSocketDuplex.WebSocketMuxStream Stream)>
    > _byId = [];
    private TaskCompletionSource? _arrived;
    private bool _completed;

    /// <summary>False when the queue is full or completed: the stream is not queued.</summary>
    internal bool TryAdd(ulong id, WebSocketDuplex.WebSocketMuxStream stream)
    {
        TaskCompletionSource? waiting;
        lock (_gate)
        {
            if (_completed || _order.Count >= capacity)
            {
                return false;
            }

            _byId.Add(id, _order.AddLast((id, stream)));
            waiting = _arrived;
            _arrived = null;
        }

        waiting?.TrySetResult();
        return true;
    }

    /// <summary>Takes the stream of <paramref name="id"/> out, or returns null when it is not waiting here.</summary>
    internal WebSocketDuplex.WebSocketMuxStream? Remove(ulong id)
    {
        lock (_gate)
        {
            if (!_byId.Remove(id, out var node))
            {
                return null;
            }

            _order.Remove(node);
            return node.Value.Stream;
        }
    }

    /// <summary>No stream is added after this; those waiting are still taken.</summary>
    internal void Complete()
    {
        TaskCompletionSource? waiting;
        lock (_gate)
        {
            _completed = true;
            waiting = _arrived;
            _arrived = null;
        }

        waiting?.TrySetResult();
    }

    /// <summary>The oldest stream that waits, or null when the queue is completed and empty.</summary>
    internal async ValueTask<WebSocketDuplex.WebSocketMuxStream?> TakeAsync(
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task arrival;
            lock (_gate)
            {
                if (_order.First is { } node)
                {
                    _order.RemoveFirst();
                    _byId.Remove(node.Value.Id);
                    return node.Value.Stream;
                }

                if (_completed)
                {
                    return null;
                }

                _arrived ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                arrival = _arrived.Task;
            }

            await arrival.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
