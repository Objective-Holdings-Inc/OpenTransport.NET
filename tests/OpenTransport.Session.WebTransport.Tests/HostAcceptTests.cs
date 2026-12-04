using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The accept loop survives one session that fails to start (#49) and refuses a CONNECT when the
/// accept queue is full instead of stopping the listener (#50, OT-SES-005).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class HostAcceptTests
{
    [Test]
    public async Task OneFailingSessionDoesNotStopTheListener()
    {
        await using var loop = await Loopback
            .StartAsync(recordHubs: [new FlakyKeyHub()])
            .ConfigureAwait(false);
        WebTransportClientSession? first = null;
        try
        {
            first = await loop.ConnectClientAsync().ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The first session's hub key throws while that session is starting.
        }
        catch (InvalidOperationException)
        {
            // The connector reports a session that ended during the handshake.
        }
        catch (System.IO.IOException)
        {
            // The connection ended before the handshake finished.
        }
        finally
        {
            if (first is not null)
            {
                await first.DisposeAsync().ConfigureAwait(false);
            }
        }

        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(connected.Server.Server.IsReady, "the next session did not become ready");
    }

    [Test]
    public async Task AFullAcceptQueueRefusesTheNextConnect()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var clients = new List<WebTransportClientSession>();
        try
        {
            for (var i = 0; i < WebTransportSessionHost.AcceptQueueCapacity; i++)
            {
                clients.Add(await loop.ConnectClientAsync().ConfigureAwait(false));
            }

            var refused = await loop.StatusOfAsync("/desk").ConfigureAwait(false);
            Expect.That(refused == 503, $"full queue status {refused}");
            var malformed = await loop.StatusOfAsync("/desk?x=1").ConfigureAwait(false);
            Expect.That(malformed == 400, $"malformed while full status {malformed}");
            var taken = await loop.AcceptServerAsync().ConfigureAwait(false);
            await using var held = taken;
            var again = await loop.ConnectClientAsync().ConfigureAwait(false);
            clients.Add(again);
        }
        finally
        {
            foreach (var client in clients)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class FlakyKeyHub : IRecordHub
    {
        private int _reads;

        public string OperationKey
        {
            get
            {
                if (Interlocked.Increment(ref _reads) == 1)
                {
                    throw new ArgumentException("The operation key is not ready.");
                }

                return "v1/boards/open/{id}";
            }
        }

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("This hub is not opened.");

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("This hub is not applied.");

        public bool MayRead(Guid id, SessionPrincipal principal) => false;
    }
}
