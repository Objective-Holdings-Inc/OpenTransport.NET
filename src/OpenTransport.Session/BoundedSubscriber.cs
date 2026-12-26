using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Per-subscriber bounded, non-blocking delivery pump (OT-SES-613). Enqueueing is O(1) and never waits;
/// when the bounded queue is full, the item is dropped for this subscriber alone without affecting peers
/// or the backplane subscriber loop. Exceptions thrown by the callback are isolated to this subscriber.
/// </summary>
internal sealed class BoundedSubscriber<T> : IAsyncDisposable
{
    private static readonly AsyncLocal<BoundedSubscriber<T>?> CurrentPump = new();

    private readonly Channel<T> _channel;
    private readonly Func<T, CancellationToken, ValueTask> _callback;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private int _disposed;

    internal BoundedSubscriber(int capacity, Func<T, CancellationToken, ValueTask> callback)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, 0);
        ArgumentNullException.ThrowIfNull(callback);

        _callback = callback;
        // FullMode.Wait with TryWrite-only producers is strictly non-blocking and returns false on drop.
        _channel = Channel.CreateBounded<T>(
            new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
        _pumpTask = Task.Run(PumpAsync);
    }

    internal bool TryEnqueue(T item) =>
        Volatile.Read(ref _disposed) == 0 && _channel.Writer.TryWrite(item);

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-613 requires isolating subscriber callback faults so one failing subscriber never stalls peers or the backplane loop."
    )]
    private async Task PumpAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var item))
                {
                    if (_cts.IsCancellationRequested)
                    {
                        return;
                    }

                    var previous = CurrentPump.Value;
                    CurrentPump.Value = this;
                    try
                    {
                        await _callback(item, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        // Isolated by design: keep serving subsequent items without impacting other subscribers.
                    }
                    finally
                    {
                        CurrentPump.Value = previous;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = _channel.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);

        if (!ReferenceEquals(CurrentPump.Value, this))
        {
            try
            {
                await _pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when canceled during shutdown.
            }
        }

        _cts.Dispose();
    }
}
