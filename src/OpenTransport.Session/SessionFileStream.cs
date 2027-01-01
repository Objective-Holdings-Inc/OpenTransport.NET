// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// Shared session-layer streaming helpers for <c>file-download</c> (OT-SES-324, OT-SES-328) and
/// <c>file-upload</c> (OT-SES-325, OT-SES-326).
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The name is the approved SessionFileStream (owner approval N7): a static helper class, not a Stream."
)]
public static class SessionFileStream
{
    private static readonly TimeSpan CancelReadWait = TimeSpan.FromSeconds(
        SessionOptions.DefaultStreamResetDisposeSeconds
    );

    /// <summary>
    /// Computes the maximum number of raw bytes of one <c>DATA</c> frame given <paramref name="messageLimit"/>: 65,536, or
    /// less when the message limit is less (OT-SES-328, where the message limit is the only hard limit of a <c>DATA</c>).
    /// </summary>
    /// <param name="messageLimit">Configured <c>fileMessageLimitBytes</c>; must be at least <see cref="SessionLimits.FileMessageLimitFloorBytes"/>.</param>
    public static int MaxChunkBytes(int messageLimit)
    {
        if (messageLimit < SessionLimits.FileMessageLimitFloorBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(messageLimit),
                $"fileMessageLimitBytes must be at least {SessionLimits.FileMessageLimitFloorBytes} (OT-SES-328)."
            );
        }

