// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-005. The host caps the upgraded sessions alive at once: an upgrade over the cap is answered 503
/// before a session is built, and a session frees its place exactly once when it ends.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class SessionCapTests
{
    [Test]
    public async Task OtSes005_UpgradesOverTheCapAre503AndBuildNoSession()
    {
        const int cap = 3;
        const int attempts = 12;
        await using var loop = await Loopback.StartAsync(maxSessions: cap).ConfigureAwait(false);
        var results = await Task.WhenAll(
                Enumerable
                    .Range(0, attempts)
                    .Select(_ => Rfc6455Client.TryConnectUpgradedAsync(loop.Port, "/desk-ws"))
            )
            .Bound()
            .ConfigureAwait(false);
        var built = new List<WebSocketServerSession>();
        try
        {
            var upgraded = results.Count(r => r.Status == 101);
            var refused = results.Count(r => r.Status == 503);
            Expect.That(upgraded == cap, $"{upgraded} upgrades answered 101, cap {cap}");
            Expect.That(refused == attempts - cap, $"{refused} upgrades answered 503");

            // A 101 is written before its session is built; take the built ones off the accept loop.
            for (var i = 0; i < cap; i++)
            {
                built.Add(await AcceptOneAsync(loop).ConfigureAwait(false));
            }

            Expect.That(
                loop.TrackedSessions == cap,
                $"{loop.TrackedSessions} sessions built, cap {cap}"
            );
            Expect.That(loop.ActiveSessions == cap, $"{loop.ActiveSessions} slots held");
        }
        finally
        {
            // The caller disposes every accepted session; a closed one is no longer the host's.
            foreach (var session in built)
            {
                await session.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await DisposeAllAsync(results.Select(r => r.Client)).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes005_ClosedSessionsNobodyAcceptedNeverOutnumberTheCap()
    {
        const int cap = 1;
        const int rounds = 5;
        await using var loop = await Loopback.StartAsync(maxSessions: cap).ConfigureAwait(false);
        var silent = new List<Rfc6455Client?>();
        try
        {
            for (var round = 1; round <= rounds; round++)
            {
                var armed = loop.Time.WhenTimerArmed(
                    TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                );
                var ended = loop.NextRequestEnd();
                var (client, status) = await Rfc6455Client
                    .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
                    .ConfigureAwait(false);
                silent.Add(client);
                Expect.That(status == 101, $"round {round}: the upgrade answered {status}");
                Expect.That(
                    loop.LiveSessions <= cap,
                    $"round {round}: {loop.LiveSessions} live sessions, cap {cap}"
                );
                Expect.That(
                    await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false) == 503,
                    $"round {round}: an upgrade over the cap was not refused 503"
                );

                // The client never sends HELLO, never answers the close and keeps its TCP open.
                await armed.Within("handshake deadline armed").ConfigureAwait(false);
                loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));
                var close = await client!
                    .ReceiveCloseAsync(CancellationToken.None)
                    .Within("handshake-timeout close frame")
                    .ConfigureAwait(false);
                Expect.That(
                    close.Code
                        == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.HandshakeTimeout),
                    $"round {round}: close code {close.Code}"
                );

                // Nobody drains the accept channel: the host disposes the closed session itself.
                await ended
                    .Within($"round {round}: the request of the closed session ended")
                    .ConfigureAwait(false);
                Expect.That(
                    loop.LiveSessions == 0,
                    $"round {round}: {loop.LiveSessions} live sessions"
                );
                Expect.That(
                    loop.ActiveSessions == 0,
                    $"round {round}: {loop.ActiveSessions} places held"
                );
            }
        }
        finally
        {
            await DisposeAllAsync(silent).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes005_AnAcceptedSessionFreesItsPlaceWhenItsTransportEnds()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var armed = loop.Time.WhenTimerArmed(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
        );
        var accepted = loop.AcceptServerAsync();
        await using var silent = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        var server = await accepted.Bound().ConfigureAwait(false);
        await armed.Within("handshake deadline armed").ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.HandshakeTimeout, "server")
            .ConfigureAwait(false);

        // The peer has not answered the close, so the connection has not ended (OT-SES-005).
        var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
        Expect.That(status == 503, $"an upgrade was answered {status} before the connection ended");
        loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);

        // The application took the session and has not disposed it; its transport has ended.
        await BudgetTests
            .WaitUntil(() => loop.ActiveSessions == 0, "the closed session's place freed")
            .ConfigureAwait(false);

        var ended = loop.NextRequestEnd();
        await server.DisposeAsync().Bound().ConfigureAwait(false);
        await ended.Within("the request of the disposed session ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} places held after dispose");
        await ExpectExactlyOneFreeSlotAsync(loop).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_AServerCloseThePeerAnswersFreesThePlaceAtOnce()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        await connected
            .Server.Transport.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await BudgetTests
            .WaitUntil(() => loop.ActiveSessions == 0, "the answered close freed the place")
            .ConfigureAwait(false);
    }

    // OT-SES-005, RFC 6455 section 7.1.1: the server ends the connection itself, and only then is its place free. The
    // application holds the session and never disposes it here.
    [Test]
    [Arguments("never-answers")]
    [Arguments("answers-and-stays")]
    [Arguments("closes-first")]
    [Arguments("closes-first-and-leaves")]
    public async Task OtSes005_APlaceIsFreeOnlyOnceTheServerHasEndedTheConnection(string peer)
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var accepted = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await accepted.Bound().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        if (peer.StartsWith("closes-first", StringComparison.Ordinal))
        {
            await client.SendCloseAsync(1000, "done", bound.Token).ConfigureAwait(false);
            var answer = await client.ReceiveCloseAsync(bound.Token).ConfigureAwait(false);
            Expect.That(answer.Code == 1000, $"the close was answered {answer.Code}");
        }
        else
        {
            await server
                .Transport.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            _ = await client.ReceiveCloseAsync(bound.Token).ConfigureAwait(false);
        }

        if (peer == "answers-and-stays")
        {
            await client.SendCloseAsync(1001, "going-away", bound.Token).ConfigureAwait(false);
        }
        else if (peer == "closes-first-and-leaves")
        {
            // No time passes: the peer ended the connection, so the place is free.
            await client.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            // The peer keeps TCP open: the connection has not ended, so the place is still held.
            var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
            Expect.That(status == 503, $"an upgrade was answered {status} before the bound");
            loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
        }

        await BudgetTests
            .WaitUntil(() => loop.ActiveSessions == 0, "the place freed")
            .ConfigureAwait(false);
        if (peer != "closes-first-and-leaves")
        {
            await client.ReceiveEndOfConnectionAsync(bound.Token).ConfigureAwait(false);
        }
    }

    // OT-SES-005: the request, and with it the connection, lasts until the session is disposed, so a scope that is slow to
    // dispose does not free the place while the connection is open.
    [Test]
    [Arguments("application-disposes")]
    [Arguments("peer-closes-application-disposes")]
    [Arguments("never-accepted")]
    public async Task OtSes005_ASlowScopeCleanupDoesNotFreeThePlaceOfAnOpenConnection(string path)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = await Loopback
            .StartAsync(
                maxSessions: 1,
                scopeFactory: () =>
                    new SessionHandlerScope(owner: new SlowOwner(entered, release.Task))
            )
            .ConfigureAwait(false);
        var accepted = path == "never-accepted" ? null : loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        var disposing = Task.CompletedTask;
        try
        {
            var server = accepted is null ? null : await accepted.Bound().ConfigureAwait(false);
            if (path != "application-disposes")
            {
                await client.SendCloseAsync(1000, "done", bound.Token).ConfigureAwait(false);
                _ = await client.ReceiveCloseAsync(bound.Token).ConfigureAwait(false);
            }

            if (server is not null)
            {
                disposing = server.DisposeAsync().AsTask();
            }

            await entered.Task.WaitAsync(bound.Token).ConfigureAwait(false);
            var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
            Expect.That(
                status == 503,
                $"an upgrade was answered {status} with the connection open"
            );

            loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
            await BudgetTests
                .WaitUntil(() => loop.ActiveSessions == 0, "the place freed")
                .ConfigureAwait(false);
            if (path == "application-disposes")
            {
                _ = await client.ReceiveCloseAsync(bound.Token).ConfigureAwait(false);
            }

            await client.ReceiveEndOfConnectionAsync(bound.Token).ConfigureAwait(false);
        }
        finally
        {
            release.TrySetResult();
        }

        await disposing.Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes266_ASessionBeingDisposedStaysInTheHostUntilItsTransportEnded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var counted = new List<int>();
        connected.Server.BeforeTransportDispose = () =>
            counted.Add(loop.CountBySubject("s1", FixtureValidator.Issuer));

        await connected.Server.DisposeAsync().Bound().ConfigureAwait(false);

        Expect.That(
            counted is [1],
            $"a revocation during the dispose would reach {string.Join(",", counted)} sessions"
        );
    }

    [Test]
    public async Task OtSes005_RequestEndAfterDisposeSignalsConnectionEndedAtOnce()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var accepted = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        var server = await accepted.Bound().ConfigureAwait(false);

        var ended = loop.NextRequestEnd();
        await server.DisposeAsync().Bound().ConfigureAwait(false);
        await ended.Within("the request ended").ConfigureAwait(false);

        // The peer kept TCP open and the manual clock has not moved, yet the request has ended, so the
        // 2 s bound is released immediately rather than retaining the disposed duplex.
        Expect.That(
            server.ConnectionEnded.IsCompleted,
            "ConnectionEnded stayed pending after the request ended"
        );
    }

    [Test]
    public async Task OtSes005_ADisposeThatAbortsWithoutACloseFrameSignalsConnectionEndedAtOnce()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writeRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var stream = new BlockingWriteStream(writeEntered, writeRelease.Task);
        await using var wire = WebSocketWire.Create(
            stream,
            isServer: true,
            protocol: ProtocolTokens.MessagePack,
            owner: null
        );
        var duplex = WebSocketDuplex.ForServer(
            wire,
            SessionCodecKind.MessagePack,
            deadlines: time,
            resetDisposeTimeout: TimeSpan.FromSeconds(5),
            silenceClock: time,
            pingInterval: null,
            sessionBufferBytes: SessionLimits.SessionBufferedBytes
        );
        // Start a write that stalls on the wire so DisposeAsync aborts with no close frame written.
        var stuckWrite = duplex.Control.WriteAsync(
            FrameBytes.Encode(SessionFrame.End),
            CancellationToken.None
        );
        await writeEntered.Task.Bound().ConfigureAwait(false);
        try
        {
            await duplex.DisposeAsync().Bound().ConfigureAwait(false);
            Expect.That(
                duplex.WhenConnectionEnded.IsCompleted,
                "ConnectionEnded stayed pending after aborting without a close frame"
            );
        }
        finally
        {
            writeRelease.TrySetResult();
            try
            {
                await stuckWrite.ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex
                        is System.IO.IOException
                            or OperationCanceledException
                            or ObjectDisposedException
                            or System.Net.WebSockets.WebSocketException
                )
            {
                // The aborted write is expected to fail.
            }
        }
    }

    private sealed class BlockingWriteStream(TaskCompletionSource writeEntered, Task writeRelease)
        : System.IO.Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override long Seek(long offset, System.IO.SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            writeEntered.TrySetResult();
            await writeRelease.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes005_AnAbortedConnectionNobodyAcceptedFreesItsPlace()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var ended = loop.NextRequestEnd();
        var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await raw.DisposeAsync().ConfigureAwait(false);
        await ended.Within("the request of the aborted session ended").ConfigureAwait(false);
        Expect.That(loop.LiveSessions == 0, $"{loop.LiveSessions} live sessions after abort");
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} places held after abort");
        await ExpectExactlyOneFreeSlotAsync(loop).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_ADisposedSessionFreesItsSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);
        var first = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 1, $"{loop.ActiveSessions} slots held");
        var ended = loop.NextRequestEnd();
        await first.DisposeAsync().ConfigureAwait(false);
        await ended.Within("the request of the disposed session ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 0, $"{loop.ActiveSessions} slots held after dispose");
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(second.Server.Server.CloseCode is null, "the second session closed");
    }

    [Test]
    public async Task OtSes005_AKestrelUpgradeLimitBelowTheCapFailsTheUpgradeAndFreesThePlace()
    {
        await using var loop = await Loopback
            .StartAsync(
                maxSessions: 2,
                configure: builder =>
                    builder.WebHost.ConfigureKestrel(kestrel =>
                        kestrel.Limits.MaxConcurrentUpgradedConnections = 1
                    )
            )
            .ConfigureAwait(false);
        var accepted = loop.AcceptServerAsync();
        await using var first = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        _ = await accepted.Bound().ConfigureAwait(false);

        // The host has a place for it, Kestrel does not: the upgrade throws after the place was taken.
        var ended = loop.NextRequestEnd();
        var status = await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false);
        Expect.That(status == 500, $"an upgrade over Kestrel's limit answered {status}");
        await ended.Within("the failed upgrade's request ended").ConfigureAwait(false);
        Expect.That(loop.ActiveSessions == 1, $"{loop.ActiveSessions} places held");
        Expect.That(loop.LiveSessions == 1, $"{loop.LiveSessions} live sessions");
    }

    /// <summary>
    /// OpenTransport.NET-archive#165: with a cap above the 16 places of the accept channel and nobody accepting, the 17th session blocks
    /// writing into the full channel. When every session closes (none sends HELLO), the blocked one stops waiting
    /// and every session, queued or blocked, is disposed by the host and frees its place.
    /// </summary>
    [Test]
    public async Task OtSes005_ASessionThatClosesWhileBlockedOnAFullAcceptChannelFreesItsPlace()
    {
        const int Clients = 17;
        await using var loop = await Loopback.StartAsync(maxSessions: 32).ConfigureAwait(false);
        var silent = new List<Rfc6455Client>();
        try
        {
            var armed = loop.Time.WhenTimerArmed(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
            );
            for (var i = 0; i < Clients; i++)
            {
                var (client, status) = await Rfc6455Client
                    .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
                    .ConfigureAwait(false);
                Expect.That(status == 101 && client is not null, $"client {i}: {status}");
                silent.Add(client!);
            }

            await BudgetTests
                .WaitUntil(() => loop.LiveSessions == Clients, "every session started")
                .ConfigureAwait(false);
            Expect.That(loop.ActiveSessions == Clients, $"{loop.ActiveSessions} places held");
            await armed.Within("handshake deadline armed").ConfigureAwait(false);
            loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds));

            await BudgetTests
                .WaitUntil(
                    () => loop.ActiveSessions == 0 && loop.LiveSessions == 0,
                    "every closed session disposed and its place freed"
                )
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var client in silent)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task OtSes005_ACapBelowOneIsRefusedWhenTheRouteIsMapped()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        ArgumentOutOfRangeException? refused = null;
        try
        {
            _ = app.MapOpenTransportWebSocket(
                "desk",
                [],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 0
            );
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "a cap of 0 was accepted");
        Expect.That(refused!.ParamName == "maxSessions", $"param {refused.ParamName}");
        Expect.That(
            app.Services.GetRequiredService<EndpointDataSource>().Endpoints.Count == 0,
            "the route was mapped"
        );
    }

    /// <summary>With a cap of 1 and no session alive, one upgrade is taken and the next is refused.</summary>
    private static async Task ExpectExactlyOneFreeSlotAsync(Loopback loop)
    {
        var (held, status) = await Rfc6455Client
            .TryConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var _ = held;
        Expect.That(status == 101, $"the freed slot answered {status}");
        await using var session = await AcceptOneAsync(loop).ConfigureAwait(false);
        Expect.That(
            await loop.StatusOfAsync("/desk-ws").Bound().ConfigureAwait(false) == 503,
            "a second slot was free: the first was freed twice"
        );
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(Loopback loop)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await foreach (
            var session in loop.AcceptAll().WithCancellation(bound.Token).ConfigureAwait(false)
        )
        {
            return session;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }

    private static async Task DisposeAllAsync(IEnumerable<Rfc6455Client?> clients)
    {
        foreach (var client in clients)
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class SlowOwner(TaskCompletionSource entered, Task release) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            entered.TrySetResult();
            await release.ConfigureAwait(false);
        }
    }
}
