using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>OT-SES-930: a server built with <c>sessionBufferBytes</c> holds at most that many bytes per session.</summary>
[NotInParallel("session-webtransport")]
internal sealed class SessionBufferBytesTests
{
    private const int Cap = 4096;

    [Test]
    public async Task OtSes930_TheSessionBudgetIsTheOption()
    {
        await using var loop = await Loopback
            .StartAsync(sessionBufferBytes: Cap)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var budget = ((WebTransportDuplex)connected.Server.Transport).Budget;
        Expect.That(!budget.TryHold(Cap + 1), "a hold above the option fits");
        Expect.That(budget.TryHold(Cap / 2), "half of the option does not fit");
        budget.Release(Cap / 2);
    }
}