        return Math.Min(messageLimit, 65_536);
    }

    private sealed class OwnershipFlag
    {
        public bool HandedOff;
    }

    /// <summary>
    /// Writes a handler's <see cref="TransferFile"/> as a <c>head</c> <c>MESSAGE</c> followed by its bytes in <c>DATA</c>
    /// frames and <c>END</c> (OT-SES-113, OT-SES-114, OT-SES-324, OT-SES-328). The head declares the file's length when its stream can seek.
    /// The file's stream is disposed on every path. On any breach of the contract, answers 500 <c>internal-error</c>
    /// instead of sending the offending frame. Cancellation is observed even while the stream's read is idle.
    /// </summary>
    public static async ValueTask WriteDownloadAsync(
        OperationCall operation,
        TransferFile file,
        int messageLimit,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(file);

        var ownership = new OwnershipFlag();
        try
        {
            await WriteDownloadCoreAsync(
                    operation,
                    file,
                    messageLimit,
                    ownership,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            if (!ownership.HandedOff)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask WriteDownloadCoreAsync(
        OperationCall operation,
        TransferFile file,
        int messageLimit,
        OwnershipFlag ownership,
        CancellationToken cancellationToken
    )
    {
        // A call that ended while the handler ran has nothing to receive the file.
        if (operation.ServerEnded)
        {
            return;
        }

        var contract =
            operation.Operation.File
            ?? throw new InvalidOperationException("Operation has no FileContract.");

        var maxChunk = MaxChunkBytes(messageLimit);
        var source = file.Stream;
        long? declared = source.CanSeek ? source.Length - source.Position : null;
        if (
            !contract.AllowsMediaType(file.ContentType)
            || (file.FileName is { } name && !FileContract.IsValidFileName(name))
            || declared is < 0
            || declared > contract.MaxFileBytes
        )
        {
            await operation
                .WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var writer = new ArrayBufferWriter<byte>();
        var headReason = ProtocolCodec.WriteFilePart(
            operation.Codec,
            writer,
            new FilePart.Head(declared, file.ContentType, file.FileName)
        );
        if (headReason != WireReason.None || writer.WrittenCount > messageLimit)
        {
            await operation
                .WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await operation
            .WriteMessageAsync(writer.WrittenMemory, cancellationToken)
            .ConfigureAwait(false);

        // One buffer for the whole file. A read abandoned at the deadline may still write into it, so it is not reused.
        var buffer = new byte[maxChunk];
        long written = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pendingRead = source
                .ReadAsync(buffer.AsMemory(0, maxChunk), cancellationToken)
                .AsTask();
            var cancelled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            Task finished;
            await using (
                cancellationToken
                    .Register(
                        static state => ((TaskCompletionSource)state!).TrySetResult(),
                        cancelled
                    )
                    .ConfigureAwait(false)
            )
            {
                finished = await Task.WhenAny(pendingRead, cancelled.Task).ConfigureAwait(false);
            }

            if (finished != pendingRead)
            {
                // The abandoned read owns the file from here: it disposes the file after the read.
                ownership.HandedOff = true;
                var abandoned = DisposeAfterReadAsync(file, new ValueTask<int>(pendingRead));
                // The token is cancelled already: this bounded wait is deliberately not cancelled by it,
                // and delayCts is cancelled as soon as abandoned finishes so no timer lingers.
                using var delayCts = new CancellationTokenSource();
                var unwound = await Task.WhenAny(
                        abandoned,
                        Task.Delay(CancelReadWait, delayCts.Token)
                    )
                    .ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
                if (unwound == abandoned)
                {
                    // A fault of the read or of the dispose is not discarded: it ends the write.
                    await abandoned.ConfigureAwait(false);
                }
                else
                {
                    // Still unwinding at the deadline: the write has ended, so a late fault goes to the host's report.
                    _ = abandoned.ContinueWith(
                        task => operation.ReportAbandonedFault(task.Exception!.GetBaseException()),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted
                            | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            var read = await pendingRead.ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            written += read;
            if (written > contract.MaxFileBytes || (declared is { } expected && written > expected))
            {
                await operation
                    .WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var offset = 0;
            while (offset < read)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(maxChunk, read - offset);
                await operation
                    .WriteDataAsync(buffer.AsMemory(offset, count), cancellationToken)
                    .ConfigureAwait(false);
                offset += count;
            }
        }

        if (declared is { } finalExpected && written != finalExpected)
        {
            await operation
                .WriteProblemAsync(ProblemCodes.InternalError, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads and discards the remaining frames of a <c>file-upload</c> request until <c>END</c>,
    /// judging each part with <paramref name="judge"/> (OT-SES-326). Returns the first protocol
    /// fault encountered, or <see langword="null"/> when the upload ended cleanly. A truncated
    /// upload (stream end, peer reset, or framing fault before <c>END</c>) resets the stream when
    /// needed and throws <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <param name="operation">The accepted upload call.</param>
    /// <param name="judge">The upload judge tracking order, counts, media types, and byte limits.</param>
    /// <param name="cancellationToken">Cancels reading from the stream.</param>
    public static async ValueTask<Problem?> DrainUploadAsync(
        OperationCall operation,
        FileTransferJudge judge,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(judge);
        while (true)
        {
            var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (raw.IsEmpty)
            {
                if (operation.Stream.PeerReset is null)
                {
                    await operation
                        .Stream.ResetAsync(StreamResetCode.FrameError, cancellationToken)
                        .ConfigureAwait(false);
                }

                throw new InvalidOperationException("Upload ended before END.");
            }

            // The operation message limit of this upload (OT-SES-328): a chunk over it is refused from its header.
            var frameReason = FrameCodec.TryRead(
                raw.Span,
                operation.Transport,
                operation.FileMessageLimitBytes,
                out var frame,
                out var consumed
            );
            if (frameReason == FrameReason.FrameTooLarge)
            {
                // OT-SES-340: a client MESSAGE or DATA refused from its length header is answered with PROBLEM 413
                // (caller WriteProblemAsync then STOP_SENDING too-large). Any other oversized frame resets.
                if (raw.Span[0] is (byte)FrameType.Message or (byte)FrameType.Data)
                {
                    return ProblemCodes.PayloadTooLarge;
                }

                await operation
                    .Stream.ResetAsync(StreamResetCode.TooLarge, cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(frameReason.ToCode());
            }

            if (operation.Stream.PeerReset is not null && frame is null)
            {
                throw new InvalidOperationException("Upload stream was reset before END.");
            }

            if (frameReason != FrameReason.None || frame is null || consumed != raw.Length)
            {
                await operation
                    .Stream.ResetAsync(StreamResetCode.FrameError, cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(frameReason.ToCode());
            }

            if (frame.Type == FrameType.End)
            {
                return judge.OnEnd();
            }

            if (frame.Type is not (FrameType.Message or FrameType.Data))
            {
                await operation
                    .Stream.ResetAsync(StreamResetCode.FrameError, cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException("Upload received an unexpected frame.");
            }

            FilePart part;
            if (frame.Type == FrameType.Data)
            {
                // OT-SES-114: the payload of a DATA is the raw bytes of the file; an empty one is refused by the judge (OT-SES-325).
                part = new FilePart.Chunk(frame.Payload);
            }
            else
            {
                var partReason = ProtocolCodec.ReadFilePart(
                    operation.Codec,
                    frame.Payload.Span,
                    out var head
                );
                if (partReason != WireReason.None || head is null)
                {
                    var code = partReason == WireReason.None ? WireReason.WrongType : partReason;
                    return ProblemCodes.Create(400, "invalid-data", code.ToCode());
                }

                part = head;
            }

            if (judge.OnPart(part) is { } problem)
            {
                return problem;
            }
        }
    }

    /// <summary>
    /// The files of a <c>file-upload</c> request, received from its streamed <see cref="FilePart"/> sequence (server
    /// side). Each file's <see cref="TransferFile.Stream"/> reads that file's bytes; the file is closed when the next
    /// one is requested or when the call ends. Unread bytes of a file are skipped when the next file is requested.
    /// </summary>
    public static async IAsyncEnumerable<TransferFile> OpenUpload(
        IAsyncEnumerable<FilePart> parts,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(parts);
        var cursor = new PartCursor(parts, cancellationToken);
        TransferFile? current = null;
        try
        {
            while (await cursor.NextHeadAsync().ConfigureAwait(false) is { } head)
            {
                if (current is not null)
                {
                    await current.DisposeAsync().ConfigureAwait(false);
                }

                current = new TransferFile(
                    new ReceivedFileStream(
                        cursor,
                        cursor.CurrentId,
                        head.ContentLength,
                        ownsCursor: false
                    ),
                    head.ContentType,
                    head.FileName
                );
                yield return current;
            }
        }
        finally
        {
            if (current is not null)
            {
                await current.DisposeAsync().ConfigureAwait(false);
            }

            await cursor.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the files of a client <c>file-upload</c> call as their <see cref="FilePart"/> sequence (client side): one
    /// <c>head</c> then the <c>chunk</c> parts of each file, read from its stream to the end before the next file is
    /// asked for. The caller's stream is not disposed here.
    /// </summary>
    public static async IAsyncEnumerable<FilePart> OpenUpload(
        IAsyncEnumerable<TransferFile> files,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(files);
        await foreach (var file in files.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await foreach (
                var part in WriteFileParts(file, cancellationToken).ConfigureAwait(false)
            )
            {
                yield return part;
            }
        }
    }

    /// <summary>
    /// Opens the file of a client <c>file-download</c> call from its streamed <see cref="FilePart"/> sequence. The
    /// returned file's stream reads the chunks; disposing the file ends the call's reading.
    /// </summary>
    public static async ValueTask<TransferFile> OpenDownload(
        IAsyncEnumerable<FilePart> parts,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(parts);
        PartCursor? cursor = null;
        try
        {
            cursor = new PartCursor(parts, cancellationToken);
            var head =
                await cursor.NextHeadAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException(ProblemCodes.FileDetail.TooFewFiles);
            var transfer = new TransferFile(
                new ReceivedFileStream(
                    cursor,
                    cursor.CurrentId,
                    head.ContentLength,
                    ownsCursor: true
                ),
                head.ContentType,
                head.FileName
            );
            cursor = null;
            return transfer;
        }
        finally
        {
            if (cursor is not null)
            {
                await cursor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async IAsyncEnumerable<FilePart> WriteFileParts(
        TransferFile file,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        var source = file.Stream;
        long? declared = source.CanSeek ? source.Length - source.Position : null;
        yield return new FilePart.Head(declared, file.ContentType, file.FileName);

        // Copy each read slice so callers that buffer yielded FilePart.Chunk values never observe overwrites.
        var buffer = new byte[MaxChunkBytes(SessionLimits.MessagePayload)];
        long sent = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            sent += read;
            if (declared is { } expected && sent > expected)
            {
                throw new InvalidOperationException(ProblemCodes.FileDetail.FileTooLong);
            }

            yield return new FilePart.Chunk(buffer.AsSpan(0, read).ToArray());
        }

        if (declared is { } finalExpected && sent != finalExpected)
        {
            throw new InvalidOperationException(ProblemCodes.FileDetail.FileTooShort);
        }
    }

    /// <summary>
    /// Finishes an abandoned read: the pending <c>ReadAsync</c> completes before the file is disposed.
    /// A fault of the read or of the dispose is not discarded; it faults the returned task.
    /// </summary>
    private static async Task DisposeAfterReadAsync(TransferFile file, ValueTask<int> pendingRead)
    {
        try
        {
            _ = await pendingRead.ConfigureAwait(false);
        }
        finally
        {
            await file.DisposeAsync().ConfigureAwait(false);
        }
    }
}
