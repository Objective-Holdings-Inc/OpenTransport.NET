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
/// OT-SES-930. A server that does not drain <c>AcceptStreamsAsync</c> fills the accept channel; the
/// receive loop must not wait on it, so the next <c>OPEN</c> closes the session <c>overloaded</c>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AcceptBackpressureTests
{
    private const string Path = "/paused-ws";

    private const int AcceptCapacity = SessionLimits.OperationStreams + 2;

    [Test]
    public async Task OtSes930_FullAcceptChannelClosesOverloadedAndTheReceiveLoopRuns()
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

        // A control frame behind the last accepted OPEN is read, so the full channel stalls nothing.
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
            "the control frame behind a full accept channel was not read"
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
                        .AcceptAsync(
                            context,
                            ProtocolTokens.MessagePack,
                            TimeSpan.FromSeconds(SessionLimits.WebSocketPingIntervalSeconds)
                        )
                        .ConfigureAwait(false);
                    var duplex = WebSocketDuplex.ForServer(
                        wire,
                        SessionCodecKind.MessagePack,
                        TimeProvider.System,
                        TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                        TimeProvider.System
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
