using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>OT-SES-940, OT-SES-941, OT-SES-242. RFC 6455 ping/pong and the 30 s silence close.</summary>
[NotInParallel("session-websocket")]
internal sealed class KeepAliveTests
{
    private const int SurvivalSeconds = 20;

    private const int SurvivalTimeoutMilliseconds = 40_000;

    [Test]
    public async Task OtSes940_HostTakesTheWebSocketPingInterval()
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        await using var loop = await Loopback.StartAsync(pingInterval: ping).ConfigureAwait(false);
        Expect.That(loop.PingInterval == ping, $"ping {loop.PingInterval}");
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        Expect.That(connected.Server.Server.IsReady, "server is not ready");
    }

    [Test]
    [Timeout(SurvivalTimeoutMilliseconds)]
    public async Task OtSes940_IdleSessionSurvivesPastTheSilenceFloor(
        CancellationToken cancellationToken
    )
    {
        var ping = TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalMinimumSeconds);
        await using var loop = await Loopback.StartAsync(pingInterval: ping).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var started = TimeProvider.System.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(SurvivalSeconds), cancellationToken)
            .ConfigureAwait(false);
        var elapsed = TimeProvider.System.GetElapsedTime(started);
        Console.WriteLine(
            $"OT-SES-940 idle survival waited {elapsed.TotalSeconds:0.000} s (ping {ping})."
        );
        Expect.That(
            connected.Client.Client.CloseCode is null,
            "client closed during the idle wait"
        );
        Expect.That(
            connected.Server.Server.CloseCode is null,
            "server closed during the idle wait"
        );
        Expect.That(connected.Server.Server.IsReady, "server left ready during the idle wait");
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(cancellationToken)
            .Within("refresh while ping is active")
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
    }

    [Test]
    public async Task OtSes940_941_SilentPeerSendsCloseWithNoStatus(
        CancellationToken cancellationToken
    )
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        WebSocketServerSession server;
        try
        {
            server = await pending.Bound().ConfigureAwait(false);
        }
        catch
        {
            await raw.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await using var serverSession = server;
        await WaitUntilReady(server, cancellationToken).ConfigureAwait(false);
        loop.Silence.Advance(TimeSpan.FromSeconds(SessionLimits.WebSocketSilenceSeconds));
        var close = await raw.ReceiveCloseAsync(cancellationToken)
            .Within("server silence close frame")
            .ConfigureAwait(false);
        Expect.That(close.Code is null, $"silence close code {close.Code}");
        Expect.That(close.Reason.Length == 0, $"silence close reason '{close.Reason}'");
        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes940_941_ClientSilenceSendsCloseWithNoStatus()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Silence.Advance(TimeSpan.FromSeconds(SessionLimits.WebSocketSilenceSeconds));
        await LoopbackTests
            .WaitForClose(connected.Client.Transport, SessionCloseCode.GoingAway, "client")
            .ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes242_DisposeOfALiveSessionIsGoingAway()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected.Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.GoingAway, "server")
            .ConfigureAwait(false);
    }

    private static async Task WaitUntilReady(
        WebSocketServerSession server,
        CancellationToken cancellationToken
    )
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(TestBounds.Limit);
        while (!server.Server.IsReady)
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException("The server did not become ready.");
            }

            await Task.Yield();
        }
    }
}
