// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>The ends of a call as a real server and its client see them (OT-SES-824).</summary>
internal sealed partial class RestExpiryTests
{
    [Test]
    public async Task OverHttp2AnEndedStreamTheClientDoesNotTakeIsResetAtTheDeadline()
    {
        var rig = new Rig();
        var completed = Signal();
        var app = await rig.ListenAsync(
                HttpProtocols.Http2,
                use: app => app.Use(SignalCompletion(completed))
            )
            .ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = await Http2Peer
            .ConnectAsync(Rig.Address(app), initialWindow: 0)
            .ConfigureAwait(false);
        rig.Items.Writer.TryWrite(1);
        await client.WatchAsync("member").ConfigureAwait(false);
        await client.ReadUntilAsync(Http2Peer.Headers).ConfigureAwait(false);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await completed.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        var data = await client.ReadUntilAsync(Http2Peer.ResetStream).ConfigureAwait(false);
        Expect.That(data == 0, "DATA " + data);
    }

    [Test]
    public async Task OverHttp2AClientThatTookTheEndIsNotDisturbedByTheReset()
    {
        var rig = new Rig();
        var app = await rig.ListenAsync(HttpProtocols.Http2).ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        for (var i = 0; i < 2; i++)
        {
            rig.Items.Writer.TryWrite(1);
            using var request = Rig.WatchRequest("member");
            request.Version = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(Patience)
                .ConfigureAwait(false);
            await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
            var body = await response
                .Content.ReadAsByteArrayAsync()
                .WaitAsync(Patience)
                .ConfigureAwait(false);
            ExpectFrames(body, 1);
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    [Arguments("v1/watch")]
    [Arguments("v1/items")]
    public async Task OverHttp11TheConnectionOfAnEndedCallIsNotOfferedAgain(string path)
    {
        var rig = new Rig();
        var app = await rig.ListenAsync(path: path).ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        rig.Items.Writer.TryWrite(1);
        using var request =
            path == "v1/watch" ? Rig.WatchRequest("member") : Rig.GetRequest("member");
        var sending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await (path == "v1/watch" ? rig.Waiting : rig.Entered)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        using var response = await sending.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(response.Headers.ConnectionClose == true, "the connection is offered again");
        _ = await response.Content.ReadAsByteArrayAsync().WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task AnAbandonedHandlerKeepsItsScopedServicesUntilItReturns()
    {
        var rig = new Rig(ignoresCancellation: true);
        var app = await rig.ListenAsync(
                path: "v1/scoped",
                services: services => services.AddScoped<Scoped>()
            )
            .ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        using var request = Rig.GetRequest("member", "/v1/scoped");
        var sending = client.SendAsync(request);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        using var response = await sending.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(response.StatusCode == HttpStatusCode.Unauthorized, "status");
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Return();
        var disposedUnderTheHandler = await rig
            .ScopeDisposedUnderHandler.WaitAsync(Patience)
            .ConfigureAwait(false);
        Expect.That(!disposedUnderTheHandler, "the scope was disposed under the handler");
    }

    [Test]
    public async Task OverARequestTimeoutTheEndOfTheCredentialIsStill401()
    {
        var rig = new Rig(ignoresCancellation: true);
        var timedOut = Signal();
        var app = await rig.ListenAsync(
                path: "v1/items",
                services: services =>
                    services.AddRequestTimeouts(options =>
                        options.DefaultPolicy = new RequestTimeoutPolicy
                        {
                            Timeout = TimeSpan.FromMilliseconds(500),
                        }
                    ),
                use: app =>
                {
                    app.UseRouting();
                    app.UseRequestTimeouts();
                    app.Use(
                        async (context, next) =>
                        {
                            await using var registration = context.RequestAborted.Register(() =>
                                timedOut.TrySetResult()
                            );
                            await next(context).ConfigureAwait(false);
                        }
                    );
                }
            )
            .ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        using var request = Rig.GetRequest("member");
        var sending = client.SendAsync(request);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await timedOut.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Return();
        using var response = await sending.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.Unauthorized,
            "status " + response.StatusCode
        );
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
    }

    // The client is still there: the timeout's middleware answers only when the cancellation reaches it.
    [Test]
    public async Task ARequestTimeoutDuringValidationIsAnswered504()
    {
        var rig = new Rig();
        var app = await rig.ListenAsync(
                path: "v1/items",
                services: services =>
                    services.AddRequestTimeouts(options =>
                        options.DefaultPolicy = new RequestTimeoutPolicy
                        {
                            Timeout = TimeSpan.FromMilliseconds(500),
                        }
                    ),
                use: app =>
                {
                    app.UseRouting();
                    app.UseRequestTimeouts();
                }
            )
            .ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        using var request = Rig.GetRequest("deaf");
        using var response = await client
            .SendAsync(request)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.GatewayTimeout,
            "status " + response.StatusCode
        );
        Expect.That(rig.ValidationToken.IsCancellationRequested, "not cancelled");
        rig.Validate();
        await rig.ValidatorReturned.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Calls == 0, "handler ran");
    }

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Func<HttpContext, RequestDelegate, Task> SignalCompletion(
        TaskCompletionSource completed
    ) =>
        (context, next) =>
        {
            context.Features.Set<IHttpResponseBodyFeature>(
                new SignallingBody(
                    context.Features.GetRequiredFeature<IHttpResponseBodyFeature>(),
                    completed
                )
            );
            return next(context);
        };

