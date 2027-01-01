using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// What the client makes of the host of its URL: the address it connects to, the <c>Host</c> header and the TLS server
/// name (OpenTransport.NET#298).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class AuthorityTests
{
    [Test]
    public async Task Rfc9110_AnIPv6LiteralIsBracketedInTheHostHeader()
    {
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            var stream = tcp.GetStream();
            var buffer = new byte[4096];
            var length = 0;
            string request;
            do
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length)).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("The client closed before it sent its upgrade.");
                }

                length += read;
                request = Encoding.ASCII.GetString(buffer, 0, length);
            } while (!request.Contains("\r\n\r\n", StringComparison.Ordinal));

            return request;
        });

        // The server closes without an answer: the request is all this test reads.
        var ended = false;
        try
        {
            await using var wire = await ConnectAsync($"ws://[::1]:{port}/desk-ws")
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            ended = true;
        }

        var sent = await server.Bound().ConfigureAwait(false);
        Expect.That(ended, "the upgrade with no answer was accepted");
        Expect.That(
            sent.Contains($"\r\nHost: [::1]:{port}\r\n", StringComparison.Ordinal),
            $"the request was: {sent}"
        );
    }

    [Test]
    [Arguments(0)]
    [Arguments(30_001)]
    public async Task TheConnectorRefusesOutOfRangeHandshakeTimeoutBeforeConnecting(
        int milliseconds
    )
    {
        ArgumentOutOfRangeException? refused = null;
        try
        {
            await using var session = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri("wss://127.0.0.1:1/desk-ws"),
                    new SessionClientOptions
                    {
                        CatalogVersion = "2.1",
                        HandshakeTimeout = TimeSpan.FromMilliseconds(milliseconds),
                    },
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(
            refused is { ParamName: nameof(SessionClientOptions.HandshakeTimeout) },
            $"expected ArgumentOutOfRangeException(HandshakeTimeout), got {refused}"
        );
    }

    [Test]
    [Arguments("wss://[fe80::1%eth0]:1/desk-ws", "zone identifier")]
    [Arguments("wss://[fe80::1%3]:1/desk-ws", "zone identifier")]
    [Arguments("wss://[fe80::1%25eth0]:1/desk-ws", "zone identifier")]
    [Arguments("wss://[fe80::1%25]:1/desk-ws", "zone identifier")]
    [Arguments("wss://[fe80::1%]:1/desk-ws", "zone identifier")]
    [Arguments("ws://[::1%25lo]:1/desk-ws", "zone identifier")]
    [Arguments("http://[::1%25lo]:1/desk-ws", "zone identifier")]
    [Arguments("https://[::1%25lo]:1/desk-ws", "zone identifier")]
    [Arguments("wss://\uff10.0.0.0:1/desk-ws", "wildcard address")]
    [Arguments("wss://[::ffff:0.0.0.0]:1/desk-ws", "wildcard address")]
    [Arguments("wss://a\u2100b.example:1/desk-ws", "no IDN form")]
    [Arguments("wss://-\u00e9.example:1/desk-ws", "no IDN form")]
    public async Task TheConnectorRefusesAHostItCannotConnectTo(string url, string reason)
    {
        InvalidOperationException? refused = null;
        try
        {
            await using var session = await WebSocketSessionConnector
                .ConnectAsync(
                    new Uri(url),
                    new SessionClientOptions { CatalogVersion = "2.1" },
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            refused = error;
        }

        Expect.That(
            refused?.Message.Contains(reason, StringComparison.Ordinal) == true,
            $"the refusal was: {refused?.Message}"
        );
    }

    /// <summary>
    /// The TLS target name of an IPv6 literal is checked against the address names of the certificate. The certificate is
    /// self-signed, so the handshake is refused. For the address it connected to, it is refused for its untrusted root
    /// alone; the second case, a certificate for another address, is refused for the name too.
    /// </summary>
    [Test]
    [Arguments("::1", false)]
    [Arguments("2001:db8::1", true)]
    public async Task TheCertificateOfAnIPv6LiteralIsCheckedByItsAddress(
        string certified,
        bool mismatch
    )
    {
        using var certificate = CreateCertificate(IPAddress.Parse(certified));
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            await using var tls = new SslStream(tcp.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(certificate).ConfigureAwait(false);
                await tls.ReadExactlyAsync(new byte[1]).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or AuthenticationException)
            {
                // The client refuses the certificate and closes; what it refused it for is asserted below.
            }
        });

        AuthenticationException? refused = null;
        try
        {
            await using var wire = await ConnectAsync($"wss://[::1]:{port}/desk-ws")
                .ConfigureAwait(false);
        }
        catch (AuthenticationException error)
        {
            refused = error;
        }

        await server.Bound().ConfigureAwait(false);
        Expect.That(refused is not null, "a self-signed certificate was accepted");
        // SslStream says why it refused a certificate in the exception itself on macOS and in its inner exception on Linux.
        var why = string.Empty;
        for (Exception? error = refused; error is not null; error = error.InnerException)
        {
            why += $"{error.GetType().Name}: {error.Message}\n";
        }

        Expect.That(
            why.Contains("RemoteCertificateNameMismatch", StringComparison.Ordinal) == mismatch,
            $"the refusal was: {why}"
        );
        // SslStream names the chain status only when the chain is all it refused the certificate for.
        Expect.That(
            why.Contains("UntrustedRoot", StringComparison.Ordinal) == !mismatch,
            $"the refusal was: {why}"
        );
    }

    /// <summary>
    /// The host is U+FF4C followed by <c>ocalhost</c>, whose IDN form is <c>localhost</c>, which is connected at a
    /// loopback address and never asked of a resolver (OT-SES-031). The IDN form is also the server name of the
    /// ClientHello. A lookup of this test's own shows that a lookup would have been seen.
    /// </summary>
    [Test]
    public async Task AnInternationalNameIsConnectedInItsIdnForm()
    {
        using var lookups = new LookupListener();
        _ = await Dns.GetHostAddressesAsync("localhost").ConfigureAwait(false);
        Expect.That(lookups.Names.Count == 1, $"the listener saw {lookups.Names.Count} lookups");
        lookups.Names.Clear();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            var stream = tcp.GetStream();
            var header = new byte[5];
            await stream.ReadExactlyAsync(header).ConfigureAwait(false);
            var hello = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(3))];
            await stream.ReadExactlyAsync(hello).ConfigureAwait(false);
            return hello;
        });

        // The server closes after the ClientHello, so the TLS handshake ends there.
        var ended = false;
        try
        {
            await using var wire = await ConnectAsync($"wss://\uff4cocalhost:{port}/desk-ws")
                .ConfigureAwait(false);
        }
        catch (IOException)
        {
            ended = true;
        }

        var sent = await server.Bound().ConfigureAwait(false);
        Expect.That(ended, "the handshake with no answer was accepted");
        Expect.That(
            sent.AsSpan().IndexOf("localhost"u8) >= 0,
            "the ClientHello does not name localhost"
        );
        Expect.That(lookups.Names.IsEmpty, $"looked up: {string.Join(", ", lookups.Names)}");
    }

    private static async Task<WebSocketWire> ConnectAsync(string url)
    {
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        return await WebSocketWire
            .ConnectAsync(new Uri(url), [ProtocolTokens.MessagePack], bound.Token)
            .Bound()
            .ConfigureAwait(false);
    }

    private static X509Certificate2 CreateCertificate(IPAddress address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=authority-test", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        // SChannel does not serve an ephemeral key: the certificate is loaded again from its PKCS #12 form.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>
    /// The names the resolver is asked in the flow of the test that made the listener: lookups of other tests, which
    /// share the process, are not counted.
    /// </summary>
    private sealed class LookupListener : EventListener
    {
        private static readonly AsyncLocal<ConcurrentQueue<string>?> Current = new();

        internal LookupListener() => Current.Value = Names;

        internal ConcurrentQueue<string> Names { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Net.NameResolution")
            {
                EnableEvents(eventSource, EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName == "ResolutionStart")
            {
                Current.Value?.Enqueue((string)eventData.Payload![0]!);
            }
        }
    }
}
