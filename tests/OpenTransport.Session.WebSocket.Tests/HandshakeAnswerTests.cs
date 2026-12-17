using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// RFC 6455 section 4.1, step 5: the client fails the connection unless the answer to its upgrade carries
/// <c>Upgrade: websocket</c>, <c>Connection: Upgrade</c> and the accept value of the key it sent (#203). A scripted server
/// answers the upgrade with the text each test gives it.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class HandshakeAnswerTests
{
    private const string Magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    [Test]
    public async Task Rfc6455_AnAnswerWithTheRightHeadersIsAccepted()
    {
        await using var wire = await ConnectAsync(
                Answer(Accept, "Upgrade: websocket", "Connection: Upgrade")
            )
            .ConfigureAwait(false);
        Expect.That(wire.SubProtocol == ProtocolTokens.MessagePack, $"protocol {wire.SubProtocol}");
    }

    [Test]
    public async Task Rfc6455_HeaderNamesAndTokensAreReadWithoutRegardToCase()
    {
        await using var wire = await ConnectAsync(
                Answer(
                    key => "sec-websocket-accept: " + AcceptOf(key),
                    "UPGRADE: WebSocket",
                    "connection: keep-alive, UPGRADE"
                )
            )
            .ConfigureAwait(false);
        Expect.That(wire.SubProtocol == ProtocolTokens.MessagePack, $"protocol {wire.SubProtocol}");
    }

    [Test]
    public async Task Rfc6455_AnAnswerWithNoAcceptHeaderIsRefused() =>
        await ExpectRefusedAsync(Answer(null, "Upgrade: websocket", "Connection: Upgrade"))
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AnAnswerWithAnotherAcceptValueIsRefused() =>
        await ExpectRefusedAsync(
                Answer(
                    _ => "Sec-WebSocket-Accept: " + AcceptOf("another-key"),
                    "Upgrade: websocket",
                    "Connection: Upgrade"
                )
            )
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AnAnswerWithNoUpgradeHeaderIsRefused() =>
        await ExpectRefusedAsync(Answer(Accept, null, "Connection: Upgrade")).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AnAnswerWithAnotherUpgradeProtocolIsRefused() =>
        await ExpectRefusedAsync(Answer(Accept, "Upgrade: h2c", "Connection: Upgrade"))
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AnAnswerWithNoConnectionHeaderIsRefused() =>
        await ExpectRefusedAsync(Answer(Accept, "Upgrade: websocket", null)).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AWrongAcceptValueFollowedByTheRightOneIsRefused() =>
        await ExpectRefusedAsync(key =>
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + "Sec-WebSocket-Accept: "
                + AcceptOf("another-key")
                + "\r\nSec-WebSocket-Accept: "
                + AcceptOf(key)
                + "\r\n\r\n"
            )
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AFoldedHeaderLineIsRefused() =>
        await ExpectRefusedAsync(WithExtra(" continued: x")).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AHeaderNameWithASpaceBeforeItsColonIsRefused() =>
        await ExpectRefusedAsync(WithExtra("X-Extra : y")).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_ALineWithNoColonIsRefused() =>
        await ExpectRefusedAsync(WithExtra("no colon here")).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_ABareLineFeedInsideAHeaderIsRefused() =>
        await ExpectRefusedAsync(WithExtra("X-A: 1\nSec-WebSocket-Accept: wrong"))
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_ABareCarriageReturnInsideAHeaderIsRefused() =>
        await ExpectRefusedAsync(WithExtra("X-A: 1\rY: 2")).ConfigureAwait(false);

    [Test]
    [Arguments("\0")]
    [Arguments("\u007f")]
    public async Task Rfc6455_AControlCharacterInsideAHeaderIsRefused(string control) =>
        await ExpectRefusedAsync(WithExtra("X-A: 1" + control + "2")).ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_ABareLineFeedInTheStatusLineIsRefused() =>
        await ExpectRefusedAsync(key =>
                "HTTP/1.1 101 OK\nX-A: 1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + Accept(key)
                + "\r\n\r\n"
            )
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_ASecondProtocolHeaderIsRefused() =>
        await ExpectRefusedAsync(WithExtra("Sec-WebSocket-Protocol: " + ProtocolTokens.MessagePack))
            .ConfigureAwait(false);

    [Test]
    public async Task Rfc6455_AStatusLineWithNoReasonPhraseIsAccepted()
    {
        await using var wire = await ConnectAsync(key =>
                "HTTP/1.1 101\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + Accept(key)
                + "\r\nSec-WebSocket-Protocol: "
                + ProtocolTokens.MessagePack
                + "\r\n\r\n"
            )
            .ConfigureAwait(false);
        Expect.That(wire.SubProtocol == ProtocolTokens.MessagePack, $"protocol {wire.SubProtocol}");
    }

    /// <summary>
    /// The server may send its first message in the same segment as its answer (RFC 6455 section 4.1: nothing follows the
    /// answer's blank line but WebSocket frames). The bytes after the blank line are the first bytes of the socket; the
    /// handshake must not read them (OpenTransport.NET#224).
    /// </summary>
    [Test]
    public async Task Rfc6455_AMessageSentWithTheAnswerIsReadByTheSocket()
    {
        byte[] payload = [0x00, 0x01, 0x02, 0x03, 0x04];
        byte[] frame = [0x82, (byte)payload.Length, .. payload];
        await using var wire = await ConnectAsync(
                Answer(Accept, "Upgrade: websocket", "Connection: Upgrade"),
                frame
            )
            .ConfigureAwait(false);
        var buffer = new byte[16];
        var received = await wire
            .Socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        Expect.That(
            received.MessageType == WebSocketMessageType.Binary
                && received.EndOfMessage
                && buffer.AsSpan(0, received.Count).SequenceEqual(payload),
            $"the first message was {received.MessageType} of {received.Count} bytes"
        );
    }

    /// <summary>An answer with every required header right and one more line, which the answer must be refused for.</summary>
    private static Func<string, string> WithExtra(string line) =>
        key =>
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + Accept(key)
            + "\r\nSec-WebSocket-Protocol: "
            + ProtocolTokens.MessagePack
            + "\r\n"
            + line
            + "\r\n\r\n";

    [Test]
    public async Task Rfc6455_AStatusOf1019IsNotA101() =>
        await ExpectRefusedAsync(
                key =>
                    "HTTP/1.1 1019 Other\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                    + Accept(key)
                    + "\r\n\r\n",
                "The upgrade was not 101."
            )
            .ConfigureAwait(false);

    private static string Accept(string key) => "Sec-WebSocket-Accept: " + AcceptOf(key);

    private static string AcceptOf(string key) =>
#pragma warning disable CA5350
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + Magic)));
#pragma warning restore CA5350

    /// <summary>The text of a 101 answer: the accept line is built from the key the client sent.</summary>
    private static Func<string, string> Answer(
        Func<string, string>? accept,
        string? upgrade,
        string? connection
    ) =>
        key =>
        {
            var text = new StringBuilder("HTTP/1.1 101 Switching Protocols\r\n");
            if (upgrade is not null)
            {
                text.Append(upgrade).Append("\r\n");
            }

            if (connection is not null)
            {
                text.Append(connection).Append("\r\n");
            }

            if (accept is not null)
            {
                text.Append(accept(key)).Append("\r\n");
            }

            text.Append("Sec-WebSocket-Protocol: ")
                .Append(ProtocolTokens.MessagePack)
                .Append("\r\n");
            return text.Append("\r\n").ToString();
        };

    private static async Task ExpectRefusedAsync(
        Func<string, string> answer,
        string message = WebSocketWire.UpgradeAnswerRefused
    )
    {
        InvalidOperationException? refused = null;
        try
        {
            await using var wire = await ConnectAsync(answer).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, "the answer was accepted");
        Expect.That(refused!.Message == message, $"the refusal was: {refused.Message}");
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The listener and the accepted client are disposed with the scripted server task."
    )]
    private static async Task<WebSocketWire> ConnectAsync(
        Func<string, string> answer,
        byte[]? afterTheAnswer = null
    )
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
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

            var key = "";
            foreach (var line in request.Split("\r\n"))
            {
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    key = line["Sec-WebSocket-Key:".Length..].Trim();
                }
            }

            // One write: the bytes after the answer reach the client in the segment of the answer.
            var text = Encoding.ASCII.GetBytes(answer(key));
            await stream
                .WriteAsync(afterTheAnswer is null ? text : [.. text, .. afterTheAnswer])
                .ConfigureAwait(false);
        });
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            return await WebSocketWire
                .ConnectAsync(
                    new Uri($"ws://127.0.0.1:{port}/desk-ws"),
                    [ProtocolTokens.MessagePack],
                    bound.Token
                )
                .Bound()
                .ConfigureAwait(false);
        }
        finally
        {
            await server.Bound().ConfigureAwait(false);
        }
    }
}
