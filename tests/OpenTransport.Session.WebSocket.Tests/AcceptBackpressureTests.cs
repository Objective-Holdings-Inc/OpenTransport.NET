// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OT-SES-930. A server that does not drain <c>AcceptStreamsAsync</c> fills the accept queue; the
/// receive loop must not wait on it, so the next <c>OPEN</c> closes the session <c>overloaded</c>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AcceptBackpressureTests
{
    private const string Path = "/paused-ws";

    private const int AcceptCapacity = SessionLimits.OperationStreams + 2;

    [Test]
    public async Task OtSes930_FullAcceptQueueClosesOverloadedAndTheReceiveLoopRuns()
    {
        await using var host = await PausedAcceptHost.StartAsync().ConfigureAwait(false);
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(host.Port, Path)
            .ConfigureAwait(false);
        var server = await host.Session.Bound().ConfigureAwait(false);
        for (ulong id = 1; id <= AcceptCapacity; id++)
        {
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(id, Frames.Get()),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        // A control frame behind the last accepted OPEN is read, so the full queue stalls nothing.
        var hello = Frames.Hello("2.1");
        await raw.SendBinaryAsync(Frames.SocketMessage(0, hello), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var control = await server
            .Control.ReadAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            control.Span.SequenceEqual(hello),
            "the control frame behind a full accept queue was not read"
        );
        Expect.That(server.CloseCode is null, $"closed at capacity {server.CloseCode}");

        await raw.SendBinaryAsync(
                Frames.SocketMessage(AcceptCapacity + 1, Frames.Get()),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        var close = await raw.ReceiveCloseAsync(CancellationToken.None)
            .Within("overloaded close frame")
            .ConfigureAwait(false);
        Expect.That(
            close.Code == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.Overloaded),
            $"close code {close.Code}"
        );
        await LoopbackTests
            .WaitForClose(server, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes930_AStreamThePeerResetsLeavesTheAcceptQueueAtOnce()
    {
        await using var host = await PausedAcceptHost.StartAsync().ConfigureAwait(false);
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(host.Port, Path)
            .ConfigureAwait(false);
        var server = await host.Session.Bound().ConfigureAwait(false);
        var before = server.BufferedBytes;

        // Three times the queue's room, none of it accepted: each OPEN is reset before the next, so one waits at most.
        const ulong Resets = 3 * AcceptCapacity;
        for (ulong id = 1; id <= Resets; id++)
        {
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(id, Frames.Get()),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(id, Frames.Reset(StreamResetCode.Cancel)),
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            var answer = await raw.ReceiveBinaryAsync(CancellationToken.None)
                .Within($"the answer to the reset of stream {id}")
                .ConfigureAwait(false);
            Expect.That(
                answer.Length > 1 && answer[^1] == (byte)StreamResetCode.Cancel,
                $"stream {id} was not answered with a reset"
            );
        }

        Expect.That(server.CloseCode is null, $"closed {server.CloseCode}");

        // What is accepted now is the one stream that was not reset.
        await raw.SendBinaryAsync(
                Frames.SocketMessage(Resets + 1, Frames.Get()),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);
        await using var accepted = server
            .AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator();
        Expect.That(
            await accepted.MoveNextAsync().AsTask().Bound().ConfigureAwait(false),
            "no stream was accepted"
        );
        Expect.That(
            ((WebSocketDuplex.WebSocketMuxStream)accepted.Current).Id == Resets + 1,
            "a stream the peer had reset was accepted"
        );

        // The budget is read only here, after the accept. The server reads the peer's frames in order, and each RESET's
        // answer, its budget charge released after the write, is finished before the next frame is read. So once the
        // last stream is accepted every earlier reset is settled, and the only charge left is the accepted stream's queued
        // frame. Reading it right after a reset's answer raced that release.
        Expect.That(
            server.BufferedBytes == before + SessionLimits.HeldFrameCharge(Frames.Get()),
            $"budget {server.BufferedBytes}, expected baseline {before} plus the accepted stream's frame"
        );
    }

    /// <summary>
    /// A control stream whose queued bytes pass the 16 KiB control cap closes the session
    /// <c>overloaded</c> and sends no <c>RESET</c> on stream 0. OT-SES-202: a control-stream fault
    /// closes the session and the control stream is never reset alone. OT-SES-930: the caps that
    /// close <c>overloaded</c>. The spec does not yet state the control-queue cap or its close code;
    /// that is tracked in https://github.com/Objective-Holdings-Inc/OpenTransport-archive/issues/58.
    /// </summary>
    [Test]
    public async Task ControlByteCap_ClosesOverloadedWithoutResetOnStreamZero()
    {
        await using var host = await PausedAcceptHost.StartAsync().ConfigureAwait(false);
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(host.Port, Path)
            .ConfigureAwait(false);
        var server = await host.Session.Bound().ConfigureAwait(false);
        var before = server.BufferedBytes;

        // A zero-filled HELLO payload: it is never parsed, because the frame is queued unread.
        var payload = new byte[SessionLimits.ControlPayload * 3 / 4];
        var frame = FrameBytes.Encode(new SessionFrame(FrameType.Hello, payload));
        Expect.That(
            frame.Length <= SessionLimits.ControlPayload + 8
                && 2 * frame.Length > SessionLimits.ControlPayload,
            "one control frame fits the cap and two do not"
        );

        // Nobody reads Control, so the first frame stays queued and the second passes the byte cap.
        for (var i = 0; i < 2; i++)
        {
            await raw.SendBinaryAsync(Frames.SocketMessage(0, frame), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
        }

        var (messages, close) = await raw.ReceiveToCloseAsync(CancellationToken.None)
            .Within("overloaded close frame")
            .ConfigureAwait(false);
        Expect.That(
            close.Code == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.Overloaded),
            $"close code {close.Code}"
        );
        // Guards a "RESET, then close" regression. A cap branch that only sends RESET never closes,
        // so it already fails above by timeout.
        foreach (var message in messages)
        {
            Expect.That(
                !IsFrameOnStreamZero(message, FrameType.Reset),
                "the byte cap sent RESET on stream 0"
            );
        }

        await LoopbackTests
            .WaitForClose(server, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);

        // The server releases the stream-0 budget before it closes, so the budget is settled here.
        // This proves no leak and no double release after the close; it does not prove that the cap
        // branch itself releases, because the close path releases the queued bytes as well.
        Expect.That(
            server.BufferedBytes == before,
            $"budget {server.BufferedBytes} after close, baseline {before}"
        );
    }

    private static bool IsFrameOnStreamZero(byte[] message, FrameType type) =>
        message.Length > 1 && message[0] == 0 && Frames.Read(message.AsMemory(1)).Type == type;

    /// <summary>One Kestrel host whose WebSocket endpoint serves a duplex that nobody accepts streams from.</summary>
    private sealed class PausedAcceptHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource<WebSocketDuplex> _session;

        private PausedAcceptHost(
            WebApplication app,
            int port,
            TaskCompletionSource<WebSocketDuplex> session
        )
        {
            _app = app;
            Port = port;
            _session = session;
        }

        internal int Port { get; }

        internal Task<WebSocketDuplex> Session => _session.Task;

        internal static async Task<PausedAcceptHost> StartAsync()
        {
            var session = new TaskCompletionSource<WebSocketDuplex>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions
                {
                    ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                    EnvironmentName = "Development",
                    ContentRootPath = AppContext.BaseDirectory,
                }
            );
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.Map(
                Path,
                async context =>
                {
                    var wire = await WebSocketWire
                        .AcceptAsync(context, ProtocolTokens.MessagePack)
                        .ConfigureAwait(false);
                    var duplex = WebSocketDuplex.ForServer(
                        wire,
                        SessionCodecKind.MessagePack,
                        TimeProvider.System,
                        TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                        TimeProvider.System,
                        TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalSeconds),
                        SessionLimits.SessionBufferedBytes
                    );
                    session.TrySetResult(duplex);
                    await duplex.WhenClosed.ConfigureAwait(false);
                    await duplex.DisposeAsync().ConfigureAwait(false);
                }
            );
            try
            {
                await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>();
            if (addresses is null || addresses.Addresses.Count == 0)
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Kestrel bound no address.");
            }

            return new PausedAcceptHost(app, new Uri(addresses.Addresses.First()).Port, session);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync().Within("kestrel stop").ConfigureAwait(false);
            await _app.DisposeAsync().Within("kestrel dispose").ConfigureAwait(false);
        }
    }
}
