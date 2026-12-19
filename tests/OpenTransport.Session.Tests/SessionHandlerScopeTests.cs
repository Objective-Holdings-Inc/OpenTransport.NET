using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class SessionHandlerScopeTests
{
    [Test]
    public async Task DisposeAsyncDisposesTheOwner()
    {
        await using var owner = new TrackingOwner();
        var scope = new SessionHandlerScope(owner: owner);
        await scope.DisposeAsync().ConfigureAwait(false);
        Expect.That(owner.Disposed == 1, $"disposed {owner.Disposed}");
    }

    [Test]
    public async Task DisposeAsyncWithNoOwnerCompletes()
    {
        var scope = new SessionHandlerScope();
        await scope.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class TrackingOwner : IAsyncDisposable
    {
        internal int Disposed;

        public ValueTask DisposeAsync()
        {
            if (Disposed == 0)
            {
                Disposed = 1;
            }

            return default;
        }
    }
}
