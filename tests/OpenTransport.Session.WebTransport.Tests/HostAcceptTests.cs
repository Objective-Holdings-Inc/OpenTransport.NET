// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The accept loop survives one session that fails to start (OpenTransport.NET-archive#49) and refuses a CONNECT when the
/// accept queue is full instead of stopping the listener (OpenTransport.NET-archive#50, OT-SES-005).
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

            // A client can observe its 200 slightly before the off-worker start finishes enqueueing
            // the session; wait until all 16 started sessions are queued.
            using (var bound = new CancellationTokenSource(TestBounds.Limit))
            {
                while (loop.QueuedSessions < WebTransportSessionHost.AcceptQueueCapacity)
                {
                    bound.Token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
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

    // OpenTransport.NET-archive#163, OT-SES-005: a CONNECT past the session cap is 503 and builds no session; a session whose transport
    // closed gives its place back.
    [Test]
    public async Task OtSes005_AConnectPastTheSessionCapIs503AndBuildsNoSession()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 2).ConfigureAwait(false);
        // Disposing a session twice is a no-op, so the early dispose below and the using's are both safe.
        await using var first = await loop.OpenAsync().ConfigureAwait(false);
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        var refused = await loop.StatusOfAsync("/desk").ConfigureAwait(false);
        Expect.That(refused == 503, $"status past the cap {refused}");
        Expect.That(loop.ActiveSessions == 2, $"places {loop.ActiveSessions}");
        Expect.That(loop.TrackedSessions == 2, $"sessions built {loop.TrackedSessions}");

        var closed = first.Server.Transport.WhenClosed;
        await first.DisposeAsync().ConfigureAwait(false);
        await closed.Bound().ConfigureAwait(false);
        await using var third = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            third.Server.Server.IsReady,
            "the place of the closed session was not given back"
        );
        Expect.That(loop.ActiveSessions == 2, $"places {loop.ActiveSessions}");
    }

    [Test]
    public async Task OtSes005_TheSessionCapIsAtLeastOne()
    {
        var caught = false;
        try
        {
            await using var loop = await Loopback.StartAsync(maxSessions: 0).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException)
        {
            caught = true;
        }

        Expect.That(caught, "a cap of 0 was taken");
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
