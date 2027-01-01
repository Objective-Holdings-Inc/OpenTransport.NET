// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// Test-only adapter from a chunk source to a <see cref="TransferFile"/>. A declared length makes the stream report
/// <see cref="Stream.CanSeek"/> and <see cref="Stream.Length"/>, which is how the library reads the sender's declared size.
/// </summary>
internal static class ChunkedTransfer
{
    internal static TransferFile Of(
        long? declaredLength,
        string contentType,
        string? fileName,
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks
    ) => new(new ChunkStream(chunks, declaredLength), contentType, fileName);

    private sealed class ChunkStream : Stream
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly IAsyncEnumerator<ReadOnlyMemory<byte>> _chunks;
        private readonly long? _declared;
        private ReadOnlyMemory<byte> _current;
        private long _position;
        private bool _ended;

        internal ChunkStream(IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, long? declared)
        {
            _chunks = chunks.GetAsyncEnumerator(_cts.Token);
            _declared = declared;
        }

        public override bool CanRead => true;

        public override bool CanSeek => _declared is not null;

        public override bool CanWrite => false;

        public override long Length =>
            _declared ?? throw new NotSupportedException("The chunk source declared no length.");

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The chunk source is read asynchronously.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var registration = cancellationToken
                .Register(static state => ((CancellationTokenSource)state!).Cancel(), _cts)
                .ConfigureAwait(false);
            while (_current.IsEmpty)
            {
                if (_ended || !await _chunks.MoveNextAsync().ConfigureAwait(false))
                {
                    _ended = true;
                    return 0;
                }

                _current = _chunks.Current;
            }

            var count = Math.Min(buffer.Length, _current.Length);
            _current.Span[..count].CopyTo(buffer.Span);
            _current = _current[count..];
            _position += count;
            return count;
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await _chunks.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _cts.Dispose();
                await base.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
