// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A frame over its limit on an operation stream is refused on that stream, as on WebTransport, and the session goes
/// on (OT-SES-340, OT-SES-101, OT-WIRE-602; the scenarios <c>message-over-operation-limit</c> and
/// <c>open-frame-too-large</c>). The frame boundaries of a WebSocket message are intact, so a <c>MESSAGE</c> over the
/// operation's limit is answered <c>PROBLEM</c> 413 and then <c>RESET</c> <c>too-large</c>; an <c>OPEN</c> over 16 KiB is
/// a <c>RESET</c> <c>too-large</c>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class OversizedFrameTests
{
    [Test]
    public async Task OtSes340_AMessageOverTheOperationLimitIsProblem413ThenResetTooLarge()
    {
        await using var loop = await Loopback
            .StartAsync(new RefuseOversizedMessageHandler())
            .ConfigureAwait(false);
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/items/upload")), bound.Token)
            .ConfigureAwait(false);
        // MESSAGE, length 4 MiB + 1 (the four-byte form), then that many payload bytes.
        var oversized = new byte[5 + SessionLimits.MessagePayload + 1];
        Convert.FromHexString("1180400001").CopyTo(oversized, 0);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, oversized), bound.Token)
            .ConfigureAwait(false);

        var (id, problem) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(id == 1 && problem.Type == FrameType.Problem, $"stream {id}: {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 413 && body.Title == "payload-too-large", body.Title);
        var (resetId, reset) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(
            resetId == 1
                && reset.Type == FrameType.Reset
                && reset.ResetCode == (byte)StreamResetCode.TooLarge,
            $"stream {resetId}: {reset.Type} {reset.ResetCode}"
        );
        await ExpectSessionGoesOnAsync(client, bound.Token).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes340_AnOpenOver16KiBIsResetTooLarge()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        // OPEN, length 16 KiB + 1 (the four-byte form), then that many payload bytes.
        var oversized = new byte[5 + (16 * 1024) + 1];
        Convert.FromHexString("1080004001").CopyTo(oversized, 0);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, oversized), bound.Token)
            .ConfigureAwait(false);

        var (id, reset) = Read(await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false));
        Expect.That(
            id == 1
                && reset.Type == FrameType.Reset
                && reset.ResetCode == (byte)StreamResetCode.TooLarge,
            $"stream {id}: {reset.Type} {reset.ResetCode}"
        );
        await ExpectSessionGoesOnAsync(client, bound.Token).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes950_AFileMessageOverItsLimitIsRefusedFromItsHeaderBeforeItsPayloadIsSent()
    {
        await using var loop = await Loopback
            .StartAsync(
                new RefuseOversizedFileMessageHandler(),
                fileMessageLimitBytes: SessionLimits.FileMessageLimitFloorBytes
            )
            .ConfigureAwait(false);
        await using var client = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        await client
            .SendBinaryAsync(Frames.SocketMessage(1, Frames.Open("v1/files/import")), bound.Token)
            .ConfigureAwait(false);
        // MESSAGE, length 98,305 (the four-byte form): one byte over the file limit of the server. The header alone is
        // sent in a message that does not end, so the payload is not sent until the refusal has come back.
        await client
            .SendPartialBinaryAsync(
                Frames.SocketMessage(1, Convert.FromHexString("1180018001")),
                bound.Token
            )
            .ConfigureAwait(false);
        var (id, problem) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(id == 1 && problem.Type == FrameType.Problem, $"stream {id}: {problem.Type}");
        var body = Frames.ReadProblem(problem);
        Expect.That(body.Status == 413 && body.Title == "payload-too-large", body.Title);
        var (resetId, reset) = Read(
            await client.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
        );
        Expect.That(
            resetId == 1
                && reset.Type == FrameType.Reset
                && reset.ResetCode == (byte)StreamResetCode.TooLarge,
            $"stream {resetId}: {reset.Type} {reset.ResetCode}"
        );
        // The declared payload is then sent, to end the WebSocket message, and the session goes on.
        await client
            .SendFinalContinuationAsync(
                new byte[SessionLimits.FileMessageLimitFloorBytes + 1],
                bound.Token
            )
            .ConfigureAwait(false);
        await ExpectSessionGoesOnAsync(client, bound.Token).ConfigureAwait(false);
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

    // The next stream id (they are consecutive) after the refused one carries an ordinary call that is answered.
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

/// <summary>
/// Reads the first frame after <c>OPEN</c> of <c>v1/items/upload</c> and answers a <c>MESSAGE</c> refused from its length
/// header as the generated dispatchers do: <c>PROBLEM</c> 413 (which also stops the client's sending with
/// <c>too-large</c>). Every other call is answered as <see cref="ItemHandler"/> does.
/// </summary>
internal sealed class RefuseOversizedMessageHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key != "v1/items/upload")
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            operation.Transport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(
            reason == FrameReason.FrameTooLarge && raw.Span[0] == (byte)FrameType.Message,
            $"the handler read {raw.Length} byte(s): {reason}"
        );
        await operation
            .WriteProblemAsync(ProblemCodes.PayloadTooLarge, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Reads the first frame after <c>OPEN</c> of <c>v1/files/import</c>, checks that it is a <c>MESSAGE</c> refused by the
/// operation's file message limit, and answers <c>PROBLEM</c> 413 as the generated dispatchers do. Every other call is
/// answered as <see cref="ItemHandler"/> does.
/// </summary>
internal sealed class RefuseOversizedFileMessageHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (operation.Operation.Key != "v1/files/import")
        {
            await new ItemHandler().HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            return;
        }

        var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            operation.Transport,
            operation.FileMessageLimitBytes,
            out _,
            out _
        );
        Expect.That(
            reason == FrameReason.FrameTooLarge && raw.Span[0] == (byte)FrameType.Message,
            $"the handler read {raw.Length} byte(s): {reason}"
        );
        await operation
            .WriteProblemAsync(ProblemCodes.PayloadTooLarge, cancellationToken)
            .ConfigureAwait(false);
    }
}
