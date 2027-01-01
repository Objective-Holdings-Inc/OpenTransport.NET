// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-950 on WebTransport: a <c>MESSAGE</c> over the file message limit of a file operation is refused from its header
/// alone, before its payload is read or sent. The limit is judged from the operation's <c>OPEN</c> when the server reads
/// it, so the header that follows is held to the file limit, not to <see cref="SessionLimits.MessagePayload"/>.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class FileMessageLimitTests
{
    [Test]
    public async Task OtSes950_AFileMessageOverItsLimitIsRefusedFromItsHeaderBeforeItsPayloadIsSent()
    {
        await using var loop = await Loopback
            .StartAsync(
                new RefuseOversizedFileMessageHandler(),
                fileMessageLimitBytes: SessionLimits.FileMessageLimitFloorBytes
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var stream = await connected
            .Client.Client.OpenCallAsync(new Open("v1/files/import", []), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        // MESSAGE, length 98,305 (the four-byte form): one byte over the file limit of the server. Only the header is
        // written; the payload is never written, so the refusal can only come from the header.
        await stream
            .WriteAsync(Convert.FromHexString("1180018001"), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        var frame = Frames.Read(raw);
        Expect.That(frame.Type == FrameType.Problem, $"the client read {frame.Type}");
        var problem = Frames.ReadProblem(frame);
        Expect.That(problem.Status == 413 && problem.Title == "payload-too-large", problem.Title);
    }
}

/// <summary>
/// Reads the first frame after <c>OPEN</c> of <c>v1/files/import</c>, checks that it is a <c>MESSAGE</c> refused by the
/// operation's file message limit, and answers <c>PROBLEM</c> 413 as the generated dispatchers do.
/// </summary>
internal sealed class RefuseOversizedFileMessageHandler : IOperationHandler
{
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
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
