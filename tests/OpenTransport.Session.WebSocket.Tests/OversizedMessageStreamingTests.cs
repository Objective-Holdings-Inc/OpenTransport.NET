// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A frame over its limit is refused from its header (OT-WIRE-602, OT-SES-340, OT-SES-342): the stream is handed the
/// header as soon as it is read, the receive loop does not buffer the rest of the message, in either direction, and
/// the session goes on. The message still ends by the bound a buffered message has: the frame ceiling and the 30 s of a
/// started frame.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class OversizedMessageStreamingTests
{
    // The receive loop reads 16 KiB at a time; a margin above one read and below a whole message.
    private const int Margin = 64 * 1024;

    private const int Chunk = 64 * 1024;

    // Stream id 1, then MESSAGE with length 4 MiB + 1 (the four-byte form).
    private static readonly byte[] OversizedMessageHeader = Convert.FromHexString("011180400001");

    /// <summary>
    /// A peer sends a <c>MESSAGE</c> whose header declares more than the limit, then keeps streaming payload of the same
    /// WebSocket message without ending it. The stream is refused (<c>PROBLEM</c> 413, then <c>RESET</c> <c>too-large</c>)
    /// while the message is still open, so the server did not wait for its end; its buffer and the session budget stay
    /// small the whole time, and the session goes on after the message ends (#168).
    /// </summary>
    [Test]
    public async Task OtSes340_AnOversizedMessageIsRefusedFromItsHeaderBeforeItEndsAndIsNotBuffered()
    {
        await using var loop = await Loopback
            .StartAsync(new RefuseOversizedMessageHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/items/upload")), bound.Token)
            .ConfigureAwait(false);

        var peakBudget = 0;
        var peakBuffer = 0;
        using var stop = new CancellationTokenSource();
        var sampling = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    peakBudget = Math.Max(peakBudget, duplex.BufferedBytes);
                    peakBuffer = Math.Max(peakBuffer, duplex.ReceiveBufferBytes);
                    await Task.Yield();
                }
            },
            CancellationToken.None
        );

        var first = new byte[OversizedMessageHeader.Length + Chunk];
        OversizedMessageHeader.CopyTo(first, 0);
        await client.SendPartialBinaryAsync(first, bound.Token).ConfigureAwait(false);
        var sent = Chunk;
        while (sent < SessionLimits.MessagePayload + Chunk)
        {
            await client.SendContinuationAsync(new byte[Chunk], bound.Token).ConfigureAwait(false);
            sent += Chunk;
        }

        // The message has not ended, and the stream has its answer.
        var (id, problem) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(id == 1 && problem.Type == FrameType.Problem, $"stream {id}: {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(
            body.Status == 413 && body.Title == "payload-too-large",
            $"{body.Status} {body.Title}"
        );
        var (resetId, reset) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(
            resetId == 1
                && reset.Type == FrameType.Reset
                && reset.ResetCode == (byte)StreamResetCode.TooLarge,
            $"stream {resetId}: {reset.Type} {reset.ResetCode}"
        );

        await client.SendFinalContinuationAsync(new byte[1], bound.Token).ConfigureAwait(false);
        await ExpectSessionGoesOnAsync(client, bound.Token).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await sampling.ConfigureAwait(false);

        Expect.That(
            peakBudget <= Margin,
            $"the session budget held {peakBudget} bytes of a refused message"
        );
        Expect.That(
            peakBuffer <= 16 * 1024 + Margin,
            $"the receive buffer grew to {peakBuffer} bytes for a refused message"
        );
        Expect.That(server.Server.CloseCode is null, "server closed");
    }

    /// <summary>The header arrives in pieces: the stream id, the type, the length, then the payload (#168).</summary>
    [Test]
    public async Task OtSes340_AnOversizedHeaderThatArrivesInPiecesIsRefusedAsWellAndNotBuffered()
    {
        await using var loop = await Loopback
            .StartAsync(new RefuseOversizedMessageHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        var baseline = duplex.BufferedBytes;
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/items/upload")), bound.Token)
            .ConfigureAwait(false);

        await client
            .SendPartialBinaryAsync(OversizedMessageHeader.AsMemory(0, 1), bound.Token)
            .ConfigureAwait(false);
        await client
            .SendContinuationAsync(OversizedMessageHeader.AsMemory(1, 1), bound.Token)
            .ConfigureAwait(false);
        await client
            .SendContinuationAsync(OversizedMessageHeader.AsMemory(2), bound.Token)
            .ConfigureAwait(false);
        await client.SendContinuationAsync(new byte[Chunk], bound.Token).ConfigureAwait(false);

        var (id, problem) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(id == 1 && problem.Type == FrameType.Problem, $"stream {id}: {problem.Type}");
        var (resetId, reset) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(resetId == 1 && reset.Type == FrameType.Reset, $"{resetId}: {reset.Type}");
        await client.SendFinalContinuationAsync(new byte[1], bound.Token).ConfigureAwait(false);
        await ExpectSessionGoesOnAsync(client, bound.Token).ConfigureAwait(false);
        Expect.That(
            duplex.BufferedBytes <= baseline + Margin,
            $"the session budget holds {duplex.BufferedBytes} bytes (baseline {baseline})"
        );
        Expect.That(server.Server.CloseCode is null, "server closed");
    }

    /// <summary>
    /// A message that goes on past the frame ceiling is not dropped for ever: the session closes <c>overloaded</c>, the
    /// bound a buffered message has (OT-SES-950).
    /// </summary>
    [Test]
    public async Task OtSes950_AnOversizedMessageThatGoesOnPastTheFrameCeilingClosesOverloaded()
    {
        await using var loop = await Loopback
            .StartAsync(new RefuseOversizedMessageHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/items/upload")), bound.Token)
            .ConfigureAwait(false);

        var first = new byte[OversizedMessageHeader.Length + Chunk];
        OversizedMessageHeader.CopyTo(first, 0);
        await client.SendPartialBinaryAsync(first, bound.Token).ConfigureAwait(false);
        var sent = Chunk;
        var closed = server.Transport.WhenClosed;
        try
        {
            while (sent < SessionLimits.FrameCeiling + (4 * Chunk) && !closed.IsCompleted)
            {
                await client
                    .SendContinuationAsync(new byte[Chunk], bound.Token)
                    .ConfigureAwait(false);
                sent += Chunk;
            }
        }
        catch (IOException)
        {
            // The server closed the connection under the send.
        }

        await LoopbackTests
            .WaitForClose(server.Transport, SessionCloseCode.Overloaded, "server")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A header for a stream the session cannot have (an id that is not the next one) closes the session at once with
    /// <c>protocol-violation</c>, without waiting for the message to end (#168).
    /// </summary>
    [Test]
    public async Task OtSes340_AnOversizedHeaderOfAnUnknownStreamClosesTheSessionAtOnce()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        // Stream id 9, MESSAGE with length 4 MiB + 1, then payload; the message never ends.
        var first = new byte[OversizedMessageHeader.Length + Chunk];
        OversizedMessageHeader.CopyTo(first, 0);
        first[0] = 9;
        await client.SendPartialBinaryAsync(first, bound.Token).ConfigureAwait(false);

        await LoopbackTests
            .WaitForClose(
                server.Transport,
                SessionCloseCode.ProtocolViolation,
                "server",
                TimeSpan.FromSeconds(2)
            )
            .ConfigureAwait(false);
    }

    /// <summary>The peer leaves in the middle of a dropped message: nothing stays charged to the session budget.</summary>
    [Test]
    public async Task OtSes950_ThePeerLeavingInTheMiddleOfADroppedMessageLeavesNothingCharged()
    {
        await using var loop = await Loopback
            .StartAsync(new RefuseOversizedMessageHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        var baseline = duplex.BufferedBytes;
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/items/upload")), bound.Token)
            .ConfigureAwait(false);
        var first = new byte[OversizedMessageHeader.Length + Chunk];
        OversizedMessageHeader.CopyTo(first, 0);
        await client.SendPartialBinaryAsync(first, bound.Token).ConfigureAwait(false);
        await client.SendContinuationAsync(new byte[Chunk], bound.Token).ConfigureAwait(false);

        await client.DisposeAsync().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => duplex.BufferedBytes <= baseline, "budget at rest")
            .ConfigureAwait(false);
        Expect.That(
            duplex.BufferedBytes <= baseline,
            $"the session budget holds {duplex.BufferedBytes} bytes (baseline {baseline})"
        );
    }

    /// <summary>
    /// A server sends a <c>MESSAGE</c> over the client's limit on an open call: the client's stream is handed the header
    /// alone and refuses it from its length with a reset <c>too-large</c>, and the session goes on (OT-SES-342, the
    /// scenario <c>response-over-client-limit</c>) (#169).
    /// </summary>
    [Test]
    public async Task OtSes342_AResponseOverTheClientsLimitIsRefusedOnItsStreamAndTheSessionGoesOn()
    {
        await using var loop = await Loopback
            .StartAsync(new OversizedResponseHandler())
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(
                new Open(
                    "v1/items/get/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Frames.ItemId))]
                ),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            SessionTransportKind.WebSocket,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameTooLarge, $"the client read {reason}");
        Expect.That(
            raw.Length < 32,
            $"the stream was handed {raw.Length} bytes, not the header alone"
        );

        await stream
            .ResetAsync(StreamResetCode.TooLarge, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await LoopbackTests.RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
    }

    private static (ulong Id, SessionFrame Frame) Read(byte[] message)
    {
        var reason = WebsocketMessage.TryRead(
            message,
            SessionLimits.MessagePayload,
            out var id,
            out var frame
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"message {reason}");
        return (id, frame!);
    }

    // The next stream id after the refused one carries an ordinary call that is answered.
    private static async Task ExpectSessionGoesOnAsync(
        Rfc6455Client client,
        CancellationToken cancellationToken
    )
    {
        await client
            .SendBinaryAsync(Frames.SocketMessage(2, Frames.Get()), cancellationToken)
            .ConfigureAwait(false);
        await client
            .SendBinaryAsync(Frames.SocketMessage(2, Frames.End()), cancellationToken)
            .ConfigureAwait(false);
        var (id, frame) = Read(
            await client.ReceiveBinaryAsync(cancellationToken).ConfigureAwait(false)
        );
        Expect.That(id == 2 && frame.Type == FrameType.Message, $"stream {id}: {frame.Type}");
    }
}

/// <summary>Answers the first <c>v1/items/get/{id}</c> with a <c>MESSAGE</c> one byte over the message limit, then waits.</summary>
internal sealed class OversizedResponseHandler : IOperationHandler
{
    private int _calls;

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        // Only the first call is answered over the limit; the next one is an ordinary call.
        if (
            operation.Operation.Key != "v1/items/get/{id}"
            || Interlocked.Increment(ref _calls) != 1
        )
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        await operation
            .Stream.WriteAsync(
                FrameBytes.Encode(
                    new SessionFrame(FrameType.Message, new byte[SessionLimits.MessagePayload + 1])
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }
}
