// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// A seam at the Kestrel connection: once armed, the server's next transport flush is held until
/// <see cref="Release"/>, so a frame write is on the wire and not merely queued. The held flush observes its
/// token as a real pipe flush does, so a cancelled write reaches Kestrel as a cancelled flush; armed with
/// <c>holdPastCancel</c>, it ignores the token until released, as a transport that does not honour a cancel.
/// </summary>
internal sealed class TransportGate
{
    private readonly object _sync = new();
    private TaskCompletionSource _holding = NewSource();
    private TaskCompletionSource _release = NewSource();
    private bool _armed;
    private bool _holdPastCancel;

    /// <summary>Completes when an armed flush is held.</summary>
    internal Task Holding
    {
        get
        {
            lock (_sync)
            {
                return _holding.Task;
            }
        }
    }

    internal void Arm(bool holdPastCancel = false)
    {
        lock (_sync)
        {
            _holding = NewSource();
            _release = NewSource();
            _armed = true;
            _holdPastCancel = holdPastCancel;
        }
    }

    internal void Release()
    {
        lock (_sync)
        {
            _release.TrySetResult();
        }
    }

    internal IDuplexPipe Wrap(IDuplexPipe inner) => new GatedPipe(inner, this);

    private (Task Release, bool PastCancel)? TakeHold()
    {
        lock (_sync)
        {
            if (!_armed)
            {
                return null;
            }

            _armed = false;
            _holding.TrySetResult();
            return (_release.Task, _holdPastCancel);
        }
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class GatedPipe : IDuplexPipe
    {
        internal GatedPipe(IDuplexPipe inner, TransportGate gate)
        {
            Input = inner.Input;
            Output = new GatedWriter(inner.Output, gate);
        }

        public PipeReader Input { get; }

        public PipeWriter Output { get; }
    }

    private sealed class GatedWriter : PipeWriter
    {
        private readonly PipeWriter _inner;
        private readonly TransportGate _gate;

        internal GatedWriter(PipeWriter inner, TransportGate gate)
        {
            _inner = inner;
            _gate = gate;
        }

        public override bool CanGetUnflushedBytes => _inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => _inner.UnflushedBytes;

        public override void Advance(int bytes) => _inner.Advance(bytes);

        public override void CancelPendingFlush() => _inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) =>
            _inner.CompleteAsync(exception);

        public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);

        public override ValueTask<FlushResult> FlushAsync(
            CancellationToken cancellationToken = default
        )
        {
            var hold = _gate.TakeHold();
            return hold is { } held
                ? HeldAsync(held.Release, held.PastCancel)
                : _inner.FlushAsync(cancellationToken);

            async ValueTask<FlushResult> HeldAsync(Task release, bool pastCancel)
            {
                await (pastCancel ? release : release.WaitAsync(cancellationToken)).ConfigureAwait(
                    false
                );
                return await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
