// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Behaviour of <see cref="SessionFileStream"/> beyond the codec and judge unit checks in
/// <see cref="FileTransferTests"/>. A file's head is a <c>MESSAGE</c>; its bytes are <c>DATA</c> frames (OT-SES-113, OT-SES-114).
/// </summary>
internal sealed class SessionFileStreamTests
{
    [Test]
    public async Task WriteDownloadAsyncCancelsWhileTheChunkSourceIsIdle()
    {
        var stream = new StopSendingCodeTests.RecordingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        var idle = new IdleStream();
        await using var transfer = new TransferFile(idle, "application/pdf", "a.pdf");
        using var cancel = new CancellationTokenSource();
        var write = SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                cancel.Token
            )
            .AsTask();

        await idle.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);

        Exception? failure = null;
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            failure = ex;
        }

        Expect.That(
            failure is OperationCanceledException,
            $"expected OperationCanceledException, got {failure}"
        );
        Expect.That(stream.ProblemFrame.IsEmpty, "cancellation while idle must not answer PROBLEM");
    }

    /// <summary>
    /// The server side (<c>OpenUpload(parts)</c>) and the client writer (<c>OpenUpload(files)</c>) are inverses: the
    /// parts written from the files that were read give the same heads and chunks back.
    /// </summary>
    [Test]
    public async Task OpenUploadAndTheWriterRoundTripTheFileParts()
    {
        var wire = new List<FilePart>
        {
            new FilePart.Head(5, "application/pdf", "a.pdf"),
            new FilePart.Chunk("hello"u8.ToArray()),
            new FilePart.Head(2, "text/plain", "b.txt"),
            new FilePart.Chunk("hi"u8.ToArray()),
        };

        var copies = new List<TransferFile>();
        await foreach (
            var file in SessionFileStream
                .OpenUpload(ToParts(wire), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            var bytes = await ReadAllAsync(file.Stream).ConfigureAwait(false);
            copies.Add(new TransferFile(new MemoryStream(bytes), file.ContentType, file.FileName));
        }

        Expect.That(copies.Count == 2, $"file count {copies.Count}");

        var rewired = new List<FilePart>();
        await foreach (
            var part in SessionFileStream
                .OpenUpload(ToFiles(copies), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            rewired.Add(
                part is FilePart.Chunk chunk ? new FilePart.Chunk(chunk.Data.ToArray()) : part
            );
        }

        Expect.That(rewired.Count == 4, $"wire parts {rewired.Count}");
        Expect.That(
            rewired[0]
                is FilePart.Head
                {
                    ContentLength: 5,
                    ContentType: "application/pdf",
                    FileName: "a.pdf"
                },
            "wire head 0"
        );
        Expect.That(
            rewired[1] is FilePart.Chunk c0 && c0.Data.Span.SequenceEqual("hello"u8),
            "wire chunk 0"
        );
        Expect.That(
            rewired[2]
                is FilePart.Head { ContentLength: 2, ContentType: "text/plain", FileName: "b.txt" },
            "wire head 1"
        );
        Expect.That(
            rewired[3] is FilePart.Chunk c1 && c1.Data.Span.SequenceEqual("hi"u8),
            "wire chunk 1"
        );
    }

    /// <summary>operations.json::file-upload-empty-file-without-a-request — head length 0, no chunks.</summary>
    [Test]
    public async Task OpenUploadEmptyFileIsAHeadWithNoChunks()
    {
        async IAsyncEnumerable<FilePart> Parts()
        {
            yield return new FilePart.Head(0, "application/pdf", null);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        var count = 0;
        await foreach (
            var file in SessionFileStream
                .OpenUpload(Parts(), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            count++;
            Expect.That(file.Stream.Length == 0, "empty file declares length 0");
            Expect.That(file.ContentType == "application/pdf", "empty file keeps its media type");
            var bytes = await ReadAllAsync(file.Stream).ConfigureAwait(false);
            Expect.That(bytes.Length == 0, "empty file has no bytes");
        }

        Expect.That(count == 1, $"exactly one file, got {count}");
    }

    /// <summary>operations.json::file-download-with-a-request — download write path is independent of the request frame.</summary>
    [Test]
    public async Task FileDownloadWithARequest_WritePathIsUnchanged()
    {
        var stream = new CountingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/export",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        // Request was already consumed by the dispatcher; WriteDownloadAsync only emits the file.
        await using var transfer = new TransferFile(
            new MemoryStream("hello"u8.ToArray()),
            "application/pdf",
            "a.pdf"
        );
        await SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(stream.Messages == 1, $"head MESSAGEs {stream.Messages}");
        Expect.That(stream.Datas == 1, $"DATA frames {stream.Datas}");
        Expect.That(stream.Ends == 1, $"ends {stream.Ends}");
    }

    /// <summary>operations.json::file-upload-at-the-limits — one file at maxFileBytes / maxTotalBytes.</summary>
    [Test]
    public async Task OpenUploadAtTheLimitsYieldsTheExactLengthFile()
    {
        static async IAsyncEnumerable<FilePart> Parts()
        {
            yield return new FilePart.Head(5, "application/pdf", "a.pdf");
            yield return new FilePart.Chunk("hello"u8.ToArray());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        var contract = FileContract.ForUpload(
            ["application/pdf"],
            maxFileBytes: 5,
            maxTotalBytes: 5,
            maxFiles: 1
        );
        var judge = new FileTransferJudge(contract, isDownload: false);
        Expect.That(
            judge.OnPart(new FilePart.Head(5, "application/pdf", "a.pdf")) is null,
            "at-limit head"
        );
        Expect.That(
            judge.OnPart(new FilePart.Chunk("hello"u8.ToArray())) is null,
            "at-limit chunk"
        );
        Expect.That(judge.OnEnd() is null, "at-limit end");

        var files = 0;
        await foreach (
            var file in SessionFileStream
                .OpenUpload(Parts(), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            files++;
            var bytes = await ReadAllAsync(file.Stream).ConfigureAwait(false);
            Expect.That(bytes.Length == 5, "exact length");
        }

        Expect.That(files == 1, "one file at the limits");
    }

    /// <summary>operations.json::file-download-session — head, one chunk, END via WriteDownloadAsync.</summary>
    [Test]
    public async Task FileDownloadSession_WritesHeadChunkAndEnd()
    {
        var stream = new CountingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/get/{id}",
            CallShape.FileDownload,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        await using var transfer = new TransferFile(
            new MemoryStream("hello"u8.ToArray()),
            "application/pdf",
            "a.pdf"
        );
        await SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(stream.Messages == 1, $"head MESSAGEs {stream.Messages}");
        Expect.That(stream.Datas == 1, $"DATA frames {stream.Datas}");
        Expect.That(stream.Ends == 1, $"ends {stream.Ends}");
    }

    /// <summary>operations.json::file-download-empty-file — head with length 0 and no chunk.</summary>
    [Test]
    public async Task FileDownloadEmptyFile_WritesHeadAndEndOnly()
    {
        var stream = new CountingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/get/{id}",
            CallShape.FileDownload,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        await using var transfer = new TransferFile(new MemoryStream(), "application/pdf");
        await SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(stream.Messages == 1, $"messages {stream.Messages}");
        Expect.That(stream.Datas == 0, $"no DATA for an empty file, got {stream.Datas}");
        Expect.That(stream.Ends == 1, $"ends {stream.Ends}");
    }

    [Test]
    public async Task WriteDownloadAsyncWritesEndForAFiniteChunkSequence()
    {
        var stream = new CountingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        await using var transfer = new TransferFile(
            new MemoryStream("hello"u8.ToArray()),
            "application/pdf",
            "a.pdf"
        );
        await SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(stream.Messages == 1, $"expected one head MESSAGE, got {stream.Messages}");
        Expect.That(stream.Datas == 1, $"expected one DATA, got {stream.Datas}");
        Expect.That(stream.Ends == 1, $"expected one END, got {stream.Ends}");
        Expect.That(stream.Problems == 0, $"unexpected PROBLEM count {stream.Problems}");
    }

    [Test]
    public async Task OpenUploadCopiesEachYieldedChunkSlice()
    {
        var chunkSize = SessionFileStream.MaxChunkBytes(SessionLimits.MessagePayload);
        var payload = new byte[chunkSize * 2 + 13];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        static async IAsyncEnumerable<TransferFile> Files(byte[] data)
        {
            await using var ms = new MemoryStream(data, writable: false);
            await using var transfer = new TransferFile(ms, "application/octet-stream", "big.bin");
            yield return transfer;
            await Task.CompletedTask.ConfigureAwait(false);
        }

        var buffered = new List<FilePart.Chunk>();
        await foreach (
            var part in SessionFileStream
                .OpenUpload(Files(payload), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            if (part is FilePart.Chunk chunk)
            {
                buffered.Add(chunk);
            }
        }

        Expect.That(buffered.Count == 3, $"expected 3 chunks, got {buffered.Count}");
        var reassembled = buffered.SelectMany(c => c.Data.ToArray()).ToArray();
        Expect.That(
            reassembled.SequenceEqual(payload),
            "buffered chunks were overwritten by subsequent reads"
        );
    }

    [Test]
    public async Task ReceivedFileStreamReadAsyncHonoursCancellationToken()
    {
        var gate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var disposed = false;

        async IAsyncEnumerable<FilePart> BlockedParts()
        {
            try
            {
                yield return new FilePart.Head(4, "text/plain", "a.txt");
                _ = await gate.Task.ConfigureAwait(false);
                yield return new FilePart.Chunk("test"u8.ToArray());
            }
            finally
            {
                disposed = true;
            }
        }

        await using var file = await SessionFileStream
            .OpenDownload(BlockedParts(), CancellationToken.None)
            .ConfigureAwait(false);

        using var alreadyCancelled = new CancellationTokenSource();
        await alreadyCancelled.CancelAsync().ConfigureAwait(false);
        var threwEarly = false;
        try
        {
            _ = await file
                .Stream.ReadAsync(new byte[4], alreadyCancelled.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threwEarly = true;
        }

        Expect.That(threwEarly, "ReadAsync did not honour already-cancelled token");

        using var perRead = new CancellationTokenSource();
        var readTask = file.Stream.ReadAsync(new byte[4], perRead.Token).AsTask();
        await perRead.CancelAsync().ConfigureAwait(false);
        var threwPending = false;
        try
        {
            _ = await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threwPending = true;
        }

        Expect.That(threwPending, "ReadAsync did not cancel in-flight MoveNextAsync");
        gate.SetResult(true);
        await file.DisposeAsync().ConfigureAwait(false);
        Expect.That(
            disposed,
            "parts enumerator was not disposed cleanly after cancelled ReadAsync"
        );
    }

    [Test]
    public async Task ReceivedFileStreamDisposeCancelsStalledSourceWithoutHanging()
    {
        var disposed = false;

        async IAsyncEnumerable<FilePart> StalledParts(
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            try
            {
                yield return new FilePart.Head(4, "text/plain", "stalled.txt");
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                yield return new FilePart.Chunk("late"u8.ToArray());
            }
            finally
            {
                disposed = true;
            }
        }

        await using var file = await SessionFileStream
            .OpenDownload(StalledParts(), CancellationToken.None)
            .ConfigureAwait(false);

        using var perRead = new CancellationTokenSource();
        var readTask = file.Stream.ReadAsync(new byte[4], perRead.Token).AsTask();
        await perRead.CancelAsync().ConfigureAwait(false);
        var threw = false;
        try
        {
            _ = await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            threw = true;
        }

        Expect.That(threw, "per-read cancellation did not cancel ReadAsync");
        await file.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Expect.That(disposed, "PartCursor did not cancel and dispose the stalled source");
    }

    [Test]
    public async Task OpenUploadDrainsASkippedFileWithoutSpinning()
    {
        static async IAsyncEnumerable<FilePart> Parts()
        {
            yield return new FilePart.Head(6, "application/pdf", "skip.pdf");
            yield return new FilePart.Chunk("abcdef"u8.ToArray());
            yield return new FilePart.Head(2, "text/plain", "keep.txt");
            yield return new FilePart.Chunk("ok"u8.ToArray());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        var seen = new List<string>();
        var kept = new List<byte>();
        await foreach (
            var file in SessionFileStream
                .OpenUpload(Parts(), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            seen.Add(file.ContentType);
            if (file.ContentType == "application/pdf")
            {
                // The unread bytes of this file are skipped when the next file is asked for (OT-SES-325).
                continue;
            }

            kept.AddRange(await ReadAllAsync(file.Stream).ConfigureAwait(false));
        }

        Expect.That(seen.Count == 2, $"expected 2 files, got {seen.Count}");
        Expect.That(seen[0] == "application/pdf" && seen[1] == "text/plain", "both heads yielded");
        Expect.That(kept.ToArray().AsSpan().SequenceEqual("ok"u8), "kept file bytes intact");
    }

    [Test]
    public async Task OpenUploadSkipsTheUnreadBytesOfAPartlyReadFile()
    {
        static async IAsyncEnumerable<FilePart> Parts()
        {
            yield return new FilePart.Head(6, "application/pdf", "sniff.pdf");
            yield return new FilePart.Chunk("abc"u8.ToArray());
            yield return new FilePart.Chunk("def"u8.ToArray());
            yield return new FilePart.Head(2, "text/plain", "next.txt");
            yield return new FilePart.Chunk("hi"u8.ToArray());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        var sniffed = new List<byte>();
        var next = new List<byte>();
        await foreach (
            var file in SessionFileStream
                .OpenUpload(Parts(), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            if (file.ContentType == "application/pdf")
            {
                var buffer = new byte[3];
                var read = await file
                    .Stream.ReadAsync(buffer.AsMemory(0, 3), CancellationToken.None)
                    .ConfigureAwait(false);
                sniffed.AddRange(buffer.AsSpan(0, read).ToArray());
                continue;
            }

            next.AddRange(await ReadAllAsync(file.Stream).ConfigureAwait(false));
        }

        Expect.That(sniffed.ToArray().AsSpan().SequenceEqual("abc"u8), "first chunk sniffed");
        Expect.That(next.ToArray().AsSpan().SequenceEqual("hi"u8), "second file intact");
    }

    [Test]
    public async Task WriteDownloadAsyncPassesCancellationTokenAndDisposesAfterPendingMove()
    {
        var stream = new StopSendingCodeTests.RecordingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        var source = new TrackingIdleStream();
        await using var transfer = new TransferFile(source, "application/pdf", "a.pdf");
        using var cancel = new CancellationTokenSource();
        var write = SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                cancel.Token
            )
            .AsTask();

        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            source.ReceivedToken.CanBeCanceled,
            "WriteDownloadAsync must pass the caller's CancellationToken to the file's read (M1)"
        );

        await cancel.CancelAsync().ConfigureAwait(false);
        var cancelled = false;
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "WriteDownloadAsync must cancel");
        Expect.That(source.ReceivedToken.IsCancellationRequested, "source token cancelled");
        Expect.That(
            !source.DisposedWhileReadPending,
            "the file must not be disposed while its ReadAsync is still pending (M1)"
        );

        source.Release.TrySetResult();
        await source.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    [Test]
    public void FileDownloadOperationDescriptorIsLongLived()
    {
        var download = new OperationDescriptor(
            "v1/files/get/{id}",
            CallShape.FileDownload,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["member"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        Expect.That(download.IsLongLived, "file-download must be long-lived (OT-SES-253, H5)");
    }

    [Test]
    public async Task RefreshDemotesEndsRoleGatedDownloadAndKeepsAnonymousDownload_OtSes253()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var duplex = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var catalog = new FileTestCatalog();
        var gatedStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var anonStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var anonRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handler = new FileTestHandler(
            async (call, ct) =>
            {
                if (call.Operation.Key == "v1/files/gated")
                {
                    await call.WriteMessageAsync(
                            EncodeFilePart(
                                call.Codec,
                                new FilePart.Head(5, "application/pdf", "a.pdf")
                            ),
                            ct
                        )
                        .ConfigureAwait(false);
                    gatedStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    return;
                }

                if (call.Operation.Key == "v1/files/public")
                {
                    await call.WriteMessageAsync(
                            EncodeFilePart(
                                call.Codec,
                                new FilePart.Head(2, "application/pdf", "p.pdf")
                            ),
                            ct
                        )
                        .ConfigureAwait(false);
                    anonStarted.TrySetResult();
                    await anonRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                    await call.WriteDataAsync("ok"u8.ToArray(), ct).ConfigureAwait(false);
                    await call.WriteEndAsync(ct).ConfigureAwait(false);
                }
            }
        );
        var options = new SessionOptions { TimeProvider = time, AllowAnonymous = true };
        await using var server = new SessionServer(
            duplex.Server,
            options,
            new FixtureValidator(),
            catalog,
            handler
        );
        server.Start();

        var control = duplex.Client.Control;
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Hello,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("1.0"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Authenticate,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var serverHello = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"server hello, got {serverHello?.Type}"
        );
        var authenticated = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"AUTHENTICATED after the handshake, got {authenticated?.Type}"
        );

        var gated = await duplex
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await gated
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Open,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteOpen(c, o, new Open("v1/files/gated", []))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await gated
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await gated.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        var anon = await duplex
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await anon.WriteAsync(
                FrameBytes.Encode(
                    FrameType.Open,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteOpen(c, o, new Open("v1/files/public", []))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await anon.WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await anon.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await gatedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await anonStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _ = await ReadNextFrameAsync(gated, duplex.Client.Transport).ConfigureAwait(false);
        _ = await ReadNextFrameAsync(anon, duplex.Client.Transport).ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(150));
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Refresh,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteRefresh(c, o, new Refresh("member-demoted"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var refreshed = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

        var gatedNext = await ReadNextFrameAsync(gated, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(
            gatedNext is { Type: FrameType.Problem },
            $"expected PROBLEM 403 on demoted file-download, got {gatedNext?.Type}"
        );
        var reason = ProtocolCodec.ReadProblem(
            duplex.Client.Codec,
            gatedNext!.Payload.Span,
            out var problem
        );
        Expect.That(reason == WireReason.None && problem?.Status == 403, "expected 403");

        anonRelease.TrySetResult();
        var anonChunk = await ReadNextFrameAsync(anon, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        var anonEnd = await ReadNextFrameAsync(anon, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(anonChunk is { Type: FrameType.Data }, "anonymous download kept running");
        Expect.That(anonEnd is { Type: FrameType.End }, "anonymous download finished with END");
    }

    [Test]
    public async Task ShortFileDownloadHandlerReturnWritesProblem500NotEnd_OtSes334()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var duplex = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var handler = new FileTestHandler(
            async (call, ct) =>
            {
                await call.WriteMessageAsync(
                        EncodeFilePart(
                            call.Codec,
                            new FilePart.Head(10, "application/pdf", "short.pdf")
                        ),
                        ct
                    )
                    .ConfigureAwait(false);
                // Return early without writing the declared 10 bytes (L1).
            }
        );
        await using var server = new SessionServer(
            duplex.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new FileTestCatalog(),
            handler
        );
        server.Start();

        var control = duplex.Client.Control;
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Hello,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("1.0"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Authenticate,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var serverHello = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"server hello, got {serverHello?.Type}"
        );
        var authenticated = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"AUTHENTICATED after the handshake, got {authenticated?.Type}"
        );

        var stream = await duplex
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Open,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteOpen(c, o, new Open("v1/files/gated", []))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        var head = await ReadNextFrameAsync(stream, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(head is { Type: FrameType.Message }, "head frame");
        var terminal = await ReadNextFrameAsync(stream, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(
            terminal is { Type: FrameType.Problem },
            $"expected PROBLEM 500 for short download return, got {terminal?.Type}"
        );
        var reason = ProtocolCodec.ReadProblem(
            duplex.Client.Codec,
            terminal!.Payload.Span,
            out var problem
        );
        Expect.That(reason == WireReason.None && problem?.Status == 500, "expected 500");
    }

    [Test]
    public async Task WriteDownloadAsyncWaitsForCooperatingPendingMoveBeforeReturning_M5()
    {
        var stream = new StopSendingCodeTests.RecordingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        var source = new CooperatingPendingReadStream();
        await using var transfer = new TransferFile(source, "application/pdf", "a.pdf");
        using var cancel = new CancellationTokenSource();
        var write = SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                cancel.Token
            )
            .AsTask();

        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await Task.Yield();
        Expect.That(!write.IsCompleted, "WriteDownloadAsync must wait for pending read to finish");
        source.Release.TrySetResult();

        var cancelled = false;
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "WriteDownloadAsync must cancel");
        Expect.That(
            source.Disposed.Task.IsCompleted,
            "WriteDownloadAsync must finish disposing the file before returning (M5)"
        );
    }

    [Test]
    public async Task WriteDownloadAsyncSurfacesAFaultOfTheAbandonedRead()
    {
        var source = new CooperatingPendingReadStream
        {
            ReleaseFault = new InvalidOperationException("late read fault"),
        };
        var fault = await AbandonedDownloadFaultAsync(source).ConfigureAwait(false);
        Expect.That(
            fault == "late read fault",
            $"the abandoned read's fault must surface, got {fault ?? "no fault"}"
        );
        Expect.That(
            source.Disposed.Task.IsCompleted,
            "the file must still be disposed after its read faulted"
        );
    }

    [Test]
    public async Task WriteDownloadAsyncSurfacesAFaultOfTheAbandonedDispose()
    {
        var source = new CooperatingPendingReadStream
        {
            DisposeFault = new InvalidOperationException("late dispose fault"),
        };
        var fault = await AbandonedDownloadFaultAsync(source).ConfigureAwait(false);
        Expect.That(
            fault == "late dispose fault",
            $"the abandoned dispose's fault must surface, got {fault ?? "no fault"}"
        );
    }

    [Test]
    public async Task WriteDownloadAsyncReportsAFaultThatLandsAfterItGaveUpWaiting()
    {
        var stream = new StopSendingCodeTests.RecordingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var call = StopSendingCodeTests.Call(stream, operation, ex => reported.TrySetResult(ex));
        var source = new CooperatingPendingReadStream
        {
            ReleaseFault = new InvalidOperationException("late timeout fault"),
        };
        await using var transfer = new TransferFile(source, "application/pdf", "a.pdf");
        using var cancel = new CancellationTokenSource();
        var write = SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                cancel.Token
            )
            .AsTask();

        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);

        // The write waits its bounded time (5 s) for the pending read, then gives up and cancels.
        var cancelled = false;
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "the write must give up waiting and cancel");
        source.Release.TrySetResult();
        var late = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Expect.That(
            late.Message == "late timeout fault",
            $"the late fault must reach the host's report, got {late.Message}"
        );
    }

    /// <summary>
    /// Cancels a download while its first read is pending, releases the read, and returns the message of the
    /// <see cref="InvalidOperationException"/> the write ends with, or <see langword="null"/> when it ends without one.
    /// </summary>
    private static async Task<string?> AbandonedDownloadFaultAsync(
        CooperatingPendingReadStream source
    )
    {
        var stream = new StopSendingCodeTests.RecordingTerminalStream();
        var operation = new OperationDescriptor(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );
        var call = StopSendingCodeTests.Call(stream, operation);
        await using var transfer = new TransferFile(source, "application/pdf", "a.pdf");
        using var cancel = new CancellationTokenSource();
        var write = SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                cancel.Token
            )
            .AsTask();

        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await Task.Yield();
        source.Release.TrySetResult();

        string? fault = null;
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            fault = ex.Message;
        }

        return fault;
    }

    [Test]
    public async Task DrainUploadAsyncDiscardsValidPartsReportsFaultAndRefusesTruncation()
    {
        var contract = FileContract.ForUpload(
            ["text/plain"],
            maxFileBytes: 16,
            maxTotalBytes: 32,
            minFiles: 1,
            maxFiles: 2
        );
        var descriptor = new OperationDescriptor(
            "v1/files/import",
            CallShape.FileUpload,
            [],
            ["member"],
            file: contract
        );

        // Clean upload: a head MESSAGE, its bytes in DATA, then END returns null.
        var validFrames = new List<ReadOnlyMemory<byte>>
        {
            FrameBytes.Encode(
                new SessionFrame(
                    FrameType.Message,
                    EncodeFilePart(
                        SessionCodecKind.Json,
                        new FilePart.Head(2, "text/plain", "a.txt")
                    )
                )
            ),
            FrameBytes.Encode(new SessionFrame(FrameType.Data, "hi"u8.ToArray())),
            FrameBytes.Encode(SessionFrame.End),
        };
        var validStream = new ScriptedReadStream(validFrames);
        var validCall = StopSendingCodeTests.Call(validStream, descriptor);
        var validFault = await SessionFileStream
            .DrainUploadAsync(
                validCall,
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(validFault is null, $"expected null, got {validFault?.Title}");

        // Protocol fault returns the first fault problem: DATA before any head (OT-SES-325, file-order).
        var badFrames = new List<ReadOnlyMemory<byte>>
        {
            FrameBytes.Encode(new SessionFrame(FrameType.Data, "x"u8.ToArray())),
            FrameBytes.Encode(SessionFrame.End),
        };
        var badStream = new ScriptedReadStream(badFrames);
        var badCall = StopSendingCodeTests.Call(badStream, descriptor);
        var badFault = await SessionFileStream
            .DrainUploadAsync(
                badCall,
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(
            badFault is { Status: 400, Title: "invalid-data", Detail: "data-before-head" },
            $"expected data-before-head fault, got {badFault?.Title}/{badFault?.Detail}"
        );

        // An empty DATA is refused as empty-data (OT-SES-114, OT-SES-325).
        var emptyFrames = new List<ReadOnlyMemory<byte>>
        {
            FrameBytes.Encode(
                new SessionFrame(
                    FrameType.Message,
                    EncodeFilePart(
                        SessionCodecKind.Json,
                        new FilePart.Head(2, "text/plain", "a.txt")
                    )
                )
            ),
            FrameBytes.Encode(new SessionFrame(FrameType.Data, ReadOnlyMemory<byte>.Empty)),
            FrameBytes.Encode(SessionFrame.End),
        };
        var emptyCall = StopSendingCodeTests.Call(new ScriptedReadStream(emptyFrames), descriptor);
        var emptyFault = await SessionFileStream
            .DrainUploadAsync(
                emptyCall,
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(
            emptyFault is { Status: 400, Title: "invalid-data", Detail: "empty-data" },
            $"expected empty-data fault for an empty DATA, got {emptyFault?.Title}/{emptyFault?.Detail}"
        );

        // Truncated upload (no END) resets with FrameError and throws InvalidOperationException.
        var shortFrames = new List<ReadOnlyMemory<byte>>
        {
            FrameBytes.Encode(
                new SessionFrame(
                    FrameType.Message,
                    EncodeFilePart(
                        SessionCodecKind.Json,
                        new FilePart.Head(2, "text/plain", "a.txt")
                    )
                )
            ),
        };
        var shortStream = new ScriptedReadStream(shortFrames);
        var shortCall = StopSendingCodeTests.Call(shortStream, descriptor);
        await ExpectInvalidOperationAsync(() =>
                SessionFileStream
                    .DrainUploadAsync(
                        shortCall,
                        new FileTransferJudge(contract, isDownload: false),
                        CancellationToken.None
                    )
                    .AsTask()
            )
            .ConfigureAwait(false);
        Expect.That(
            shortStream.ResetCode == StreamResetCode.FrameError,
            $"expected FrameError reset on truncation, got {shortStream.ResetCode}"
        );

        // OT-SES-340: an oversized MESSAGE length header returns PayloadTooLarge (no reset here).
        var oversizedMessage = Convert.FromHexString("1180400001");
        var oversizedStream = new ScriptedReadStream(
            new List<ReadOnlyMemory<byte>> { oversizedMessage }
        );
        var oversizedCall = StopSendingCodeTests.Call(oversizedStream, descriptor);
        var oversizedFault = await SessionFileStream
            .DrainUploadAsync(
                oversizedCall,
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(
            ReferenceEquals(oversizedFault, ProblemCodes.PayloadTooLarge),
            $"expected PayloadTooLarge, got {oversizedFault?.Title}/{oversizedFault?.Detail}"
        );
        Expect.That(
            oversizedStream.ResetCode is null,
            $"MESSAGE frame-too-large must not reset here, got {oversizedStream.ResetCode}"
        );
    }

    /// <summary>
    /// OT-SES-328 and OT-SES-340: the operation message limit is the only hard limit of a <c>DATA</c>, and it is the
    /// server's <c>fileMessageLimitBytes</c>. A <c>DATA</c> carries raw bytes (OT-SES-114), so a payload of 98,305 bytes is
    /// over the floor of 98,304 and is refused 413 from its length header there, while the default 4 MiB accepts it as a
    /// whole upload. A payload of 65,536 bytes (the size OT-SES-328 recommends) fits at the floor.
    /// </summary>
    [Test]
    public async Task OtSes328_AnUploadDataOverTheOperationLimitIsRefusedFromItsHeader()
    {
        var contract = FileContract.ForUpload(
            ["text/plain"],
            maxFileBytes: 1 << 20,
            maxTotalBytes: 1 << 20,
            minFiles: 1,
            maxFiles: 1
        );
        var descriptor = new OperationDescriptor(
            "v1/files/import",
            CallShape.FileUpload,
            [],
            ["member"],
            file: contract
        );
        static List<ReadOnlyMemory<byte>> Upload(byte[] data) =>
            [
                FrameBytes.Encode(
                    new SessionFrame(
                        FrameType.Message,
                        EncodeFilePart(
                            SessionCodecKind.Json,
                            new FilePart.Head(data.Length, "text/plain", "a.txt")
                        )
                    )
                ),
                FrameBytes.Encode(new SessionFrame(FrameType.Data, data)),
                FrameBytes.Encode(SessionFrame.End),
            ];

        var over = new byte[98_305];
        var refused = await SessionFileStream
            .DrainUploadAsync(
                StopSendingCodeTests.Call(
                    new ScriptedReadStream(Upload(over)),
                    descriptor,
                    fileMessageLimitBytes: 98_304
                ),
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(
            ReferenceEquals(refused, ProblemCodes.PayloadTooLarge),
            $"expected PayloadTooLarge at the floor, got {refused?.Status}/{refused?.Title}"
        );

        var whole = await SessionFileStream
            .DrainUploadAsync(
                StopSendingCodeTests.Call(new ScriptedReadStream(Upload(over)), descriptor),
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(whole is null, $"expected the default limit to accept, got {whole?.Title}");

        var sixtyFourKiB = new byte[65_536];
        var fits = await SessionFileStream
            .DrainUploadAsync(
                StopSendingCodeTests.Call(
                    new ScriptedReadStream(Upload(sixtyFourKiB)),
                    descriptor,
                    fileMessageLimitBytes: 98_304
                ),
                new FileTransferJudge(contract, isDownload: false),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(fits is null, $"a 65,536-byte DATA must fit at the floor, got {fits?.Title}");
    }

    [Test]
    public async Task FileDownloadSessionExpires_RefreshScenario()
    {
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "refresh.json")
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var scenario = document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "file-download-session-expires");
        var steps = scenario.GetProperty("steps").EnumerateArray().ToList();
        var hold = steps[0].GetProperty("file");
        var contentType = hold.GetProperty("contentType").GetString()!;
        var fileName = hold.GetProperty("fileName").GetString();
        var contentLength = hold.GetProperty("contentLength").GetInt64();
        var chunkBytes = Convert.FromBase64String(hold.GetProperty("chunks")[0].GetString()!);
        var openStep = steps[1].GetProperty("frame");
        var operationKey = openStep.GetProperty("operation").GetString()!;
        var id = Guid.Parse(openStep.GetProperty("parameters").GetProperty("id").GetString()!);
        var advanceMs = steps
            .Single(s => s.GetProperty("actor").GetString() == "clock")
            .GetProperty("advanceMs")
            .GetInt64();
        var expectedClose = steps
            .Single(s => s.TryGetProperty("close", out _))
            .GetProperty("close")
            .GetString()!;
        Expect.That(expectedClose == "auth-expired", expectedClose);

        var time = new ManualTimeProvider(SessionHarness.Start);
        var duplex = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FileTestHandler(
            async (call, ct) =>
            {
                await call.WriteMessageAsync(
                        EncodeFilePart(
                            call.Codec,
                            new FilePart.Head(contentLength, contentType, fileName)
                        ),
                        ct
                    )
                    .ConfigureAwait(false);
                await call.WriteDataAsync(chunkBytes, ct).ConfigureAwait(false);
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
        );
        await using var server = new SessionServer(
            duplex.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new RefreshFileCatalog(),
            handler
        );
        server.Start();

        var control = duplex.Client.Control;
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Hello,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("1.0"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await control
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Authenticate,
                    duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate("member"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var serverHello = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"server hello, got {serverHello?.Type}"
        );
        var authenticated = await ReadNextFrameAsync(control, duplex.Client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"AUTHENTICATED after the handshake, got {authenticated?.Type}"
        );

        var stream = await duplex
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Open,
                    duplex.Client.Codec,
                    (c, o) =>
                        ProtocolCodec.WriteOpen(
                            c,
                            o,
                            new Open(
                                operationKey,
                                [new OpenParameter("id", new SlotValue.UuidValue(id))]
                            )
                        )
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var head = await ReadNextFrameAsync(stream, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        var chunk = await ReadNextFrameAsync(stream, duplex.Client.Transport)
            .WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        Expect.That(head is { Type: FrameType.Message }, "head frame");
        Expect.That(chunk is { Type: FrameType.Data }, "chunk frame");

        time.Advance(TimeSpan.FromMilliseconds(advanceMs));
        await duplex.Server.WhenClosed.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var got = server.CloseCode ?? duplex.Server.CloseCode;
        Expect.That(got == SessionCloseCode.AuthExpired, $"expected AuthExpired close, got {got}");
    }

    private static async Task ExpectInvalidOperationAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new InvalidOperationException("InvalidOperationException was not thrown");
    }

    private sealed class RefreshFileCatalog : IOperationCatalog
    {
        private static readonly OperationDescriptor GetFile = new(
            "v1/files/get/{id}",
            CallShape.FileDownload,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["member"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            operation = key == "v1/files/get/{id}" ? GetFile : null;
            return operation is not null;
        }
    }

    /// <summary>
    /// A file source that is not seekable, so its head declares no length. Its reads are the ones the test controls.
    /// </summary>
    private abstract class StubStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    /// <summary>A read that never completes and ignores the caller's token: the idle case cancellation must still observe.</summary>
    private sealed class IdleStream : StubStream
    {
        private readonly TaskCompletionSource _never = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            await _never.Task.ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class CooperatingPendingReadStream : StubStream
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, the pending read throws this once it is released.</summary>
        internal Exception? ReleaseFault { get; init; }

        /// <summary>When set, disposing the file throws this.</summary>
        internal Exception? DisposeFault { get; init; }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            if (ReleaseFault is { } fault)
            {
                throw fault;
            }

            return 0;
        }

        public override async ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            if (DisposeFault is { } fault)
            {
                throw fault;
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ScriptedReadStream(IReadOnlyList<ReadOnlyMemory<byte>> frames)
        : IDuplexStream
    {
        private int _index;

        internal StreamResetCode? ResetCode { get; private set; }

        public StreamResetCode? PeerReset => null;

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return _index < frames.Count
                ? ValueTask.FromResult(frames[_index++])
                : ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
        }

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken)
        {
            ResetCode = code;
            return ValueTask.CompletedTask;
        }

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => ValueTask.CompletedTask;
    }

    private static async IAsyncEnumerable<FilePart> ToParts(IReadOnlyList<FilePart> parts)
    {
        foreach (var part in parts)
        {
            yield return part;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<TransferFile> ToFiles(IReadOnlyList<TransferFile> files)
    {
        foreach (var file in files)
        {
            yield return file;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var sink = new MemoryStream();
        await stream.CopyToAsync(sink).ConfigureAwait(false);
        return sink.ToArray();
    }

    private static byte[] EncodeFilePart(SessionCodecKind codec, FilePart part)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteFilePart(codec, writer, part);
        Expect.That(reason == WireReason.None, $"encode FilePart {reason}");
        return writer.WrittenMemory.ToArray();
    }

    private static async Task<SessionFrame?> ReadNextFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            transport,
            SessionLimits.FileMessageLimitBytes,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None, $"read frame {reason}");
        return frame;
    }

    private sealed class FileTestCatalog : IOperationCatalog
    {
        private static readonly OperationDescriptor Gated = new(
            "v1/files/gated",
            CallShape.FileDownload,
            [],
            ["member"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );

        private static readonly OperationDescriptor Public = new(
            "v1/files/public",
            CallShape.FileDownload,
            [],
            null,
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );

        public string Version => "1.0";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            operation = key switch
            {
                "v1/files/gated" => Gated,
                "v1/files/public" => Public,
                _ => null,
            };
            return operation is not null;
        }
    }

    private sealed class FileTestHandler(Func<OperationCall, CancellationToken, ValueTask> handle)
        : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => handle(operation, cancellationToken);
    }

    /// <summary>
    /// A file source whose first read never completes until the test releases it. It records the token it was read with,
    /// whether it was disposed while the read was pending, and when it was disposed.
    /// </summary>
    private sealed class TrackingIdleStream : StubStream
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancellationToken ReceivedToken { get; private set; }

        internal bool ReadCompleted { get; private set; }

        internal bool DisposedWhileReadPending { get; private set; }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken
        )
        {
            ReceivedToken = cancellationToken;
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            ReadCompleted = true;
            return 0;
        }

        public override ValueTask DisposeAsync()
        {
            if (!ReadCompleted)
            {
                DisposedWhileReadPending = true;
            }

            Disposed.TrySetResult();
            return base.DisposeAsync();
        }
    }

    // OT-SES-324: the file is released on every path, not only after a head that was written.
    [Test]
    public async Task OtSes324_AFileIsReleasedWhenTheHeadIsRefused()
    {
        var stream = new CountingTerminalStream();
        var file = new ReleaseCountingStream();
        await using var transfer = new TransferFile(file, "text/plain", "a.txt");
        await SessionFileStream
            .WriteDownloadAsync(
                StopSendingCodeTests.Call(stream, PdfDownload()),
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(stream.Problems == 1, $"the refused head wrote {stream.Problems} PROBLEM(s)");
        Expect.That(file.Releases == 1, $"the file was released {file.Releases} time(s)");
    }

    [Test]
    public async Task OtSes324_AFileIsReleasedWhenTheHeadWriteFails()
    {
        var stream = new CountingTerminalStream
        {
            WriteFault = new InvalidOperationException("the head write failed"),
        };
        var file = new ReleaseCountingStream();
        await using var transfer = new TransferFile(file, "application/pdf", "a.pdf");
        Exception? failure = null;
        try
        {
            await SessionFileStream
                .WriteDownloadAsync(
                    StopSendingCodeTests.Call(stream, PdfDownload()),
                    transfer,
                    SessionLimits.FileMessageLimitFloorBytes,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            failure = ex;
        }

        Expect.That(failure is not null, "the head write did not fail");
        Expect.That(file.Releases == 1, $"the file was released {file.Releases} time(s)");
    }

    [Test]
    public async Task OtSes324_AFileIsReleasedWhenTheCallEndedWhileTheHandlerRan()
    {
        var stream = new CountingTerminalStream();
        var call = StopSendingCodeTests.Call(stream, PdfDownload());
        await call.WriteProblemAsync(ProblemCodes.InternalError, CancellationToken.None)
            .ConfigureAwait(false);
        var file = new ReleaseCountingStream();
        await using var transfer = new TransferFile(file, "application/pdf", "a.pdf");

        await SessionFileStream
            .WriteDownloadAsync(
                call,
                transfer,
                SessionLimits.FileMessageLimitFloorBytes,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(
            stream.Messages == 0 && stream.Datas == 0 && stream.Ends == 0 && stream.Problems == 1,
            $"an ended call wrote {stream.Messages} MESSAGE(s), {stream.Datas} DATA, {stream.Ends} END(s), {stream.Problems} PROBLEM(s)"
        );
        Expect.That(file.Releases == 1, $"the file was released {file.Releases} time(s)");
    }

    private static OperationDescriptor PdfDownload() =>
        new(
            "v1/files/content",
            CallShape.FileDownload,
            [],
            ["User"],
            file: FileContract.ForDownload(["application/pdf"], maxBytes: 1_024)
        );

    /// <summary>A file source that counts its disposals. It reads nothing: the tests end before a byte is read.</summary>
    private sealed class ReleaseCountingStream : StubStream
    {
        internal int Releases { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(0);

        public override ValueTask DisposeAsync()
        {
            Releases++;
            return base.DisposeAsync();
        }
    }

    /// <summary>Counts MESSAGE / DATA / END / PROBLEM frames written through <see cref="ITerminalStream"/>.</summary>
    private sealed class CountingTerminalStream : IDuplexStream, ITerminalStream
    {
        internal int Messages { get; private set; }

        internal int Datas { get; private set; }

        internal int Ends { get; private set; }

        internal int Problems { get; private set; }

        /// <summary>When set, every <see cref="WriteAsync"/> fails with it and writes nothing.</summary>
        internal Exception? WriteFault { get; init; }

        public StreamResetCode? PeerReset => null;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            if (WriteFault is { } fault)
            {
                return ValueTask.FromException(fault);
            }

            Count(frame.Span);
            return ValueTask.CompletedTask;
        }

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
        )
        {
            Count(frame.Span);
            frameWritten?.Invoke();
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteProblemTerminalAsync(
            ReadOnlyMemory<byte> frame,
            StreamResetCode stopSending,
            Action? frameWritten,
            CancellationToken cancellationToken
        )
        {
            Problems++;
            frameWritten?.Invoke();
            return ValueTask.CompletedTask;
        }

        private void Count(ReadOnlySpan<byte> frame)
        {
            if (frame.Length == 0)
            {
                return;
            }

            // FrameCodec: first byte is the type tag for the session frame on the duplex write path.
            var type = (FrameType)frame[0];
            if (type == FrameType.Message)
            {
                Messages++;
            }
            else if (type == FrameType.Data)
            {
                Datas++;
            }
            else if (type == FrameType.End)
            {
                Ends++;
            }
            else if (type == FrameType.Problem)
            {
                Problems++;
            }
        }
    }
}
