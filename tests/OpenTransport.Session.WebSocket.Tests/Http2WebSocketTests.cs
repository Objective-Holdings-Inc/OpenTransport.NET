using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// RFC 8441 Extended CONNECT WebSocket over HTTP/2 on the server host (<see cref="WebSocketSessionHost"/>).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class Http2WebSocketTests
{
    [Test]
    public async Task AcceptsRfc8441ExtendedConnectOverHttp2OnlyServer()
    {
        using var probe = new SessionTelemetryProbe();
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        Expect.That(
            client.SubProtocol == ProtocolTokens.MessagePack,
            $"subprotocol {client.SubProtocol}"
        );

        await using var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);

        // Verify telemetry recorded HTTP/2.
        Expect.That(probe.Started.Count == 1, $"{probe.Started.Count} activities started");
        Expect.That(
            (string?)probe.Started[0].GetTagItem("http.version") == "2",
            $"http.version {probe.Started[0].GetTagItem("http.version")}"
        );

        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        await SendBinaryAsync(client, Frames.SocketMessage(1, Frames.Get()), cts.Token)
            .ConfigureAwait(false);
        await SendBinaryAsync(client, Frames.SocketMessage(1, Frames.End()), cts.Token)
            .ConfigureAwait(false);
        var message = await ReceiveSessionFrameAsync(client, cts.Token).ConfigureAwait(false);
        Expect.That(message.StreamId == 1, $"message stream {message.StreamId}");
        Expect.That(
            message.Frame.Type == FrameType.Message,
            $"expected MESSAGE, got {message.Frame.Type}"
        );
        var end = await ReceiveSessionFrameAsync(client, cts.Token).ConfigureAwait(false);
        Expect.That(end.StreamId == 1, $"end stream {end.StreamId}");
        Expect.That(end.Frame.Type == FrameType.End, $"expected END, got {end.Frame.Type}");

        await client
            .CloseAsync(
                WebSocketCloseCodes.ToSocket(SessionCloseCode.Done),
                SessionCloseCode.Done.ToReason(),
                cts.Token
            )
            .ConfigureAwait(false);
        await serverSession.Transport.WhenClosed.WaitAsync(cts.Token).ConfigureAwait(false);
        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.Done,
            $"server close {serverSession.Transport.CloseCode}"
        );
    }

    [Test]
    public async Task ServerCloseAuthExpiredAndImmediateDisposeDeliversExactCloseFrameOverHttp2()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        await serverSession
            .Transport.CloseAsync(SessionCloseCode.AuthExpired, cts.Token)
            .ConfigureAwait(false);
        await serverSession.DisposeAsync().ConfigureAwait(false);

        var (status, description) = await ReceiveCloseAsync(client, cts.Token)
            .ConfigureAwait(false);
        Expect.That(
            status == WebSocketCloseCodes.ToSocket(SessionCloseCode.AuthExpired),
            $"expected 4002, got {status}"
        );
        Expect.That(
            description == SessionCloseCode.AuthExpired.ToReason(),
            $"expected auth-expired, got '{description}'"
        );
    }

    [Test]
    public async Task ServerCloseUnauthenticatedAndImmediateDisposeDeliversExactCloseFrameOverHttp2()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);

        await SendBinaryAsync(client, Frames.SocketMessage(0, Frames.Hello("2.1")), cts.Token)
            .ConfigureAwait(false);
        var serverHello = await ReceiveSessionFrameAsync(client, cts.Token).ConfigureAwait(false);
        Expect.That(serverHello.Frame.Type == FrameType.Hello, $"expected HELLO");

        // Send a refused token: the server sends PROBLEM on stream 0, then closes unauthenticated (4003).
        await SendBinaryAsync(
                client,
                Frames.SocketMessage(0, Frames.Authenticate("refused")),
                cts.Token
            )
            .ConfigureAwait(false);
        var problem = await ReceiveSessionFrameAsync(client, cts.Token).ConfigureAwait(false);
        Expect.That(
            problem.Frame.Type == FrameType.Problem,
            $"expected PROBLEM, got {problem.Frame.Type}"
        );

        var (status, description) = await ReceiveCloseAsync(client, cts.Token)
            .ConfigureAwait(false);
        Expect.That(
            status == WebSocketCloseCodes.ToSocket(SessionCloseCode.Unauthenticated),
            $"expected 4003, got {status}"
        );
        Expect.That(
            description == SessionCloseCode.Unauthenticated.ToReason(),
            $"expected unauthenticated, got '{description}'"
        );
    }

    [Test]
    public async Task ServerRevokeBySubjectAndImmediateDisposeDeliversExactCloseFrameOverHttp2()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        var revoked = await host
            .Host.RevokeBySubjectAsync("s1", FixtureValidator.Issuer, cts.Token)
            .ConfigureAwait(false);
        Expect.That(revoked == 1, $"revoked {revoked}");
        await serverSession.DisposeAsync().ConfigureAwait(false);

        var (status, description) = await ReceiveCloseAsync(client, cts.Token)
            .ConfigureAwait(false);
        Expect.That(
            status == WebSocketCloseCodes.ToSocket(SessionCloseCode.AuthExpired),
            $"expected 4002, got {status}"
        );
        Expect.That(
            description == SessionCloseCode.AuthExpired.ToReason(),
            $"expected auth-expired, got '{description}'"
        );
    }

    [Test]
    public async Task RefusesMissingProtocolOverHttp2With400()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        var status = await ExpectConnectRefusedAsync(host, host.Endpoint, subProtocol: null)
            .ConfigureAwait(false);
        Expect.That(status == HttpStatusCode.BadRequest, $"expected 400, got {(int)status}");
    }

    [Test]
    public async Task RefusesDisallowedOriginOverHttp2With403()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        var status = await ExpectConnectRefusedAsync(
                host,
                host.Endpoint,
                subProtocol: ProtocolTokens.MessagePack,
                configure: opts => opts.SetRequestHeader("Origin", "https://evil.example")
            )
            .ConfigureAwait(false);
        Expect.That(status == HttpStatusCode.Forbidden, $"expected 403, got {(int)status}");
    }

    [Test]
    public async Task RefusesAuthorizationHeaderOverHttp2With400()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        var status = await ExpectConnectRefusedAsync(
                host,
                host.Endpoint,
                subProtocol: ProtocolTokens.MessagePack,
                configure: opts => opts.SetRequestHeader("Authorization", "Bearer secret")
            )
            .ConfigureAwait(false);
        Expect.That(status == HttpStatusCode.BadRequest, $"expected 400, got {(int)status}");
    }

    [Test]
    public async Task RefusesQueryStringOverHttp2With400()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        var withQuery = new Uri($"{host.Endpoint}?token=abc");
        var status = await ExpectConnectRefusedAsync(
                host,
                withQuery,
                subProtocol: ProtocolTokens.MessagePack
            )
            .ConfigureAwait(false);
        Expect.That(status == HttpStatusCode.BadRequest, $"expected 400, got {(int)status}");
    }

    [Test]
    public async Task RefusesWrongExtendedConnectProtocolOverHttp2With400()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var http = new HttpClient(handler);
        using var request = new HttpRequestMessage(
            HttpMethod.Connect,
            host.Endpoint.ToString().Replace("wss://", "https://", StringComparison.Ordinal)
        )
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Protocol = "not-websocket";
        using var cts = new CancellationTokenSource(TestBounds.Limit);
        using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"expected 400, got {(int)response.StatusCode}"
        );
        Expect.That(host.Host.ActiveSessions == 0, $"active {host.Host.ActiveSessions}");
    }

    [Test]
    public async Task PeerCloseFollowedByImmediateServerDisposeOnWhenClosedCompletesClientCloseOverHttp2()
    {
        CloseHoldingStream? held = null;
        var requestAborted = CancellationToken.None;
        await using var host = await Http2OnlyHost
            .StartAsync(onRequest: context =>
            {
                requestAborted = context.RequestAborted;
                var extendedConnect = context.Features.Get<IHttpExtendedConnectFeature>();
                if (extendedConnect is not null)
                {
                    context.Features.Set<IHttpExtendedConnectFeature>(
                        new WrappingExtendedConnectFeature(
                            extendedConnect,
                            raw =>
                            {
                                var wrapped = new CloseHoldingStream(raw);
                                held = wrapped;
                                return wrapped;
                            }
                        )
                    );
                }
            })
            .ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        Expect.That(held is not null, "HTTP/2 extended connect stream was not wrapped");

        var clientCloseTask = client.CloseAsync(
            WebSocketCloseCodes.ToSocket(SessionCloseCode.Done),
            SessionCloseCode.Done.ToReason(),
            cts.Token
        );

        try
        {
            await held!.CloseHolding.WaitAsync(cts.Token).ConfigureAwait(false);
            await serverSession.Transport.WhenClosed.WaitAsync(cts.Token).ConfigureAwait(false);

            var serverDisposeTask = serverSession.DisposeAsync().AsTask();

            Expect.That(
                !serverDisposeTask.IsCompleted,
                "server dispose completed before close ack was released"
            );
            Expect.That(
                !requestAborted.IsCancellationRequested,
                "request was aborted while close ack was held"
            );

            held.ReleaseClose();

            await clientCloseTask.WaitAsync(cts.Token).ConfigureAwait(false);
            await serverDisposeTask.WaitAsync(cts.Token).ConfigureAwait(false);
            Expect.That(
                client.State == WebSocketState.Closed,
                $"expected client Closed, got {client.State}"
            );
        }
        finally
        {
            held?.ReleaseClose();
        }
    }

    [Test]
    public async Task StuckWriteOverHttp2ResetsStreamAfter30SecondsAndFreesSlot()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await Http2OnlyHost
            .StartAsync(maxSessions: 1, timeProvider: time)
            .ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        // Wait until the server's AUTHENTICATED write releases _write so the 1 MiB write below
        // enters ArmFrameBound() synchronously before WriteAsync returns.
        var duplex = (WebSocketDuplex)serverSession.Transport;
        await BudgetTests
            .WaitUntil(() => duplex.WriteUsers == 0, "AUTHENTICATED write released _write")
            .ConfigureAwait(false);

        // Stop reading on the client and send one frame far larger than the HTTP/2 client window
        // plus Kestrel's response buffer so the write blocks on the wire with ArmFrameBound armed.
        var payload = new byte[1024 * 1024];
        var frame = FrameBytes.Encode(new SessionFrame(FrameType.Message, payload));
        var control = serverSession.Transport.Control;
        var blockedWrite = control.WriteAsync(frame, cts.Token).AsTask();
        Expect.That(!blockedWrite.IsCompleted, "1 MiB write did not block on HTTP/2 flow control");

        // Advance the session clock past the 30 s stuck-frame bound (OT-SES-943).
        var requestEnded = host.NextRequestEnd();
        time.Advance(TimeSpan.FromSeconds(30));

        await serverSession.Transport.WhenClosed.WaitAsync(cts.Token).ConfigureAwait(false);
        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.Overloaded,
            $"expected overloaded, got {serverSession.Transport.CloseCode}"
        );

        await serverSession.DisposeAsync().ConfigureAwait(false);
        await requestEnded.WaitAsync(cts.Token).ConfigureAwait(false);
        Expect.That(host.Host.ActiveSessions == 0, $"active {host.Host.ActiveSessions}");

        // Drain any buffered frames on the client until the HTTP/2 stream reset surfaces as WebSocketException.
        WebSocketException? caught = null;
        try
        {
            var drain = new byte[65536];
            while (true)
            {
                var r = await client
                    .ReceiveAsync(drain.AsMemory(), cts.Token)
                    .ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        catch (WebSocketException ex)
        {
            caught = ex;
        }

        Expect.That(
            caught is not null,
            "client did not observe WebSocketException after stuck-write reset"
        );
    }

    [Test]
    public async Task RefusesNonWebSocketHttp2RequestWith400()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var http = new HttpClient(handler);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            host.Endpoint.ToString().Replace("wss://", "https://", StringComparison.Ordinal)
        )
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var cts = new CancellationTokenSource(TestBounds.Limit);
        using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"expected 400, got {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task RefusesOverSessionCapAndTakingSessionsFalseOverHttp2With503()
    {
        await using var host = await Http2OnlyHost.StartAsync(maxSessions: 1).ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var first = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await first.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        await using var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);

        // Over maxSessions (1) -> 503.
        var overCap = await ExpectConnectRefusedAsync(
                host,
                host.Endpoint,
                subProtocol: ProtocolTokens.MessagePack
            )
            .ConfigureAwait(false);
        Expect.That(
            overCap == HttpStatusCode.ServiceUnavailable,
            $"expected 503 over cap, got {(int)overCap}"
        );

        // Release the slot and set TakingSessions = false -> still 503.
        var requestEnded = host.NextRequestEnd();
        await first
            .CloseAsync(
                WebSocketCloseCodes.ToSocket(SessionCloseCode.Done),
                SessionCloseCode.Done.ToReason(),
                cts.Token
            )
            .ConfigureAwait(false);
        await serverSession.DisposeAsync().ConfigureAwait(false);
        await requestEnded.WaitAsync(cts.Token).ConfigureAwait(false);

        host.Host.TakingSessions = false;
        var draining = await ExpectConnectRefusedAsync(
                host,
                host.Endpoint,
                subProtocol: ProtocolTokens.MessagePack
            )
            .ConfigureAwait(false);
        Expect.That(
            draining == HttpStatusCode.ServiceUnavailable,
            $"expected 503 while draining, got {(int)draining}"
        );
    }

    [Test]
    public async Task FreesSessionSlotAfterClientAbortOverHttp2()
    {
        await using var host = await Http2OnlyHost.StartAsync(maxSessions: 1).ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        Expect.That(host.Host.ActiveSessions == 1, $"active {host.Host.ActiveSessions}");

        var requestEnded = host.NextRequestEnd();
        client.Abort();
        await serverSession.Transport.WhenClosed.WaitAsync(cts.Token).ConfigureAwait(false);
        await serverSession.DisposeAsync().ConfigureAwait(false);
        await requestEnded.WaitAsync(cts.Token).ConfigureAwait(false);
        Expect.That(host.Host.ActiveSessions == 0, $"active {host.Host.ActiveSessions}");
    }

    [Test]
    public async Task AbortWithoutCloseFramePropagatesPromptlyAsWebSocketExceptionOnClientOverHttp2()
    {
        await using var host = await Http2OnlyHost.StartAsync().ConfigureAwait(false);
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        await client.ConnectAsync(host.Endpoint, invoker, cts.Token).ConfigureAwait(false);
        await using var serverSession = await host.AcceptOneAsync(cts.Token).ConfigureAwait(false);
        await AuthenticateAsync(client, "member", cts.Token).ConfigureAwait(false);

        var receiveTask = client.ReceiveAsync(new byte[1024].AsMemory(), cts.Token).AsTask();
        ((WebSocketDuplex)serverSession.Transport).Wire.Abort();

        WebSocketException? caught = null;
        try
        {
            await receiveTask.WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            caught = ex;
        }

        Expect.That(
            caught is not null,
            "client ReceiveAsync did not fail with WebSocketException on server abort"
        );
    }

    [Test]
    public async Task AbortWithoutCloseFramePropagatesPromptlyAsWebSocketExceptionOnClientOverHttp11()
    {
        // The loopback's clocks are manual and never advanced: no deadline ends the connection.
        await using var loopback = await Loopback.StartAsync().ConfigureAwait(false);
        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol(ProtocolTokens.MessagePack);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        var accept = loopback.AcceptServerAsync();
        await client.ConnectAsync(loopback.Target("/desk-ws"), cts.Token).ConfigureAwait(false);
        await using var serverSession = await accept
            .WaitAsync(TestBounds.Limit, cts.Token)
            .ConfigureAwait(false);

        var receiveTask = client.ReceiveAsync(new byte[1024].AsMemory(), cts.Token).AsTask();
        ((WebSocketDuplex)serverSession.Transport).Wire.Abort();

        WebSocketException? caught = null;
        try
        {
            await receiveTask.WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            caught = ex;
        }

        Expect.That(
            caught is not null,
            "client ReceiveAsync did not fail with WebSocketException on server abort"
        );
    }

    [Test]
    public async Task DetachAbortWaitsForInFlightAbortAndPreventsSubsequentAbortCallback()
    {
        using var cts = new CancellationTokenSource(TestBounds.Limit);
        var abortEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var releaseAbort = new ManualResetEventSlim();
        var abortCalls = 0;

        using var raw = new MemoryStream();
        await using var wire = WebSocketWire.Create(
            raw,
            isServer: true,
            ProtocolTokens.MessagePack,
            owner: null,
            abort: () =>
            {
                Interlocked.Increment(ref abortCalls);
                abortEntered.TrySetResult();
                releaseAbort.Wait(cts.Token);
            }
        );

        try
        {
            var abortTask = Task.Run(wire.Abort);
            await abortEntered.Task.WaitAsync(cts.Token).ConfigureAwait(false);

            var detachStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var detachTask = Task.Run(() =>
            {
                detachStarted.TrySetResult();
                wire.DetachAbort();
            });
            await detachStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

            Expect.That(
                !detachTask.IsCompleted,
                "DetachAbort completed while Abort callback was still running"
            );

            releaseAbort.Set();
            await abortTask.WaitAsync(cts.Token).ConfigureAwait(false);
            await detachTask.WaitAsync(cts.Token).ConfigureAwait(false);

            wire.Abort();
            Expect.That(
                Volatile.Read(ref abortCalls) == 1,
                $"expected 1 abort call, got {Volatile.Read(ref abortCalls)}"
            );
        }
        finally
        {
            releaseAbort.Set();
        }

        var detachedCalls = 0;
        using var detachedRaw = new MemoryStream();
        await using var detachedWire = WebSocketWire.Create(
            detachedRaw,
            isServer: true,
            ProtocolTokens.MessagePack,
            owner: null,
            abort: () => Interlocked.Increment(ref detachedCalls)
        );
        detachedWire.DetachAbort();
        detachedWire.Abort();
        Expect.That(
            Volatile.Read(ref detachedCalls) == 0,
            $"expected 0 abort calls after detach, got {Volatile.Read(ref detachedCalls)}"
        );
    }

    private static ClientWebSocket CreateHttp2Client(string? subProtocol)
    {
        var client = new ClientWebSocket();
        client.Options.HttpVersion = HttpVersion.Version20;
        client.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        client.Options.CollectHttpResponseDetails = true;
        if (subProtocol is not null)
        {
            client.Options.AddSubProtocol(subProtocol);
        }

        return client;
    }

    private static async Task<HttpStatusCode> ExpectConnectRefusedAsync(
        Http2OnlyHost host,
        Uri uri,
        string? subProtocol,
        Action<ClientWebSocketOptions>? configure = null
    )
    {
        using var handler = CreatePinnedHandler(host.Certificate);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = CreateHttp2Client(subProtocol);
        configure?.Invoke(client.Options);

        using var cts = new CancellationTokenSource(TestBounds.Limit);
        WebSocketException? caught = null;
        try
        {
            await client.ConnectAsync(uri, invoker, cts.Token).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            caught = ex;
        }

        Expect.That(caught is not null, "connect was not refused");
        return client.HttpStatusCode;
    }

    private static async Task AuthenticateAsync(
        ClientWebSocket client,
        string token,
        CancellationToken cancellationToken
    )
    {
        await SendBinaryAsync(
                client,
                Frames.SocketMessage(0, Frames.Hello("2.1")),
                cancellationToken
            )
            .ConfigureAwait(false);
        var serverHello = await ReceiveSessionFrameAsync(client, cancellationToken)
            .ConfigureAwait(false);
        Expect.That(serverHello.StreamId == 0, $"server hello stream {serverHello.StreamId}");
        Expect.That(
            serverHello.Frame.Type == FrameType.Hello,
            $"expected HELLO, got {serverHello.Frame.Type}"
        );

        await SendBinaryAsync(
                client,
                Frames.SocketMessage(0, Frames.Authenticate(token)),
                cancellationToken
            )
            .ConfigureAwait(false);
        var authenticated = await ReceiveSessionFrameAsync(client, cancellationToken)
            .ConfigureAwait(false);
        Expect.That(
            authenticated.Frame.Type == FrameType.Authenticated,
            $"expected AUTHENTICATED, got {authenticated.Frame.Type}"
        );
    }

    private static async Task<(
        WebSocketCloseStatus? Status,
        string? Description
    )> ReceiveCloseAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        var result = await client
            .ReceiveAsync(buffer.AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        Expect.That(
            result.MessageType == WebSocketMessageType.Close,
            $"expected Close frame, got {result.MessageType}"
        );
        return (client.CloseStatus, client.CloseStatusDescription);
    }

    private static SocketsHttpHandler CreatePinnedHandler(X509Certificate2 expected)
    {
        var expectedHash = expected.GetCertHash(HashAlgorithmName.SHA256);
        return new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is X509Certificate2 peer
                    && CryptographicOperations.FixedTimeEquals(
                        peer.GetCertHash(HashAlgorithmName.SHA256),
                        expectedHash
                    ),
            },
        };
    }

    private static ValueTask SendBinaryAsync(
        ClientWebSocket socket,
        byte[] payload,
        CancellationToken cancellationToken
    ) =>
        socket.SendAsync(
            payload.AsMemory(),
            WebSocketMessageType.Binary,
            endOfMessage: true,
            cancellationToken
        );

    private static async Task<(ulong StreamId, SessionFrame Frame)> ReceiveSessionFrameAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken
    )
    {
        var buffer = new byte[4096];
        var result = await socket
            .ReceiveAsync(buffer.AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        Expect.That(
            result.MessageType == WebSocketMessageType.Binary && result.EndOfMessage,
            $"unexpected receive {result.MessageType} end={result.EndOfMessage}"
        );
        var reason = WebsocketMessage.TryRead(
            buffer.AsSpan(0, result.Count),
            SessionLimits.MessagePayload,
            out var streamId,
            out var frame
        );
        Expect.That(
            reason == FrameReason.None && frame is not null,
            $"failed to decode websocket session frame: {reason}"
        );
        return (streamId, frame!);
    }

    private sealed class Http2OnlyHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly WebSocketSessionHost _host;

        private Http2OnlyHost(
            WebApplication app,
            WebSocketSessionHost host,
            X509Certificate2 certificate,
            Uri endpoint
        )
        {
            _app = app;
            _host = host;
            Certificate = certificate;
            Endpoint = endpoint;
        }

        internal X509Certificate2 Certificate { get; }

        internal Uri Endpoint { get; }

        internal WebSocketSessionHost Host => _host;

        internal Task NextRequestEnd()
        {
            var ended = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            _host.AfterRequestEnded = () =>
            {
                _host.AfterRequestEnded = null;
                ended.TrySetResult();
            };
            return ended.Task;
        }

        internal static async Task<Http2OnlyHost> StartAsync(
            int maxSessions = 16,
            TimeProvider? timeProvider = null,
            Action<HttpContext>? onRequest = null
        )
        {
            var certificate = CreateLoopbackCertificate();
            WebApplication? app = null;
            WebSocketSessionHost? host = null;
            try
            {
                var builder = WebApplication.CreateBuilder(
                    new WebApplicationOptions
                    {
                        ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                        EnvironmentName = "Development",
                        ContentRootPath = AppContext.BaseDirectory,
                    }
                );
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel(kestrel =>
                    kestrel.Listen(
                        IPAddress.Loopback,
                        0,
                        listen =>
                        {
                            listen.Protocols = HttpProtocols.Http2;
                            listen.UseHttps(certificate);
                        }
                    )
                );
                app = builder.Build();
                app.UseWebSockets();
                if (onRequest is not null)
                {
                    app.Use(
                        (context, next) =>
                        {
                            onRequest(context);
                            return next(context);
                        }
                    );
                }

                var options = new SessionOptions
                {
                    TimeProvider = timeProvider ?? TimeProvider.System,
                };

                host = app.MapOpenTransportWebSocket(
                    "desk",
                    ["https://app.example"],
                    options,
                    new FixtureValidator(),
                    new DeskCatalog(),
                    maxSessions,
                    new ItemHandler()
                );
                await app.StartAsync().ConfigureAwait(false);
                var bound = app
                    .Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!;
                var address = new Uri(bound.Addresses.First());
                return new Http2OnlyHost(
                    app,
                    host,
                    certificate,
                    new Uri($"wss://127.0.0.1:{address.Port}/desk-ws")
                );
            }
            catch
            {
                if (host is not null)
                {
                    await host.DisposeAsync().ConfigureAwait(false);
                }

                if (app is not null)
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }

                certificate.Dispose();
                throw;
            }
        }

        internal async Task<WebSocketServerSession> AcceptOneAsync(
            CancellationToken cancellationToken
        )
        {
            await foreach (
                var session in _host.AcceptAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                return session;
            }

            throw new InvalidOperationException("Host stopped without yielding a session.");
        }

        public async ValueTask DisposeAsync()
        {
            await _host.DisposeAsync().ConfigureAwait(false);
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
            Certificate.Dispose();
        }

        private static X509Certificate2 CreateLoopbackCertificate()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var distinguished = new X500DistinguishedNameBuilder();
            distinguished.AddCommonName("127.0.0.1");
            var request = new CertificateRequest(
                distinguished.Build(),
                key,
                HashAlgorithmName.SHA256
            );
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false)
            );
            using var issued = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddDays(1)
            );
            var pfx = issued.Export(X509ContentType.Pfx);
            return X509CertificateLoader.LoadPkcs12(
                pfx,
                ReadOnlySpan<char>.Empty,
                X509KeyStorageFlags.Exportable
            );
        }
    }

    private sealed class WrappingExtendedConnectFeature : IHttpExtendedConnectFeature
    {
        private readonly IHttpExtendedConnectFeature _inner;
        private readonly Func<Stream, Stream> _wrap;

        internal WrappingExtendedConnectFeature(
            IHttpExtendedConnectFeature inner,
            Func<Stream, Stream> wrap
        )
        {
            _inner = inner;
            _wrap = wrap;
        }

        public bool IsExtendedConnect => _inner.IsExtendedConnect;

        public string? Protocol => _inner.Protocol;

        public async ValueTask<Stream> AcceptAsync()
        {
            var stream = await _inner.AcceptAsync().ConfigureAwait(false);
            return _wrap(stream);
        }
    }

    private sealed class CloseHoldingStream : Stream
    {
        private const byte CloseFinal = 0x88;
        private readonly Stream _inner;
        private readonly TaskCompletionSource _closeHolding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _closeReleased = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _closeStarts;

        internal CloseHoldingStream(Stream inner)
        {
            _inner = inner;
        }

        internal Task CloseHolding => _closeHolding.Task;

        internal void ReleaseClose() => _closeReleased.TrySetResult();

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (
                buffer.Length > 0
                && buffer.Span[0] == CloseFinal
                && Interlocked.Increment(ref _closeStarts) == 1
            )
            {
                _closeHolding.TrySetResult();
                await _closeReleased.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => _inner.ReadAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);

        public override void Write(byte[] buffer, int offset, int count) =>
            _inner.Write(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closeReleased.TrySetCanceled();
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
