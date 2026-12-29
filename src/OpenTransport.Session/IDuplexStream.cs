// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// One bidirectional stream of an abstract duplex session: the control stream or a client-opened operation stream.
/// Bytes are whole frames. The WebTransport binding is <c>OpenTransport.Session.WebTransport</c>.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The specification names this a stream (OT-SES-020)."
)]
public interface IDuplexStream
{
    /// <summary>Writes one complete frame.</summary>
    /// <param name="frame">The frame bytes.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>Reads one complete frame, or an empty memory when the peer finished this direction.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The frame bytes; empty when the direction ended.</returns>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Finishes this direction (WebTransport FIN).</summary>
    /// <param name="cancellationToken">Cancels the finish.</param>
    ValueTask FinishAsync(CancellationToken cancellationToken);

    /// <summary>Resets the stream with <paramref name="code"/>.</summary>
    /// <param name="code">The reset code.</param>
    /// <param name="cancellationToken">Cancels the reset.</param>
    ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken);

    /// <summary>
    /// Stops reading this stream (WebTransport <c>STOP_SENDING</c>) without resetting the direction already
    /// finished (OT-SES-332).
    /// </summary>
    /// <param name="code">The reset code, <see cref="StreamResetCode.Cancel"/> when this side will not read further.</param>
    /// <param name="cancellationToken">Cancels the signal.</param>
    ValueTask StopSendingAsync(StreamResetCode code, CancellationToken cancellationToken);

    /// <summary>The reset code when the peer reset the stream.</summary>
    StreamResetCode? PeerReset { get; }
}

/// <summary>
/// A stream whose terminal write (END or PROBLEM plus finish) is one gated operation so a re-judge
/// cannot interleave with the handler (OT-SES-253).
/// </summary>
internal interface ITerminalStream
{
    /// <summary>Writes one terminal frame and finishes this direction under the stream's write gate.</summary>
    /// <param name="frame">The encoded <c>END</c> or <c>PROBLEM</c>.</param>
    /// <param name="frameWritten">Called once the frame and the finish are out, before any stop of the peer's sending.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask WriteTerminalAsync(
        ReadOnlyMemory<byte> frame,
        Action? frameWritten,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Writes a terminal <c>PROBLEM</c> and finishes this direction under the stream's write gate, then stops the
    /// peer's sending when its direction has not ended yet (OT-SES-332).
    /// </summary>
    /// <param name="frame">The encoded <c>PROBLEM</c>.</param>
    /// <param name="stopSending">The code of that <c>STOP_SENDING</c>: <c>cancel</c>, or <c>too-large</c> for a 413.</param>
    /// <param name="frameWritten">Called once the frame and the finish are out, before the stop of the peer's sending.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask WriteProblemTerminalAsync(
        ReadOnlyMemory<byte> frame,
        StreamResetCode stopSending,
        Action? frameWritten,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// A stream that writes a terminal frame and finishes its direction (WebTransport <c>FIN</c>) in a single
/// operation so the peer receives the final byte and <c>FIN</c> together (OT-SES-330, OT-SES-342).
/// </summary>
internal interface IAtomicFinishStream
{
    /// <summary>Writes <paramref name="frame"/> and finishes this direction together.</summary>
    /// <param name="frame">The encoded frame bytes.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask WriteAndFinishAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);
}

internal static class DuplexStreamExtensions
{
    internal static async ValueTask WriteAndFinishAsync(
        this IDuplexStream stream,
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        if (stream is IAtomicFinishStream atomic)
        {
            await atomic.WriteAndFinishAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
    }
}
