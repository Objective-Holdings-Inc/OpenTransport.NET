using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class HandlerScopeTests
{
    [Test]
    public async Task OtSes600_TwoConcurrentSessionsHaveDistinctHandlersAndHubsDisposedOnClose()
    {
        var liveHandlers = new ConcurrentBag<TrackingHandler>();
        var disposedHandlers = new ConcurrentBag<TrackingHandler>();
        var liveHubs = new ConcurrentBag<TrackingHub>();
        var disposedHubs = new ConcurrentBag<TrackingHub>();
        await using var loop = await Loopback
            .StartAsync(scopeFactory: () =>
            {
                var handler = new TrackingHandler(disposedHandlers);
                var hub = new TrackingHub(disposedHubs);
                liveHandlers.Add(handler);
                liveHubs.Add(hub);
                return new SessionHandlerScope(
                    handler,
                    [hub],
                    owner: new CompositeOwner(handler, hub)
                );
            })
            .ConfigureAwait(false);

        await using (var first = await loop.OpenAsync().ConfigureAwait(false))
        await using (var second = await loop.OpenAsync().ConfigureAwait(false))
        {
            Expect.That(liveHandlers.Count == 2, $"live handlers {liveHandlers.Count}");
            Expect.That(liveHubs.Count == 2, $"live hubs {liveHubs.Count}");
            Expect.That(
                !ReferenceEquals(ToArray(liveHandlers)[0], ToArray(liveHandlers)[1]),
                "the two sessions shared a handler"
            );
            Expect.That(
                !ReferenceEquals(ToArray(liveHubs)[0], ToArray(liveHubs)[1]),
                "the two sessions shared a record hub"
            );
            Expect.That(
                !ReferenceEquals(first.Server, second.Server),
                "the two sessions shared a SessionServer"
            );
            Expect.That(
                disposedHandlers.IsEmpty,
                $"handlers disposed while open {disposedHandlers.Count}"
            );
            Expect.That(disposedHubs.IsEmpty, $"hubs disposed while open {disposedHubs.Count}");
        }

        Expect.That(disposedHandlers.Count == 2, $"handlers disposed {disposedHandlers.Count}");
        Expect.That(disposedHubs.Count == 2, $"hubs disposed {disposedHubs.Count}");
    }

    private static T[] ToArray<T>(ConcurrentBag<T> bag)
    {
        var items = new T[bag.Count];
        bag.CopyTo(items, 0);
        return items;
    }

    private sealed class CompositeOwner(IAsyncDisposable first, IAsyncDisposable second)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await first.DisposeAsync().ConfigureAwait(false);
            await second.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class TrackingHandler : IOperationHandler, IAsyncDisposable
    {
        private readonly ConcurrentBag<TrackingHandler> _disposed;

        internal TrackingHandler(ConcurrentBag<TrackingHandler> disposed) => _disposed = disposed;

        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _disposed.Add(this);
            return default;
        }
    }

    private sealed class TrackingHub : IRecordHub, IAsyncDisposable
    {
        private readonly ConcurrentBag<TrackingHub> _disposed;

        internal TrackingHub(ConcurrentBag<TrackingHub> disposed) => _disposed = disposed;

        public string OperationKey => BoardHub.Key;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordOpenResult.NotFound());

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordApplyResult.Fault(ProblemCodes.InvalidData));

        public bool MayRead(Guid id, SessionPrincipal principal) => true;

        public ValueTask DisposeAsync()
        {
            _disposed.Add(this);
            return default;
        }
    }
}
