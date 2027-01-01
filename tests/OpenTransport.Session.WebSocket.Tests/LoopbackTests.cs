// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class LoopbackTests
{
    // OT-SES-221: the refusal is the server's close. The client sends none of its own, so both sides record the same code.
    [Test]
    public async Task OtSes221_ARefusedTokenEndsBothSidesUnauthenticated()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Tokens.Next = "refused";
        var accepted = loop.AcceptServerAsync();
        await using var client = await loop.ConnectClientAsync().Bound().ConfigureAwait(false);
        await using var server = await accepted.Bound().ConfigureAwait(false);
        using var handshake = new CancellationTokenSource(TestBounds.Limit);

        HandshakeFailedException? thrown = null;
        try
        {
            await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown?.Problem is { Status: 401, Detail: null }
                && string.Equals(
                    thrown.Problem.Type,
                    ProblemCodes.TypePrefix + "unauthenticated",
                    StringComparison.Ordinal
                ),
            $"handshake threw {thrown}"
        );

        Expect.That(
            client.Client.CloseCode == SessionCloseCode.Unauthenticated,
            $"client close code {client.Client.CloseCode}"
        );
        Expect.That(
            server.Server.CloseCode == SessionCloseCode.Unauthenticated,
            $"server close code {server.Server.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes010_ConnectHelloAuthenticateAndOperation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(connected.Client.Client.Lifetime == TimeSpan.FromSeconds(300), "lifetime");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    // OpenTransport.NET-archive#112: the control stream is never reset alone (OT-SES-202). A local reset or STOP_SENDING of it is refused
    // and puts no RESET on stream 0, which the peer would answer by closing protocol-violation.
    [Test]
    public async Task OtSes202_ALocalResetOfTheControlStreamIsRefusedAndSendsNothing()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var control = connected.Client.Transport.Control;
        Exception? reset = null;
        Exception? stop = null;
        try
        {
            await control
                .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            reset = ex;
        }

        try
        {
            await control
                .StopSendingAsync(StreamResetCode.Cancel, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            stop = ex;
        }

        Expect.That(reset is not null, "the control reset was not refused");
        Expect.That(stop is not null, "the control STOP_SENDING was not refused");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    // OpenTransport.NET-archive#100: a request on the route that is not a WebSocket upgrade is 400 (OT-SES-005).
    [Test]
    public async Task OtSes005_APlainGetOnTheRouteIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        using var http = new HttpClient();
        using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{loop.Port}/desk-ws"))
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"plain GET answered {(int)response.StatusCode}"
        );
        Expect.That(loop.LiveSessions == 0, $"{loop.LiveSessions} sessions built");
    }

    [Test]
    public async Task OtSes900_901_TwoOperationsTakeStreamIdsInOpenOrder()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var first = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/get/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var second = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/remove/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await first.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        await second.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(
            Frames
                .Read(await first.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.Message,
            "first"
        );
        Expect.That(
            Frames
                .Read(await first.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.End,
            "first end"
        );
        Expect.That(
            Frames
                .Read(await second.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.Message,
            "second"
        );
        Expect.That(
            Frames
                .Read(await second.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false))
                .Type == FrameType.End,
            "second end"
        );
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes225_RefreshKeepsTheSessionPastTheOriginalExpiry()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(200));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        loop.Time.Advance(TimeSpan.FromSeconds(110));
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_ExpiredCredentialClosesAndThePeerSeesAuthExpired()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(306));
        await WaitForClose(connected.Client.Transport, SessionCloseCode.AuthExpired, "client")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"server {connected.Server.Server.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes240_ClientCloseDoneIsVisibleToTheServer()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Server.Transport, SessionCloseCode.Done, "server")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode == SessionCloseCode.Done, "client code");
    }

    [Test]
    public async Task OtSes240_DisposeCompletesWhenThePeerNeverReads()
    {
        var flood = new FloodHandler();
        await using var loop = await Loopback.StartAsync(flood).ConfigureAwait(false);
        var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await flood.Started.Bound().ConfigureAwait(false);
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes253_DemoteWithUnreadServerFramesKeepsTheSessionUp()
    {
        var flood = new FloodHandler();
        await using var loop = await Loopback.StartAsync(flood).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => finished.TrySetResult();
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        // Started only says the handler was entered. The demote cancels the call token, and a frame
        // write still in flight on that token ends the connection (OpenTransport.NET-archive#139), so it starts after the
        // last write. The flood is 8 x 64 KiB and the client's receive loop keeps draining the socket,
        // so after Written no write is blocked: this test covers the clean cancel of an idle handler,
        // not a stalled peer. The deterministic test of a cancel under an in-flight write belongs to
        // acceptance criterion 1 of OpenTransport.NET-archive#139.
        await flood.Written.Bound().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-demoted";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        await waiting.Task.Bound().ConfigureAwait(false);
        if (!finished.Task.IsCompleted)
        {
            loop.Time.Advance(TimeSpan.FromSeconds(5));
        }

        await finished.Task.Bound().ConfigureAwait(false);
        Expect.That(
            connected.Client.Client.CloseCode is null,
            $"client closed {connected.Client.Client.CloseCode?.ToReason()}"
        );
        Expect.That(
            connected.Server.Server.CloseCode is null,
            $"server closed {connected.Server.Server.CloseCode?.ToReason()}"
        );
        Expect.That(
            connected.Server.BufferedBytes < SessionLimits.SessionBufferedBytes,
            $"budget {connected.Server.BufferedBytes}"
        );
    }

    [Test]
    public async Task OtSes020_DatagramClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Transport.SendDatagramAsync(new byte[] { 1 }, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_QueryTargetIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        Expect.That(
            await loop.StatusOfAsync("/desk-ws?x=1").Bound().ConfigureAwait(false) == 400,
            "status"
        );
    }

    [Test]
    public async Task OtSes013_AuthorizationHeaderIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk-ws",
                true,
                new KeyValuePair<string, string>("authorization", "Bearer secret")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 400, $"status {status}");
    }

    [Test]
    public async Task OtSes001_PathCaseIs404()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync("/Desk-ws").Bound().ConfigureAwait(false);
        Expect.That(status == 404, $"status {status}");
    }

    [Test]
    public async Task OtSes012_OriginNotAllowedIs403()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk-ws",
                true,
                new KeyValuePair<string, string>("Origin", "https://evil.example")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 403, $"status {status}");
    }

    [Test]
    public async Task OtSes005_NoProtocolIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync("/desk-ws", offerProtocol: false)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 400, $"status {status}");
    }

    // Design section 5 over the one list (https://app.example). Refusals are 403; no Origin is never refused for it.
    [Test]
    [Arguments(null, 101)]
    [Arguments("", 403)]
    [Arguments("null", 403)]
    [Arguments("https://APP.example", 403)]
    [Arguments("https://app.example:443", 403)]
    [Arguments("capacitor://localhost", 403)]
    [Arguments("https://app.example", 101)]
    public async Task Section5Table_OverTheOneListOnWebSocket(string? origin, int expected)
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        KeyValuePair<string, string>[] headers = origin is null ? [] : [new("Origin", origin)];
        var status = await loop.StatusOfAsync("/desk-ws", true, headers)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            status == expected,
            $"origin '{origin ?? "(none)"}': expected {expected}, got {status}"
        );
    }

    [Test]
    public async Task SeveralOriginHeadersAreRefusedOnWebSocket()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk-ws",
                true,
                new KeyValuePair<string, string>("Origin", "https://app.example"),
                new KeyValuePair<string, string>("Origin", "https://app.example")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 403, $"expected 403 for two Origin headers, got {status}");
    }

    [Test]
    public async Task OtSes005_NotTakingSessionsIs503()
    {
        await using var loop = await Loopback
            .StartAsync(takingSessions: false)
            .ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk-ws",
                true,
                new KeyValuePair<string, string>("Origin", "https://app.example")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 503, $"status {status}");
    }

    [Test]
    public async Task OtSes005_ConnectorRefusesAQuery() =>
        await ExpectConnectorRefuses(new Uri("ws://127.0.0.1/desk-ws?x=1"), "OT-SES-005")
            .Bound()
            .ConfigureAwait(false);

    [Test]
    public async Task OtSes005_ConnectorRefusesUserInfo() =>
        await ExpectConnectorRefuses(new Uri("ws://user:secret@127.0.0.1/desk-ws"), "user info")
            .Bound()
            .ConfigureAwait(false);

    // Issue 138: the AUTHENTICATE token must never travel in clear to a remote host. The refusal happens
    // before any socket is opened: a name that does not resolve, or an address that does not answer,
    // would otherwise surface as a socket error, not as this refusal.
    [Test]
    [Arguments("ws://session.example/m")]
    [Arguments("ws://203.0.113.5/m")]
    [Arguments("ws://[2001:db8::1]/m")]
    [Arguments("ws://localhost.example/m")]
    [Arguments("ws://LOCALHOST.example/m")]
    [Arguments("ws://localhost./m")]
    [Arguments("ws://127.0.0.1.evil.example/m")]
    [Arguments("ws://[::ffff:203.0.113.5]/m")]
    [Arguments("ws://[::127.0.0.1]/m")]
    public async Task OtSes900_ConnectorRefusesPlainWsToARemoteHost(string target)
    {
        var uri = new Uri(target);
        var message = await ExpectConnectorRefuses(uri, "ws is accepted only for a loopback host")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(message.Contains("remote host", StringComparison.Ordinal), message);
        Expect.That(!message.Contains(uri.Host, StringComparison.OrdinalIgnoreCase), message);
    }

    [Test]
    public async Task HostDropsSessionsWhenTheyEnd()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var sessions = loop.AcceptAll().GetAsyncEnumerator();
        for (var i = 0; i < 8; i++)
        {
            var connect = loop.ConnectClientAsync();
            Expect.That(
                await NextSessionAsync(sessions).Bound().ConfigureAwait(false),
                "the host stopped"
            );
            var server = sessions.Current;
            var client = await connect.Bound().ConfigureAwait(false);
            try
            {
                using var handshake = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
            }
            finally
            {
                await client.DisposeAsync().Bound().ConfigureAwait(false);
                await server.DisposeAsync().Bound().ConfigureAwait(false);
            }
        }

        Expect.That(loop.TrackedSessions == 0, $"tracked {loop.TrackedSessions}");
    }

    private static async Task<bool> NextSessionAsync(
        IAsyncEnumerator<WebSocketServerSession> sessions
    ) => await sessions.MoveNextAsync().AsTask().Bound().ConfigureAwait(false);

    internal static async Task RoundTripAsync(WebSocketClientSession client)
    {
        var stream = await client
            .Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        await stream.WriteAsync(Frames.End(), CancellationToken.None).Bound().ConfigureAwait(false);
        var message = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(message.Type == FrameType.Message, $"got {message.Type}");
        var end = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(end.Type == FrameType.End, $"got {end.Type}");
    }

    internal static async Task WaitForClose(
        IDuplexSession transport,
        SessionCloseCode code,
        string who,
        TimeSpan? limit = null
    )
    {
        var bound = limit ?? TestBounds.Limit;
        try
        {
            await transport.WhenClosed.WaitAsync(bound).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"{who} close did not finish within {bound.TotalSeconds:0} s (code {transport.CloseCode?.ToReason() ?? "null"}).",
                ex
            );
        }

        Expect.That(
            transport.CloseCode == code,
            $"{who} close {transport.CloseCode?.ToReason() ?? "null"}"
        );
    }

    private static async Task<string> ExpectConnectorRefuses(Uri uri, string text)
    {
        WebSocketClientSession? client = null;
        try
        {
            client = await WebSocketSessionConnector
                .ConnectAsync(
                    uri,
                    new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false },
                    static (_, _) => new ValueTask<string?>("member"),
                    [ProtocolTokens.MessagePack]
                )
                .Bound()
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            Expect.That(ex.Message.Contains(text, StringComparison.Ordinal), ex.Message);
            return ex.Message;
        }
        catch (WebSocketException)
        {
            throw new InvalidOperationException("the connector opened a socket");
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().Bound().ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("the connector connected");
    }
}
