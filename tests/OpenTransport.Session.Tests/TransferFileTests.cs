// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The file API of <see cref="TransferFile"/> and <see cref="SessionFileStream"/>: a received file's length, its synchronous
/// access, the advance from one uploaded file to the next, the download's disposal, the client writer's ownership of the
/// caller's streams, and the judge's refusal of an empty chunk.
/// </summary>
internal sealed class TransferFileTests
{
    [Test]
    public async Task LengthIsTheDeclaredLengthOfTheFile()
    {
        await using var file = await SessionFileStream
            .OpenDownload(
                Parts(
                    new FilePart.Head(5, "application/pdf", "a.pdf"),
                    new FilePart.Chunk("hello"u8.ToArray())
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(file.Stream.Length == 5, $"declared length, got {file.Stream.Length}");
    }

    [Test]
    public async Task LengthThrowsWhenTheSenderDeclaredNoSize()
    {
        await using var file = await SessionFileStream
            .OpenDownload(
                Parts(
                    new FilePart.Head(null, "application/pdf", null),
                    new FilePart.Chunk("hello"u8.ToArray())
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.Throws<NotSupportedException>(() =>
        {
            _ = file.Stream.Length;
        });
    }

    [Test]
    public async Task SynchronousReadOfAReceivedFileIsNotSupported()
    {
        await using var file = await SessionFileStream
            .OpenDownload(
                Parts(
                    new FilePart.Head(5, "application/pdf", "a.pdf"),
                    new FilePart.Chunk("hello"u8.ToArray())
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.Throws<NotSupportedException>(() =>
        {
            _ = file.Stream.Read(new byte[1], 0, 1);
        });
    }

    /// <summary>
    /// Reading part of the first file and then asking for the next one yields the next file's bytes: the unread bytes of
    /// the first file are skipped (OT-SES-325).
    /// </summary>
    [Test]
    public async Task ReadingPartOfAFileThenAskingForTheNextYieldsTheNextFile()
    {
        await using var files = SessionFileStream
            .OpenUpload(
                Parts(
                    new FilePart.Head(5, "application/pdf", "a.pdf"),
                    new FilePart.Chunk("hello"u8.ToArray()),
                    new FilePart.Head(2, "text/plain", "b.txt"),
                    new FilePart.Chunk("hi"u8.ToArray())
                ),
                CancellationToken.None
            )
            .GetAsyncEnumerator();

        Expect.That(await files.MoveNextAsync().ConfigureAwait(false), "first file");
        var first = files.Current;
        var sniff = new byte[2];
        var read = await first
            .Stream.ReadAsync(sniff.AsMemory(0, 2), CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(read == 2 && sniff.AsSpan().SequenceEqual("he"u8), "first two bytes");

        Expect.That(await files.MoveNextAsync().ConfigureAwait(false), "second file");
        var second = await ReadAllAsync(files.Current.Stream).ConfigureAwait(false);
        Expect.That(
            second.AsSpan().SequenceEqual("hi"u8),
            "the second file's bytes, the unread bytes of the first skipped"
        );

        Expect.That(!await files.MoveNextAsync().ConfigureAwait(false), "no third file");
    }

    /// <summary>
    /// After the consumer advances past a file, that file is closed: its stream reads 0 bytes (the owner's expectation for
    /// an earlier file).
    /// </summary>
    [Test]
    public async Task AnEarlierFileIsClosedWhenTheConsumerAdvancesPastIt()
    {
        await using var files = SessionFileStream
            .OpenUpload(
                Parts(
                    new FilePart.Head(5, "application/pdf", "a.pdf"),
                    new FilePart.Chunk("hello"u8.ToArray()),
                    new FilePart.Head(2, "text/plain", "b.txt"),
                    new FilePart.Chunk("hi"u8.ToArray())
                ),
                CancellationToken.None
            )
            .GetAsyncEnumerator();

        Expect.That(await files.MoveNextAsync().ConfigureAwait(false), "first file");
        var first = files.Current;
        Expect.That(await files.MoveNextAsync().ConfigureAwait(false), "second file");

        Expect.That(!first.Stream.CanRead, "the earlier file is closed");
        var threw = false;
        try
        {
            _ = await first
                .Stream.ReadAsync(new byte[1].AsMemory(), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            threw = true;
        }

        Expect.That(threw, "a read of the closed earlier file throws ObjectDisposedException");
    }

    /// <summary>
    /// A synchronous <c>Dispose</c> of a download's stream starts the cleanup of the call's parts and returns: it does not
    /// wait for the parts enumerator to finish. <c>DisposeAsync</c> then awaits that cleanup.
    /// </summary>
    [Test]
    public async Task SyncDisposeOfADownloadDoesNotWaitForThePartsCleanup()
    {
        var parts = new CleanupGate(
            new FilePart.Head(5, "application/pdf", "a.pdf"),
            disposeFault: null
        );
        var file = await SessionFileStream
            .OpenDownload(parts, CancellationToken.None)
            .ConfigureAwait(false);

        DisposeSync(file.Stream);

        Expect.That(
            parts.DisposeStarted.Task.IsCompleted,
            "the synchronous Dispose starts the parts cleanup"
        );
        Expect.That(
            !parts.CleanupFinished.Task.IsCompleted,
            "the synchronous Dispose returned while the parts cleanup is still pending"
        );

        parts.Release.TrySetResult();
        await file.DisposeAsync().ConfigureAwait(false);
        Expect.That(
            parts.CleanupFinished.Task.IsCompleted,
            "DisposeAsync awaited the parts cleanup"
        );
    }

    /// <summary>
    /// A fault of the parts enumerator's <c>DisposeAsync</c>, started by a synchronous <c>Dispose</c>, is rethrown by the
    /// file's <c>DisposeAsync</c>.
    /// </summary>
    [Test]
    public async Task AFaultOfThePartsCleanupIsRethrownByDisposeAsync()
    {
        var parts = new CleanupGate(
            new FilePart.Head(5, "application/pdf", "a.pdf"),
            new InvalidOperationException("parts dispose fault")
        );
        parts.Release.TrySetResult();
        var file = await SessionFileStream
            .OpenDownload(parts, CancellationToken.None)
            .ConfigureAwait(false);

        DisposeSync(file.Stream);

        InvalidOperationException? surfaced = null;
        try
        {
            await file.DisposeAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            surfaced = ex;
        }

        Expect.That(
            surfaced?.Message == "parts dispose fault",
            $"DisposeAsync must rethrow the parts cleanup fault, got {surfaced?.Message ?? "no exception"}"
        );
    }

    /// <summary>
    /// A fault of an upload's parts cleanup surfaces where the call completes: the <c>OpenUpload</c> enumeration, which
    /// disposes its cursor in its own <c>finally</c>, throws it to the caller.
    /// </summary>
    [Test]
    public async Task AFaultOfTheUploadPartsCleanupSurfacesWhenTheFilesEnd()
    {
        var parts = new CleanupGate(
            new FilePart.Head(5, "application/pdf", "a.pdf"),
            new InvalidOperationException("upload parts dispose fault")
        );
        parts.Release.TrySetResult();

        InvalidOperationException? surfaced = null;
        try
        {
            await foreach (var file in SessionFileStream.OpenUpload(parts, CancellationToken.None))
            {
                DisposeSync(file.Stream);
            }
        }
        catch (InvalidOperationException ex)
        {
            surfaced = ex;
        }

        Expect.That(
            surfaced?.Message == "upload parts dispose fault",
            $"the upload's completion must rethrow the parts cleanup fault, got {surfaced?.Message ?? "no exception"}"
        );
    }

    /// <summary>
    /// The client writer sends each file's head and then its chunks, reads each caller stream to its end, and does not
    /// dispose it. A head declares the length of a stream that can seek and none for one that cannot.
    /// </summary>
    [Test]
    public async Task TheWriterSendsHeadsAndChunksAndLeavesEachCallerStreamOpen()
    {
        var seekable = new TrackedMemoryStream("hello"u8.ToArray());
        var forward = new ForwardOnlyStream("hi"u8.ToArray());

        var wire = new List<FilePart>();
        await foreach (
            var part in SessionFileStream
                .OpenUpload(
                    Files(
                        new TransferFile(seekable, "application/pdf", "a.pdf"),
                        new TransferFile(forward, "text/plain")
                    ),
                    CancellationToken.None
                )
                .ConfigureAwait(false)
        )
        {
            // A chunk's bytes are reused by the next read, so each one is copied here.
            wire.Add(
                part is FilePart.Chunk chunk ? new FilePart.Chunk(chunk.Data.ToArray()) : part
            );
        }

        Expect.That(wire.Count == 4, $"wire parts {wire.Count}");
        Expect.That(
            wire[0]
                is FilePart.Head
                {
                    ContentLength: 5,
                    ContentType: "application/pdf",
                    FileName: "a.pdf"
                },
            "the seekable file's head declares its length"
        );
        Expect.That(
            wire[1] is FilePart.Chunk c0 && c0.Data.Span.SequenceEqual("hello"u8),
            "the seekable file's bytes"
        );
        Expect.That(
            wire[2]
                is FilePart.Head { ContentLength: null, ContentType: "text/plain", FileName: null },
            "a stream that cannot seek declares no length"
        );
        Expect.That(
            wire[3] is FilePart.Chunk c1 && c1.Data.Span.SequenceEqual("hi"u8),
            "the forward-only file's bytes"
        );
        Expect.That(
            seekable.CanRead && !seekable.Disposed,
            "the caller's seekable stream stays open"
        );
        Expect.That(
            forward.AtEnd && !forward.Disposed,
            "the caller's forward-only stream is read to its end and stays open"
        );
    }

    /// <summary>An empty chunk is refused by the judge as <c>file-chunk</c> (OT-SES-114, OT-SES-325).</summary>
    [Test]
    public void AnEmptyChunkIsRefusedByTheJudge()
    {
        var contract = FileContract.ForUpload(
            ["application/pdf"],
            maxFileBytes: 16,
            maxTotalBytes: 16
        );
        var judge = new FileTransferJudge(contract, isDownload: false);

        Expect.That(
            judge.OnPart(new FilePart.Head(null, "application/pdf", "a.pdf")) is null,
            "the head is accepted"
        );
        Expect.That(
            judge.OnPart(new FilePart.Chunk(ReadOnlyMemory<byte>.Empty))
                is { Status: 400, Detail: ProblemCodes.FileDetail.EmptyData },
            "an empty chunk is refused as empty-data"
        );
    }

    private static void DisposeSync(Stream stream) => stream.Dispose();

    private static async IAsyncEnumerable<FilePart> Parts(params FilePart[] parts)
    {
        foreach (var part in parts)
        {
            yield return part;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<TransferFile> Files(params TransferFile[] files)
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

    /// <summary>
    /// A parts enumerator with one head. Its cleanup waits for the test's release, and then throws <paramref name="disposeFault"/>
    /// when one is given.
    /// </summary>
    private sealed class CleanupGate(FilePart.Head head, Exception? disposeFault)
        : IAsyncEnumerable<FilePart>
    {
        internal FilePart.Head Head { get; } = head;

        internal Exception? DisposeFault { get; } = disposeFault;

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource DisposeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource CleanupFinished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IAsyncEnumerator<FilePart> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        ) => new Enumerator(this);

        private sealed class Enumerator(CleanupGate owner) : IAsyncEnumerator<FilePart>
        {
            private bool _moved;

            public FilePart Current => owner.Head;

            public ValueTask<bool> MoveNextAsync()
            {
                var more = !_moved;
                _moved = true;
                return ValueTask.FromResult(more);
            }

            public async ValueTask DisposeAsync()
            {
                owner.DisposeStarted.TrySetResult();
                await owner.Release.Task.ConfigureAwait(false);
                owner.CleanupFinished.TrySetResult();
                if (owner.DisposeFault is { } fault)
                {
                    throw fault;
                }
            }
        }
    }

    /// <summary>A seekable caller stream that records whether it was disposed.</summary>
    private sealed class TrackedMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        internal bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>A caller stream that cannot seek, so its head declares no length.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private int _offset;

        internal bool AtEnd => _offset == bytes.Length;

        internal bool Disposed { get; private set; }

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

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            bytes.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return ValueTask.FromResult(count);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
