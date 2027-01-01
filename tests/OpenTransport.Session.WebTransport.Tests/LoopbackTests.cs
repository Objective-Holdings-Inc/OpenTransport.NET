// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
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

        // On WebTransport the close can reach the client before the PROBLEM is read (see OtSes252_254 below), so the
        // handshake ends either with the refusing problem or with CloseCode Unauthenticated.
        Expect.That(
            (
                thrown?.Problem is { Status: 401, Detail: null }
                && string.Equals(
                    thrown.Problem.Type,
                    ProblemCodes.TypePrefix + "unauthenticated",
                    StringComparison.Ordinal
                )
            )
                || thrown is not null
                    && thrown.Problem is null
                    && thrown.CloseCode == SessionCloseCode.Unauthenticated,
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
    public async Task OtSes252_StaleCredentialIs409AndSessionContinues()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Tokens.Next = "member-stale";
        var problem = await ExpectRefused(connected.Client, "stale-credential")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(problem.Status == 409, $"{problem.Status}");
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes252_254_OtherSubjectClosesAndThePeerSeesTheCode()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(150));
        loop.Tokens.Next = "admin";

        // The server answers PROBLEM 403 subject-changed and closes the session subject-changed (OT-SES-252 to
        // OT-SES-254). On WebTransport the close can reach the client before the PROBLEM is read (OpenTransport.NET-archive#176), so the
        // refresh ends either with the refusal or with the close; the close code is asserted either way.
        var refused = new List<Problem?>(1);
        connected.Client.Client.AuthenticationRefreshFailed += refused.Add;
        InvalidOperationException? ended = null;
        try
        {
            _ = await connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            ended = ex;
        }

        Expect.That(ended is not null, "the refresh of another subject was accepted");
        if (ended is SessionClosedException closed)
        {
            Expect.That(
                closed.CloseCode == SessionCloseCode.SubjectChanged,
                $"the refresh ended with the close {closed.CloseCode?.ToReason() ?? "null"}"
            );
        }
        else
        {
            Expect.That(
                ended!.Message.Contains("subject-changed", StringComparison.Ordinal),
                ended.Message
            );
            Expect.That(
                refused.Count == 1 && refused[0] is { Status: 403, Title: "subject-changed" },
                $"{refused.Count} problems"
            );
        }

        await WaitForClose(connected.Server.Transport, SessionCloseCode.SubjectChanged, "server")
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.SubjectChanged, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes252_TooSoonOnTheFakeClockIs429()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(150));
        loop.Tokens.Next = "member-renewed";
        await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(1));

        // The server counts the REFRESH before it reads the token, and a client never sends one token twice (OT-SES-258).
        loop.Tokens.Next = "member-too-soon";
        var problem = await ExpectRefused(connected.Client, "too-many-calls")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(problem.Status == 429, $"{problem.Status}");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        loop.Time.Advance(TimeSpan.FromSeconds(5));
        loop.Tokens.Next = "member-renewed";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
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
    public async Task OtSes020_DatagramClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        connected.Client.Session.SendDatagram(new byte[] { 1 });
        await WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes020_UnidirectionalStreamClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Session.OpenUnidirectionalStreamAsync()
            .Bound()
            .ConfigureAwait(false);
        await WriteOrClosedAsync(stream).Bound().ConfigureAwait(false);
        await WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes020_ServerOpenedStreamClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Server.Session.OpenBidirectionalStreamAsync()
            .Bound()
            .ConfigureAwait(false);
        await WriteOrClosedAsync(stream).Bound().ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes240_DisposeCompletesWhenThePeerNeverReads()
    {
        var stall = new StallHandler();
        await using var loop = await Loopback.StartAsync(stall).ConfigureAwait(false);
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
            await stall.Started.Bound().ConfigureAwait(false);
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes253_PeerThatStopsReadingDoesNotStallTheControlLoop()
    {
        var stall = new StallHandler();
        await using var loop = await Loopback.StartAsync(stall).ConfigureAwait(false);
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
        await stall.Started.Bound().ConfigureAwait(false);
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
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task ResetOfAFullUnreadStreamCompletesAndFreesTheSlot()
    {
        var flood = new UnreadFloodHandler();
        await using var loop = await Loopback.StartAsync(flood).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => finished.TrySetResult();
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Within("open unread stream");
        await stream.WriteAsync(Frames.Board(), CancellationToken.None).Within("open the board");
        await flood.Full.Within("the stream is full");
        Expect.That(!flood.Blocked!.IsCompleted, "the write to the unread stream did not block");
        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-demoted";
        var lifetime = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Within("demote while the stream is full");
        Expect.That(lifetime == TimeSpan.FromSeconds(300), $"{lifetime}");
        await waiting.Task.Within("re-judge waiting on the full write");
        if (!finished.Task.IsCompleted)
        {
            loop.Time.Advance(TimeSpan.FromSeconds(5));
        }

        await finished.Task.Within("reset of the unread stream");
        await WaitForSlotsAsync(connected.Server.Server, 0).Bound().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task OtSes201_ControlFinWithoutCloseIsProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        await connected
            .Client.Transport.Control.FinishAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes202_StalledControlFrameClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.FrameDeadlineArmed = () => armed.TrySetResult();
        await connected
            .Client.Transport.Control.WriteAsync(
                ClaimedFrame(FrameType.Refresh, 8),
                CancellationToken.None
            )
            .Within("stalled control header");
        await armed.Task.Within("control frame deadline");
        loop.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Yield();
        Expect.That(connected.Server.Transport.CloseCode is null, "server closed before 30 s");
        Expect.That(connected.Client.Transport.CloseCode is null, "client closed before 30 s");
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds - 10));
        await WaitForClose(connected.Server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            connected.Client.Transport.Control.PeerReset != StreamResetCode.Timeout,
            $"control reset {connected.Client.Transport.Control.PeerReset}"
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
    public async Task OtSes005_QueryTargetIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        Expect.That(
            await loop.StatusOfAsync("/desk?x=1").Bound().ConfigureAwait(false) == 400,
            "status"
        );
    }

    [Test]
    public async Task OtSes013_AuthorizationHeaderIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk",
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
        var status = await loop.StatusOfAsync("/Desk").Bound().ConfigureAwait(false);
        Expect.That(status == 404, $"status {status}");
    }

    [Test]
    public async Task OtSes012_OriginNotAllowedIs403()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk",
                true,
                new KeyValuePair<string, string>("origin", "https://evil.example")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 403, $"status {status}");
    }

    [Test]
    public async Task OtSes005_NoProtocolIs400()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var status = await loop.StatusOfAsync("/desk", offerProtocol: false)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 400, $"status {status}");
    }

    [Test]
    public async Task OtSes005_NotTakingSessionsIs503()
    {
        await using var loop = await Loopback
            .StartAsync(takingSessions: false)
            .ConfigureAwait(false);
        var status = await loop.StatusOfAsync(
                "/desk",
                true,
                new KeyValuePair<string, string>("origin", "https://app.example")
            )
            .Bound()
            .ConfigureAwait(false);
        Expect.That(status == 503, $"status {status}");
    }

    [Test]
    public async Task OtSes010_AnswerWithoutAProtocolCloses()
    {
        using var certificate = LoopbackCertificate.Create();
        await using var listener = await WebTransportListener
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                }
            )
            .Bound()
            .ConfigureAwait(false);
        var transport = new WebTransportClientOptions();
        transport.ServerCertificateHashes.Add(SHA256.HashData(certificate.RawData));
        var connecting = WebTransportSessionConnector.ConnectAsync(
            new Uri($"https://127.0.0.1:{listener.LocalEndPoint.Port}/desk"),
            transport,
            new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false },
            static (_, _) => new ValueTask<string?>("member"),
            [ProtocolTokens.MessagePack]
        );
        var request = await listener.AcceptAsync().AsTask().Bound().ConfigureAwait(false);
        await using var session = await request
            .AcceptAsync(protocol: null)
            .Bound()
            .ConfigureAwait(false);
        WebTransportClientSession? client = null;
        InvalidOperationException? error = null;
        try
        {
            client = await connecting.Bound().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        if (client is not null)
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
        }

        Expect.That(
            error is not null && error.Message.Contains("OT-SES-010", StringComparison.Ordinal),
            error?.Message ?? "the connector kept the session"
        );
        var closed = await session.Closed.Bound().ConfigureAwait(false);
        Expect.That(
            closed.ErrorCode == (uint)SessionCloseCode.ProtocolViolation
                && closed.Reason == "protocol-violation",
            $"{closed.ErrorCode} {closed.Reason}"
        );
    }

    [Test]
    public async Task OtSes005_ConnectorRefusesAQuery() =>
        await ExpectConnectorRefuses(
                new Uri("https://127.0.0.1/desk?x=1"),
                new WebTransportClientOptions(),
                "OT-SES-005"
            )
            .Bound()
            .ConfigureAwait(false);

    [Test]
    public async Task OtSes013_ConnectorRefusesAuthorization()
    {
        var transport = new WebTransportClientOptions();
        transport.Headers.Add(new KeyValuePair<string, string>("authorization", "Bearer secret"));
        await ExpectConnectorRefuses(new Uri("https://127.0.0.1/desk"), transport, "OT-SES-013")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes005_ConnectorRefusesUserInfo() =>
        await ExpectConnectorRefuses(
                new Uri("https://user:secret@127.0.0.1/desk"),
                new WebTransportClientOptions(),
                "user info"
            )
            .Bound()
            .ConfigureAwait(false);

    [Test]
    public async Task OtSes020_DatagramBeforeHandshakeClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (client, server) = await ConnectAsync(loop).Bound().ConfigureAwait(false);
        await using var clientSession = client;
        await using var serverSession = server;
        client.Session.SendDatagram(new byte[] { 1 });
        await WaitForClose(client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes020_ServerOpenedStreamBeforeHandshakeClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (client, server) = await ConnectAsync(loop).Bound().ConfigureAwait(false);
        await using var clientSession = client;
        await using var serverSession = server;
        var stream = await server
            .Session.OpenBidirectionalStreamAsync()
            .Bound()
            .ConfigureAwait(false);
        await WriteOrClosedAsync(stream).Bound().ConfigureAwait(false);
        await WaitForClose(client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes020_UnidirectionalStreamBeforeHandshakeClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (client, server) = await ConnectAsync(loop).Bound().ConfigureAwait(false);
        await using var clientSession = client;
        await using var serverSession = server;
        var stream = await client
            .Session.OpenUnidirectionalStreamAsync()
            .Bound()
            .ConfigureAwait(false);
        await WriteOrClosedAsync(stream).Bound().ConfigureAwait(false);
        await WaitForClose(server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes101_OpenLongerThanItsLimitResetsTooLarge()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(
                ClaimedFrame(FrameType.Open, SessionLimits.ControlPayload + 1),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            raw.Length == 0 && stream.PeerReset == StreamResetCode.TooLarge,
            $"reset {stream.PeerReset}"
        );
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes101_HelloLongerThanItsLimitClosesProtocolViolation()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var (client, server) = await ConnectAsync(loop).Bound().ConfigureAwait(false);
        await using var clientSession = client;
        await using var serverSession = server;
        await client
            .Transport.Control.WriteAsync(
                ClaimedFrame(FrameType.Hello, SessionLimits.ControlPayload + 1),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(server.Transport, SessionCloseCode.ProtocolViolation, "server")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(client.Transport, SessionCloseCode.ProtocolViolation, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_SessionBufferCapClosesOverloaded()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armedCount = 0;
        connected.Server.Server.OnOpenDeadlineArmed = () =>
        {
            if (Interlocked.Increment(ref armedCount) == 6)
            {
                armed.TrySetResult();
            }
        };
        var streams = new IDuplexStream[6];
        for (var i = 0; i < streams.Length; i++)
        {
            streams[i] = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        await armed.Task.Bound().ConfigureAwait(false);
        var header = ClaimedFrame(FrameType.Message, SessionLimits.MessagePayload);
        var payload = new byte[3 * 1024 * 1024];
        // Six frames of 4 MiB are claimed and 3 MiB of each is sent: more than the session cap of 16 MiB, and no frame can
        // ever be complete, so nothing is released before the cap is met. The write that meets the close fails.
        try
        {
            foreach (var stream in streams)
            {
                await stream
                    .WriteAsync(header, CancellationToken.None)
                    .AsTask()
                    .Bound()
                    .ConfigureAwait(false);
                await stream
                    .WriteAsync(payload, CancellationToken.None)
                    .AsTask()
                    .Bound()
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The session closed under a write.
        }
        catch (WebTransportException)
        {
            // The session closed under a write.
        }

        await WaitForClose(connected.Server.Transport, SessionCloseCode.Overloaded, "server")
            .Bound()
            .ConfigureAwait(false);
        await WaitForClose(connected.Client.Transport, SessionCloseCode.Overloaded, "client")
            .Bound()
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes510_SilentStreamResetsTimeoutAndReleasesTheSlot()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.OnOpenDeadlineArmed = () => armed.TrySetResult();
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await armed.Task.Bound().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds));
        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            raw.Length == 0 && stream.PeerReset == StreamResetCode.Timeout,
            $"reset {stream.PeerReset}"
        );
        await WaitForSlotsAsync(connected.Server.Server, 0).Bound().ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes510_FullOperationCapOfSilentStreamsResetsAndAcceptsAnother()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armedCount = 0;
        connected.Server.Server.OnOpenDeadlineArmed = () =>
        {
            if (Interlocked.Increment(ref armedCount) == SessionLimits.OperationStreams)
            {
                armed.TrySetResult();
            }
        };
        var opening = new Task<IDuplexStream>[SessionLimits.OperationStreams];
        for (var i = 0; i < opening.Length; i++)
        {
            opening[i] = connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .AsTask();
        }

        var streams = await Task.WhenAll(opening).Bound().ConfigureAwait(false);
        await armed.Task.Bound().ConfigureAwait(false);
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds));
        var reads = new Task<ReadOnlyMemory<byte>>[streams.Length];
        for (var i = 0; i < streams.Length; i++)
        {
            reads[i] = streams[i].ReadAsync(CancellationToken.None).AsTask();
        }

        var raws = await Task.WhenAll(reads).Bound().ConfigureAwait(false);
        for (var i = 0; i < streams.Length; i++)
        {
            Expect.That(
                raws[i].Length == 0 && streams[i].PeerReset == StreamResetCode.Timeout,
                $"reset {streams[i].PeerReset}"
            );
        }

        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await WaitForSlotsAsync(connected.Server.Server, 0).Bound().ConfigureAwait(false);
        await RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes510_StartedFrameResetsTimeoutAtThirtySeconds()
    {
        var handler = new ReadOnceHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream.WriteAsync(Frames.Get(), CancellationToken.None).Bound().ConfigureAwait(false);
        await handler.Started.Bound().ConfigureAwait(false);
        connected.Server.FrameDeadlineArmed = () => armed.TrySetResult();
        await stream
            .WriteAsync(new byte[] { (byte)FrameType.Message, 8 }, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await armed.Task.Bound().ConfigureAwait(false);
        var reading = stream.ReadAsync(CancellationToken.None).AsTask();
        loop.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Yield();
        Expect.That(!reading.IsCompleted, "a started frame reset before 30 s");
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.StartedFrameSeconds - 10));
        var raw = await reading.Bound().ConfigureAwait(false);
        Expect.That(
            raw.Length == 0 && stream.PeerReset == StreamResetCode.Timeout,
            $"reset {stream.PeerReset}"
        );
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }

    [Test]
    public async Task HostDropsSessionsWhenTheyEnd()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var sessions = loop.AcceptAll().GetAsyncEnumerator();
        for (var i = 0; i < 32; i++)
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
        var again = loop.ConnectClientAsync();
        Expect.That(
            await NextSessionAsync(sessions).Bound().ConfigureAwait(false),
            "the host stopped"
        );
        var peer = sessions.Current;
        var peerClient = await again.Bound().ConfigureAwait(false);
        var peerClosed = false;
        try
        {
            using var handshake = new CancellationTokenSource(TestBounds.Limit);
            await peerClient.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);
            Expect.That(loop.TrackedSessions == 1, $"tracked {loop.TrackedSessions}");
            await peerClient.DisposeAsync().Bound().ConfigureAwait(false);
            peerClosed = true;
            await peer.Transport.WhenClosed.Bound().ConfigureAwait(false);
            Expect.That(loop.TrackedSessions == 0, $"tracked after close {loop.TrackedSessions}");
        }
        finally
        {
            if (!peerClosed)
            {
                await peerClient.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await peer.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    private static async Task<bool> NextSessionAsync(
        IAsyncEnumerator<WebTransportServerSession> sessions
    ) => await sessions.MoveNextAsync().AsTask().Bound().ConfigureAwait(false);

    internal static async Task WaitForSlotsAsync(SessionServer server, int count)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        while (server.OpenOperations != count)
        {
            if (bound.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Open operations stayed at {server.OpenOperations}; wanted {count}."
                );
            }

            await Task.Yield();
        }
    }

    private static async Task<(
        WebTransportClientSession Client,
        WebTransportServerSession Server
    )> ConnectAsync(Loopback loop)
    {
        var pending = loop.AcceptServerAsync();
        var client = await loop.ConnectClientAsync().Bound().ConfigureAwait(false);
        try
        {
            var server = await pending.Bound().ConfigureAwait(false);
            return (client, server);
        }
        catch
        {
            await client.DisposeAsync().Bound().ConfigureAwait(false);
            throw;
        }
    }

    private static byte[] ClaimedFrame(FrameType type, int length)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var head = buffer.GetSpan(1);
        head[0] = (byte)type;
        buffer.Advance(1);
        SessionVarint.Write(buffer, (ulong)length);
        return buffer.WrittenSpan.ToArray();
    }

    internal static async Task RoundTripAsync(WebTransportClientSession client)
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

    private static async Task<Problem> ExpectRefused(WebTransportClientSession client, string title)
    {
        var refused = new List<Problem?>(1);
        client.Client.AuthenticationRefreshFailed += refused.Add;
        InvalidOperationException? error = null;
        try
        {
            await client
                .Client.RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        Expect.That(
            error is not null && error.Message.Contains(title, StringComparison.Ordinal),
            error?.Message ?? "the refresh was accepted"
        );
        Expect.That(refused.Count == 1 && refused[0]?.Title == title, $"{refused.Count} problems");
        return refused[0] ?? throw new InvalidOperationException("the refusal carried no problem");
    }

    private static async Task WriteOrClosedAsync(WebTransportStream stream)
    {
        try
        {
            await stream
                .WriteAsync(new byte[] { 1 }, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The peer closed the session before it accepted the byte.
        }
    }

    private static async Task WaitForClose(
        IDuplexSession transport,
        SessionCloseCode code,
        string who
    )
    {
        await transport.WhenClosed.Within($"{who} close").ConfigureAwait(false);
        Expect.That(
            transport.CloseCode == code,
            $"{who} close {transport.CloseCode?.ToReason() ?? "null"}"
        );
    }

    private static async Task ExpectConnectorRefuses(
        Uri uri,
        WebTransportClientOptions transport,
        string text
    )
    {
        WebTransportClientSession? client = null;
        try
        {
            client = await WebTransportSessionConnector
                .ConnectAsync(
                    uri,
                    transport,
                    new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false },
                    static (_, _) => new ValueTask<string?>("member"),
                    [ProtocolTokens.MessagePack]
                )
                .Bound()
                .ConfigureAwait(false);
            Expect.That(false, "the connector connected");
        }
        catch (InvalidOperationException ex)
        {
            Expect.That(ex.Message.Contains(text, StringComparison.Ordinal), ex.Message);
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().Bound().ConfigureAwait(false);
            }
        }
    }
}
