using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Acme.Composition;
using Acme.Composition.Feature;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;

[assembly: OpenTransportImport(typeof(DemoService), typeof(PingEndpoint))]

// Composes an endpoint and a push hub of another assembly into one session, as a Native AOT binary.
// Exits 0 when the two calls and the push arrive.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
var catalog = new DemoCatalog();
var services = new ServiceCollection().AddDemo().BuildServiceProvider();
await using var servicesLifetime = services.ConfigureAwait(false);
var scope = DemoBindings.CreateScope(services);
await using var scopeLifetime = scope.ConfigureAwait(false);
var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
var server = new SessionServer(
    pair.Server,
    new OpenTransport.Session.SessionOptions(),
    new SmokeValidator(),
    catalog,
    scope.Handler,
    scope.RecordHubs
);
await using var serverLifetime = server.ConfigureAwait(false);
scope.Attach?.Invoke(server);
server.Start();
var client = new SessionClient(
    pair.Client,
    new SessionClientOptions { CatalogVersion = DemoCatalog.Version, EnableAutoRefresh = false },
    static (_, _) => new ValueTask<string?>("member")
);
await using var clientLifetime = client.ConfigureAwait(false);
await client.HandshakeAsync(token).ConfigureAwait(false);
var channel = await client
    .OpenClientChannelAsync(
        "api/orders/client",
        new HashSet<string>(StringComparer.Ordinal) { "api/orders/changed" },
        token
    )
    .ConfigureAwait(false);
if (!await DemoBindings.WhenClientReady_OrdersAsync(server, token).ConfigureAwait(false))
{
    return 1;
}

var endpoint = await CallAsync(client, "api/ping", token).ConfigureAwait(false);
var hub = await CallAsync(client, "api/orders/ping", token).ConfigureAwait(false);
var push = await channel.ReadAsync(token).ConfigureAwait(false);
return
    endpoint.Contains("ping 1", StringComparison.Ordinal)
    && hub.Contains("hub 1 Queued", StringComparison.Ordinal)
    && push is { Type: FrameType.Push }
    ? 0
    : 1;

static async Task<string> CallAsync(SessionClient client, string path, CancellationToken token)
{
    var stream = await client.OpenCallAsync(new Open(path, []), token).ConfigureAwait(false);
    var end = new ArrayBufferWriter<byte>();
    FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
    await stream.WriteAsync(end.WrittenMemory, token).ConfigureAwait(false);
    var raw = await stream.ReadAsync(token).ConfigureAwait(false);
    var reason = FrameCodec.TryRead(
        raw.Span,
        client.Transport,
        SessionLimits.MessagePayload,
        out var frame,
        out _
    );
    return reason == FrameReason.None && frame is { Type: FrameType.Message }
        ? Encoding.UTF8.GetString(frame.Payload.Span)
        : string.Empty;
}

internal sealed class SmokeValidator : ICredentialValidator
{
    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    ) =>
        new(
            token == "member"
                ? CredentialValidation.Accept(
                    new SessionPrincipal("smoke", "https://issuer.example", ["User"], now),
                    now.AddMinutes(30)
                )
                : CredentialValidation.Refused
        );
}
