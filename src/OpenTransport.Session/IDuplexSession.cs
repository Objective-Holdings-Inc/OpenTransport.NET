// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// An abstract duplex session: a control stream, client-opened bidirectional streams, and datagrams. There is no
/// dependency on OpenTransport.Quic. A datagram, a unidirectional stream or a server-opened stream is a protocol
/// violation (OT-SES-020).
/// <para>
/// Deliver-then-close (OT-SES-266) is done by this library's own sessions. An implementation or a decorator written outside
/// it delivers nothing: when its peer closes or its connection is lost, what had arrived and was not yet taken is dropped.
/// </para>
/// </summary>
public interface IDuplexSession
{
    /// <summary>The session transport.</summary>
    SessionTransportKind Transport { get; }

    /// <summary>The session codec named by the chosen protocol token.</summary>
    SessionCodecKind Codec { get; }

    /// <summary>
    /// The remote IP address of the peer, or <see langword="null"/> when unavailable (for example an in-memory transport).
    /// </summary>
    IPAddress? RemoteAddress => null;

    /// <summary>
    /// The control stream. A memory pair's control stream is already open. A binding may hold the first read until
    /// the peer opens the stream, so a handshake deadline armed before that read still covers a peer that never
    /// opens it.
    /// </summary>
    IDuplexStream Control { get; }

    /// <summary>Opens a bidirectional stream the client owns.</summary>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The new stream.</returns>
    ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken);

    /// <summary>The streams the peer opened. A server-opened stream is a defect of the transport binding.</summary>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The streams.</returns>
    IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(CancellationToken cancellationToken);

    /// <summary>Sends a datagram. The session layer must refuse it (OT-SES-020).</summary>
    /// <param name="payload">The datagram.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    /// <summary>Raised when a datagram arrives. The session layer closes the session.</summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "The payload is the datagram bytes; an EventArgs wrapper would add a type with no extra data."
    )]
    event Action<ReadOnlyMemory<byte>>? DatagramReceived;

    /// <summary>
    /// Records a close the peer already performed. A binding calls this, then completes the control read, so
    /// <see cref="CloseCode"/> is set before that read returns empty (issue 36, OT-SES-240, OT-SES-242). A binding
    /// must not infer a close from a control-stream FIN alone (OT-SES-201).
    /// </summary>
    /// <param name="code">The peer's close code.</param>
    void ObservePeerClose(SessionCloseCode code);

    /// <summary>Closes the session with <paramref name="code"/> and the code's name as the reason (OT-SES-240).</summary>
    /// <param name="code">The close code.</param>
    /// <param name="cancellationToken">Cancels the close.</param>
    ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken);

    /// <summary>The close code when the session has closed.</summary>
    SessionCloseCode? CloseCode { get; }

    /// <summary>Completes when <see cref="CloseCode"/> is set.</summary>
    Task WhenClosed { get; }
}
