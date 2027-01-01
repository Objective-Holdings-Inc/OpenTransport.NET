// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The parts of one file transfer, read in order and shared by the file streams that read them. A stream reads the chunks
/// of its own file; a head that starts the next file ends it, and a file that is left unread is skipped when the next one
/// is asked for (OT-SES-325).
/// </summary>
internal sealed class PartCursor
{
    private readonly CancellationTokenSource _cts;
    private readonly IAsyncEnumerator<FilePart> _parts;
    private bool _sawHead;
    private bool _fileOpen;
    private bool _ended;
    private int _currentId;
    private FilePart.Head? _pendingHead;
    private Task<bool>? _pendingMove;
    private Task? _disposing;

    internal PartCursor(IAsyncEnumerable<FilePart> parts, CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _parts = parts.GetAsyncEnumerator(_cts.Token);
        }
        catch
        {
            _cts.Dispose();
            throw;
        }
    }

    /// <summary>The id of the file that <see cref="NextHeadAsync"/> returned last.</summary>
    internal int CurrentId => _currentId;

    /// <summary>
    /// Returns the head of the next file, skipping the unread chunks of the current one; null when the parts have ended.
    /// </summary>
    internal async ValueTask<FilePart.Head?> NextHeadAsync()
    {
        if (_pendingHead is { } pending)
        {
            _pendingHead = null;
            return Start(pending);
        }

        while (!_ended)
        {
            if (!await MoveNextAsync(CancellationToken.None).ConfigureAwait(false))
            {
                _ended = true;
                _fileOpen = false;
                return null;
            }

            switch (_parts.Current)
            {
                case FilePart.Head head:
                    return Start(head);
                case FilePart.Chunk when _sawHead:
                    // The unread bytes of the current file are skipped.
                    break;
                default:
                    throw new InvalidOperationException(ProblemCodes.FileDetail.DataBeforeHead);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the next chunk of file <paramref name="fileId"/>; empty when that file has ended or is no longer current.
    /// </summary>
    internal async ValueTask<ReadOnlyMemory<byte>> ReadChunkAsync(
        int fileId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_fileOpen || fileId != _currentId)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        if (!await MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            _ended = true;
            _fileOpen = false;
            return ReadOnlyMemory<byte>.Empty;
        }

        switch (_parts.Current)
        {
            case FilePart.Chunk chunk when !chunk.Data.IsEmpty:
                return chunk.Data;
            case FilePart.Chunk:
                throw new InvalidOperationException(ProblemCodes.FileDetail.EmptyData);
            case FilePart.Head head:
                _pendingHead = head;
                _fileOpen = false;
                return ReadOnlyMemory<byte>.Empty;
            default:
                throw new InvalidOperationException(ProblemCodes.FileDetail.DataBeforeHead);
        }
    }

    /// <summary>
    /// Starts the disposal of the parts enumerator, once, without waiting for it. The task is kept on this cursor for the
    /// call's owner: the owner's <see cref="DisposeAsync"/> awaits it and so rethrows its fault.
    /// </summary>
    internal void StartDispose() => Disposal();

    /// <summary>
    /// Disposes the parts enumerator and waits for it. A fault of a cleanup that <see cref="StartDispose"/> started is
    /// thrown here.
    /// </summary>
    internal ValueTask DisposeAsync() => new(Disposal());

    private Task Disposal()
    {
        if (_disposing is null)
        {
            var cleanup = DisposeCoreAsync();
            // The continuation reads the fault so that a cleanup no owner awaits is not reported as unobserved. It does not
            // rethrow: the owner's DisposeAsync awaits the same task and is the one place the fault surfaces.
            _ = cleanup.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted
                    | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            _disposing = cleanup;
        }

        return _disposing;
    }

    private async Task<bool> MoveNextAsync(CancellationToken cancellationToken)
    {
        var move = _pendingMove ?? _parts.MoveNextAsync().AsTask();
        _pendingMove = move;
        var hasMore = cancellationToken.CanBeCanceled
            ? await move.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await move.ConfigureAwait(false);
        _pendingMove = null;
        return hasMore;
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_pendingMove is { } pending)
            {
                await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _pendingMove = null;
            }

            await _parts.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
        }
    }

    private FilePart.Head Start(FilePart.Head head)
    {
        _sawHead = true;
        _fileOpen = true;
        _currentId++;
        return head;
    }
}

/// <summary>
/// The stream of one received file. It reads the chunks of its file from the shared <see cref="PartCursor"/>. Its length is
/// the one the sender declared, and it has no synchronous reads or seeking.
/// </summary>
internal sealed class ReceivedFileStream : Stream
{
    private readonly PartCursor _cursor;
    private readonly int _fileId;
    private readonly long? _declared;
    private readonly bool _ownsCursor;
    private ReadOnlyMemory<byte> _leftover;
    private bool _closed;

    internal ReceivedFileStream(PartCursor cursor, int fileId, long? declared, bool ownsCursor)
    {
        _cursor = cursor;
        _fileId = fileId;
        _declared = declared;
        _ownsCursor = ownsCursor;
    }

    public override bool CanRead => !_closed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>The declared length of the file.</summary>
    /// <exception cref="NotSupportedException">The sender declared no size.</exception>
    public override long Length =>
        _declared ?? throw new NotSupportedException("The sender declared no size for this file.");

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use ReadAsync: a received file has no synchronous reads.");

    public override int Read(Span<byte> buffer) =>
        throw new NotSupportedException("Use ReadAsync: a received file has no synchronous reads.");

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        // The leftover refers to the part that produced it, which stays valid until the next part is read.
        if (_leftover.IsEmpty)
        {
            _leftover = await _cursor
                .ReadChunkAsync(_fileId, cancellationToken)
                .ConfigureAwait(false);
            if (_leftover.IsEmpty)
            {
                return 0;
            }
        }

        var count = Math.Min(buffer.Length, _leftover.Length);
        _leftover.Span[..count].CopyTo(buffer.Span);
        _leftover = _leftover[count..];
        return count;
    }

    /// <summary>
    /// Closes the stream and waits for the cleanup of the call's parts, which a synchronous <see cref="Dispose(bool)"/> may
    /// have started. Idempotent: each call waits for the same cleanup, so a fault of it is thrown by every call.
    /// </summary>
    public override async ValueTask DisposeAsync()
    {
        _closed = true;
        _leftover = default;
        try
        {
            if (_ownsCursor)
            {
                await _cursor.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the stream without blocking. For a download's stream it starts the cleanup of the call's parts on the cursor,
    /// and <see cref="DisposeAsync"/> awaits that cleanup and observes its fault.
    /// </summary>
    /// <param name="disposing">True when called from <see cref="IDisposable.Dispose"/>.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            _leftover = default;
            if (_ownsCursor)
            {
                _cursor.StartDispose();
            }
        }

        base.Dispose(disposing);
    }
}
