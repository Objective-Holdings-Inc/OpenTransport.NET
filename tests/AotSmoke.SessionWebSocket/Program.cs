// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.WebSocket;

// Roots the binding for Native AOT. A bad target throws before any socket is opened, and a
// null validator throws before a session is accepted. Exit 0 means those entry points were linked.
var options = new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false };

try
{
    var builder = WebApplication.CreateBuilder();
    var app = builder.Build();
    _ = app.MapOpenTransportWebSocket(
        "desk",
        [],
        new OpenTransport.Session.SessionOptions(),
        null!,
        null!,
        maxSessions: 1
    );
    _ = app.MapOpenTransportWebSocket(
        "desk",
        [],
        new OpenTransport.Session.SessionOptions(),
        null!,
        null!,
        maxSessions: 1,
        static () => throw new InvalidOperationException()
    );
    return 1;
}
catch (ArgumentNullException)
{
    // The host entry point is in the binary.
}

try
{
    await WebSocketSessionConnector
        .ConnectAsync(
            new Uri("http://127.0.0.1/desk-ws"),
            options,
            static (_, _) => new ValueTask<string>("member"),
            ["opentransport.1.msgpack"]
        )
        .ConfigureAwait(false);
    return 1;
}
catch (InvalidOperationException)
{
    // The connector is in the binary.
}

// One live call per reporting path, so the published binary runs the mapper, the
// WireEncodeException and the WebSocketLog events 1 to 4: unhandled exception, mapper failed,
// collapsed result and downgraded problem.
var live = WebApplication.CreateBuilder();
live.WebHost.UseUrls("http://127.0.0.1:0");
using var probe = new EventProbe("OpenTransport.Session.WebSocket");
live.Logging.AddProvider(probe);
var liveApp = live.Build();
liveApp.UseWebSockets();
var host = liveApp.MapOpenTransportWebSocket(
    "smoke",
    ["https://app.example"],
    new OpenTransport.Session.SessionOptions { ExceptionMapper = new SmokeMapper() },
    new SmokeValidator(),
    new SmokeCatalog(),
    maxSessions: 1,
    new SmokeHandler()
);
await liveApp.StartAsync().ConfigureAwait(false);
try
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var accept = AcceptOneAsync(host, stop.Token);
    var address = new UriBuilder(liveApp.Urls.First()) { Scheme = "ws", Path = "smoke-ws" };
    var client = await WebSocketSessionConnector
        .ConnectAsync(
            address.Uri,
            new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false },
            static (_, _) => new ValueTask<string>("member"),
            [ProtocolTokens.Json],
            cancellationToken: stop.Token
        )
        .ConfigureAwait(false);
    await using (client.ConfigureAwait(false))
    {
        var server = await accept.ConfigureAwait(false);
        await using (server.ConfigureAwait(false))
        {
            await client.Client.HandshakeAsync(stop.Token).ConfigureAwait(false);
            foreach (var key in SmokeCatalog.Keys)
            {
                var stream = await client
                    .Client.OpenCallAsync(new Open(key, []), stop.Token)
                    .ConfigureAwait(false);
                var end = new ArrayBufferWriter<byte>();
                FrameCodec.Write(end, SessionFrame.End);
                await stream.WriteAsync(end.WrittenMemory, stop.Token).ConfigureAwait(false);
                await stream.FinishAsync(stop.Token).ConfigureAwait(false);
                var answer = await stream.ReadAsync(stop.Token).ConfigureAwait(false);
                if (answer.IsEmpty || answer.Span[0] != (byte)FrameType.Problem)
                {
                    return 1;
                }
            }
        }
    }
}
finally
{
    await host.DisposeAsync().ConfigureAwait(false);
    await liveApp.DisposeAsync().ConfigureAwait(false);
}

// Each of the four events ran at its level.
return
    probe.Saw(LogLevel.Error, 1)
    && probe.Saw(LogLevel.Error, 2)
    && probe.Saw(LogLevel.Warning, 3)
    && probe.Saw(LogLevel.Warning, 4)
    ? 0
    : 1;

static async Task<WebSocketServerSession> AcceptOneAsync(
    WebSocketSessionHost host,
    CancellationToken cancellationToken
)
{
    await foreach (var session in host.AcceptAsync(cancellationToken).ConfigureAwait(false))
    {
        return session;
    }

    throw new InvalidOperationException("No session accepted.");
}

file sealed class SmokeValidator : ICredentialValidator
{
    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        _ = token;
        _ = cancellationToken;
        return new ValueTask<CredentialValidation>(
            CredentialValidation.Accept(
                new SessionPrincipal("smoke", "https://issuer.example", ["member"], now),
                now.AddMinutes(5)
            )
        );
    }
}

file sealed class SmokeCatalog : IOperationCatalog
{
    internal static readonly string[] Keys =
    [
        "v1/smoke/collapsed",
        "v1/smoke/mapper-failed",
        "v1/smoke/encode",
        "v1/smoke/downgraded",
    ];

    public string Version => "2.1";

    public bool TryGet(string key, out OperationDescriptor? operation)
    {
        operation =
            Array.IndexOf(Keys, key) < 0
                ? null
                : new OperationDescriptor(key, CallShape.Unary, [], ["member"], problems: [409]);
        return operation is not null;
    }
}

file sealed class SmokeHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        _ = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        Exception fault = operation.Operation.Key switch
        {
            "v1/smoke/encode" => new WireEncodeException(WireReason.NullNotAllowed),
            "v1/smoke/mapper-failed" => new NotSupportedException("mapper-failed"),
            "v1/smoke/downgraded" => new TimeoutException("downgraded"),
            _ => new InvalidOperationException("collapsed"),
        };
        throw fault;
    }
}

file sealed class SmokeMapper : IOpenTransportExceptionMapper
{
    public ValueTask<Problem?> MapAsync(
        Exception exception,
        CallContext context,
        CancellationToken cancellationToken
    )
    {
        _ = context;
        _ = cancellationToken;
        return exception switch
        {
            NotSupportedException => ValueTask.FromException<Problem?>(
                new InvalidOperationException("mapper")
            ),
            WireEncodeException => new ValueTask<Problem?>((Problem?)null),
            // A declared problem over 64 KiB: the downgraded case.
            TimeoutException => new ValueTask<Problem?>(
                new Problem(
                    new string('x', SessionLimits.ProblemPayload),
                    [],
                    409,
                    "conflict",
                    "https://app.example/problems/conflict"
                )
            ),
            // An undeclared status: the collapsed case.
            _ => new ValueTask<Problem?>(
                new Problem(null, [], 408, "timeout", "https://app.example/problems/timeout")
            ),
        };
    }
}

file sealed class EventProbe(string category) : ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, int EventId)> _events = new();

    internal bool Saw(LogLevel level, int eventId) => _events.Contains((level, eventId));

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName == category);

    public void Dispose() { }

    private sealed class Logger(EventProbe owner, bool watched) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (watched)
            {
                owner._events.Enqueue((logLevel, eventId.Id));
            }
        }
    }
}
