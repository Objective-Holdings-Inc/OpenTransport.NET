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
/// After a PROBLEM or a reset ends a stream, a write the application still makes (a duplex stub that keeps writing after
/// the dispatcher refused an incoming frame) reaches no transport: the ending is the stream's last frame (OT-SES-330,
/// OT-SES-501).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class WriteAfterProblemTests
{
    [Test]
    [Arguments(EndingKind.Problem)]
    [Arguments(EndingKind.Reset)]
    public async Task OtSes330_AWriteAfterTheEndingOfAStreamSendsNothingAfterIt(EndingKind kind)
    {
        var handler = new WriteAfterEndingHandler(kind);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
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
        var outcome = await handler.Outcome.Task.Bound().ConfigureAwait(false);

        if (kind == EndingKind.Problem)
        {
            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.Problem, $"the first frame was {first.Type}");
        }

        var after = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(after.Length == 0, $"a frame followed the ending; the stub's write: {outcome}");
        Expect.That(outcome != "written", "the write after the ending was accepted");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
    }
}

internal enum EndingKind
{
    Problem,
    Reset,
}

/// <summary>Ends the stream with a PROBLEM or a reset and then writes one more MESSAGE, as a stub does after the dispatcher refused a frame.</summary>
internal sealed class WriteAfterEndingHandler : IOperationHandler
{
    private readonly EndingKind _kind;

    internal WriteAfterEndingHandler(EndingKind kind) => _kind = kind;

    internal TaskCompletionSource<string> Outcome { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test records what the write after the ending did, whatever it threw."
    )]
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (_kind == EndingKind.Problem)
        {
            await operation
                .WriteProblemAsync(ProblemCodes.InvalidData, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await operation
                .Stream.ResetAsync(StreamResetCode.FrameError, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            await operation
                .WriteMessageAsync(new byte[] { 0xc0 }, cancellationToken)
                .ConfigureAwait(false);
            Outcome.TrySetResult("written");
        }
        catch (Exception ex)
        {
            Outcome.TrySetResult(ex.GetType().Name);
        }
    }
}
