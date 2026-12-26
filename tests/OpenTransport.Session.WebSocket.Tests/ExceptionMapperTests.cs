using System;
using System.Buffers;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class ExceptionMapperTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task DiExceptionMapperFallback_MapsDeclared409AndCollapses408To500()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var return408 = false;
        var mapper = new ScriptableMapper(
            (_, _, _) =>
                return408
                    ? new ValueTask<Problem?>(
                        new Problem(
                            "disallowed",
                            [],
                            408,
                            "timeout",
                            "https://app.example/problems/408"
                        )
                    )
                    : new ValueTask<Problem?>(
                        new Problem(
                            "conflict",
                            [],
                            409,
                            "conflict",
                            "https://app.example/problems/conflict"
                        )
                    )
        );

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IOpenTransportExceptionMapper>(mapper);
        var app = builder.Build();
        app.UseWebSockets();
        var catalog = new MapperCatalog();
        var host = app.MapOpenTransportWebSocket(
            "desk",
            ["https://app.example"],
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            catalog,
            8,
            new ThrowingHandler()
        );
        await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
        try
        {
            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            var port = new Uri(addresses.Addresses.First()).Port;
            var accept = AcceptOneAsync(host);
            var client = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri($"ws://127.0.0.1:{port}/desk-ws"),
                    new SessionClientOptions
                    {
                        TimeProvider = time,
                        CatalogVersion = catalog.Version,
                        EnableAutoRefresh = false,
                    },
                    new NamedTokens("member").Provide,
                    [ProtocolTokens.Json]
                )
                .Bound()
                .ConfigureAwait(false);
            await using (client)
            await using (var server = await accept.Bound().ConfigureAwait(false))
            {
                using var cts = new CancellationTokenSource(TestBounds.Limit);
                await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);

                var mapped = await CallProblemAsync(client.Client, MapperCatalog.OpKey)
                    .ConfigureAwait(false);
                Expect.That(
                    mapped.Status == 409 && mapped.Title == "conflict",
                    $"DI mapped status={mapped.Status} title={mapped.Title}"
                );

                return408 = true;
                var collapsed = await CallProblemAsync(client.Client, MapperCatalog.OpKey)
                    .ConfigureAwait(false);
                Expect.That(
                    collapsed.Status == 500
                        && collapsed.Title == "internal-error"
                        && collapsed.Detail is null,
                    $"408 collapsed status={collapsed.Status} title={collapsed.Title}"
                );
            }
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WebSocketServerSession> AcceptOneAsync(WebSocketSessionHost host)
    {
        await foreach (var session in host.AcceptAsync().ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("No session accepted.");
    }

    private static async Task<Problem> CallProblemAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        var bytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            bytes.Span,
            SessionTransportKind.WebSocket,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
    }

    private sealed class MapperCatalog : IOperationCatalog
    {
        internal const string OpKey = "v1/items/throw";

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            if (string.Equals(key, OpKey, StringComparison.Ordinal))
            {
                operation = new OperationDescriptor(
                    OpKey,
                    CallShape.Unary,
                    [],
                    ["member"],
                    problems: [409]
                );
                return true;
            }

            operation = null;
            return false;
        }
    }

    private sealed class ThrowingHandler : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => ValueTask.FromException(new InvalidOperationException("ws-boom"));
    }

    private sealed class ScriptableMapper(
        Func<Exception, CallContext, CancellationToken, ValueTask<Problem?>> map
    ) : IOpenTransportExceptionMapper
    {
        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        ) => map(exception, context, cancellationToken);
    }
}