    [SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "The test's service container creates it."
    )]
    private sealed class Scoped : IDisposable
    {
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class SignallingBody(
        IHttpResponseBodyFeature inner,
        TaskCompletionSource completed
    ) : IHttpResponseBodyFeature
    {
        public Stream Stream => inner.Stream;

        public PipeWriter Writer => inner.Writer;

        public async Task CompleteAsync()
        {
            await inner.CompleteAsync().ConfigureAwait(false);
            completed.TrySetResult();
        }

        public void DisableBuffering() => inner.DisableBuffering();

        public Task SendFileAsync(
            string path,
            long offset,
            long? count,
            CancellationToken cancellationToken = default
        ) => inner.SendFileAsync(path, offset, count, cancellationToken);

        public Task StartAsync(CancellationToken cancellationToken = default) =>
            inner.StartAsync(cancellationToken);
    }

    /// <summary>An HTTP/2 client over a socket (prior knowledge) that sets its own flow-control window.</summary>
    private sealed class Http2Peer : IDisposable
    {
        internal const byte Headers = 1;
        internal const byte ResetStream = 3;
        private const byte Data = 0;
        private const byte Settings = 4;
        private readonly TcpClient _tcp = new();
        private NetworkStream _stream = null!;

        internal static async Task<Http2Peer> ConnectAsync(Uri address, int initialWindow)
        {
            var peer = new Http2Peer();
            await peer._tcp.ConnectAsync(IPAddress.Loopback, address.Port).ConfigureAwait(false);
            peer._stream = peer._tcp.GetStream();
            await peer
                ._stream.WriteAsync("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray())
                .ConfigureAwait(false);
            var setting = new byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(setting, 4);
            BinaryPrimitives.WriteInt32BigEndian(setting.AsSpan(2), initialWindow);
            await peer.SendAsync(Settings, 0, 0, setting).ConfigureAwait(false);
            return peer;
        }

        internal async Task WatchAsync(string token)
        {
            var block = new MemoryStream();
            Field(":method", "POST");
            Field(":scheme", "http");
            Field(":path", "/v1/watch");
            Field(":authority", "localhost");
            Field("content-type", "application/json");
            Field("accept", "application/vnd.opentransport.json-frames");
            Field("authorization", "Bearer " + token);
            await SendAsync(Headers, 0x4, 1, block.ToArray()).ConfigureAwait(false);
            await SendAsync(Data, 0x1, 1, "{}"u8.ToArray()).ConfigureAwait(false);

            // A literal field without indexing, neither string Huffman coded; each is shorter than 127 bytes.
            void Field(string name, string value)
            {
                block.WriteByte(0);
                block.WriteByte((byte)name.Length);
                block.Write(Encoding.ASCII.GetBytes(name));
                block.WriteByte((byte)value.Length);
                block.Write(Encoding.ASCII.GetBytes(value));
            }
        }

        /// <summary>Reads to a frame of <paramref name="type"/> on stream 1, counting the DATA bytes before it.</summary>
        internal async Task<int> ReadUntilAsync(byte type)
        {
            using var patience = new CancellationTokenSource(Patience);
            var data = 0;
            var head = new byte[9];
            while (true)
            {
                await _stream.ReadExactlyAsync(head, patience.Token).ConfigureAwait(false);
                var payload = new byte[(head[0] << 16) | (head[1] << 8) | head[2]];
                await _stream.ReadExactlyAsync(payload, patience.Token).ConfigureAwait(false);
                var stream = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(5)) & int.MaxValue;
                if (head[3] == Settings && (head[4] & 1) == 0)
                {
                    await SendAsync(Settings, 1, 0, []).ConfigureAwait(false);
                }

                if (stream != 1)
                {
                    continue;
                }

                if (head[3] == type)
                {
                    return data;
                }

                if (head[3] == Data)
                {
                    data += payload.Length;
                }
            }
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _tcp.Dispose();
        }

        private async Task SendAsync(byte type, byte flags, int stream, byte[] payload)
        {
            var frame = new byte[9 + payload.Length];
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)payload.Length;
            frame[3] = type;
            frame[4] = flags;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), stream);
            payload.CopyTo(frame, 9);
            await _stream.WriteAsync(frame).ConfigureAwait(false);
        }
    }
}
