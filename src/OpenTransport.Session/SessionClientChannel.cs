// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>The client end of one hub's client channel (OT-SES-610, OT-SES-611).</summary>
public sealed class SessionClientChannel
{
    private readonly IDuplexStream _stream;
    private readonly SessionCodecKind _codec;
    private readonly SessionTransportKind _transport;
    private readonly IReadOnlySet<string> _pushOperations;

    internal SessionClientChannel(
        IDuplexStream stream,
        SessionCodecKind codec,
        SessionTransportKind transport,
        IReadOnlySet<string> pushOperations
    )
    {
        _stream = stream;
        _codec = codec;
        _transport = transport;
        _pushOperations = pushOperations;
    }

    /// <summary>The stream. A refusal resets it with <c>frame-error</c>.</summary>
    public IDuplexStream Stream => _stream;

    /// <summary>
    /// Reads the next server frame. <c>END</c> and <c>PROBLEM</c> are returned. A <c>PUSH</c> whose operation is not
    /// a push of this hub, or any other frame, resets <c>frame-error</c> and returns null (OT-SES-611). An empty
    /// read returns null.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The frame, or null when the stream ended or was reset.</returns>
    public async ValueTask<SessionFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        var raw = await _stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            _transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        if (reason != FrameReason.None || frame is null || consumed != raw.Length)
        {
            await StopAsync(
                    reason == FrameReason.FrameTooLarge
                        ? StreamResetCode.TooLarge
                        : StreamResetCode.FrameError
                )
                .ConfigureAwait(false);
            return null;
        }

        if (frame.Type is FrameType.End or FrameType.Problem)
        {
            return frame;
        }

        if (frame.Type != FrameType.Push)
        {
            await StopAsync(StreamResetCode.FrameError).ConfigureAwait(false);
            return null;
        }

        var pushReason = ProtocolCodec.ReadPush(_codec, frame.Payload.Span, out var push);
        if (
            pushReason != WireReason.None
            || push is null
            || !_pushOperations.Contains(push.Operation)
        )
        {
            await StopAsync(StreamResetCode.FrameError).ConfigureAwait(false);
            return null;
        }

        return frame;
    }

    private ValueTask StopAsync(StreamResetCode code) =>
        _stream.StopSendingAsync(code, CancellationToken.None);
}
