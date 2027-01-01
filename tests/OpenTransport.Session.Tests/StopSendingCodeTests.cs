// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The <c>STOP_SENDING</c> that follows a terminal <c>PROBLEM</c> (OT-SES-332, section 12): <c>too-large</c> for the
/// refusal of a message over the operation's limit, <c>cancel</c> for every other problem, whatever its status.
/// </summary>
internal sealed class StopSendingCodeTests
{
    private static readonly Problem ApplicationTooLarge = new(
        null,
        [],
        413,
        "payload-too-large",
        "about:blank"
    );

    [Test]
    [Arguments("the dispatcher's refusal", StreamResetCode.TooLarge)]
    [Arguments("an application 413", StreamResetCode.Cancel)]
    [Arguments("another problem", StreamResetCode.Cancel)]
    public async Task OtSes332_APayloadTooLargeRefusalStopsTheSendingWithTooLarge(
        string which,
        StreamResetCode expected
    )
    {
        var problem = which switch
        {
            "the dispatcher's refusal" => ProblemCodes.PayloadTooLarge,
            "an application 413" => ApplicationTooLarge,
            _ => ProblemCodes.Forbidden,
        };
        var stream = new RecordingTerminalStream();
        var call = new OperationCall(
            new OperationDescriptor("v1/items/upload", CallShape.ClientStream, [], []),
            new Open("v1/items/upload", []),
            principal: null,
            stream,
            SessionCodecKind.MessagePack,
            SessionTransportKind.WebTransport,
            _ => true,
            _ => { }
        );

        await call.WriteProblemAsync(problem, CancellationToken.None).ConfigureAwait(false);

        Expect.That(stream.StopSending == expected, $"{which}: {stream.StopSending}");
        Expect.That(call.ServerEnded, "the call is ended");
    }

    [Test]
    [Arguments(CallShape.ClientStream)]
    [Arguments(CallShape.Duplex)]
    public async Task OtSes332_AHandlersPayloadTooLargeStopsTheSendingWithCancel(CallShape shape)
    {
        var stream = new RecordingTerminalStream();
        var call = Call(
            stream,
            new OperationDescriptor("v1/items/upload", shape, [], [], problems: [413])
        );
        var filtered = ProblemCodes.FilterHandlerProblem(
            call.Operation,
            ProblemCodes.PayloadTooLarge
        );
        Expect.That(filtered.Status == 413, $"status {filtered.Status}");

        await call.WriteProblemAsync(filtered, CancellationToken.None).ConfigureAwait(false);

        Expect.That(stream.StopSending == StreamResetCode.Cancel, $"{shape}: {stream.StopSending}");
    }

    internal static OperationCall Call(
        IDuplexStream stream,
        OperationDescriptor operation,
        Action<Exception>? reportAbandonedFault = null,
        int fileMessageLimitBytes = SessionLimits.FileMessageLimitBytes
    ) =>
        new(
            operation,
            new Open(operation.Key, []),
            principal: null,
            stream,
            SessionCodecKind.Json,
            SessionTransportKind.WebTransport,
            _ => true,
            _ => { },
            reportAbandonedFault: reportAbandonedFault,
            fileMessageLimitBytes: fileMessageLimitBytes
        );

    internal sealed class RecordingTerminalStream : IDuplexStream, ITerminalStream
    {
        internal StreamResetCode? StopSending { get; private set; }

        internal ReadOnlyMemory<byte> ProblemFrame { get; private set; }

        public StreamResetCode? PeerReset => null;

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask WriteTerminalAsync(
            ReadOnlyMemory<byte> frame,
            Action? frameWritten,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask WriteProblemTerminalAsync(
            ReadOnlyMemory<byte> frame,
            StreamResetCode stopSending,
            Action? frameWritten,
            CancellationToken cancellationToken
        )
        {
            ProblemFrame = frame;
            StopSending = stopSending;
            return ValueTask.CompletedTask;
        }
    }
}
