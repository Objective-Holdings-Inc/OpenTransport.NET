// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

namespace OpenTransport.Samples.Notes;

/// <summary>The client an adopter wires onto <see cref="WebTransportSessionConnector"/>.</summary>
internal static class NotesClient
{
    /// <summary>
    /// Connects. The token is not a header and not a query (OT-SES-013, OT-SES-005).
    /// <paramref name="tokens"/> is the access-token provider, called again for every <c>REFRESH</c>
    /// (OT-SES-258). <see cref="SessionClientOptions.RefreshBeforeExpiration"/> is the margin, default
    /// five minutes. The schedule is <see cref="RefreshSchedule.Delay"/>.
    /// </summary>
    /// <param name="uri">
    /// The absolute https URL of the mount. Required. There is no default host or port; a missing
    /// value must fail closed (<see cref="SessionBaseAddress.Resolve"/>).
    /// </param>
    /// <param name="certificateHash">SHA-256 of the server certificate's raw bytes.</param>
    /// <param name="time">The session clock. Transport deadlines stay on <see cref="TimeProvider.System"/>.</param>
    /// <param name="tokens">The token source.</param>
    /// <param name="cancellationToken">Cancels the connect.</param>
    /// <returns>The connected client. The caller disposes it.</returns>
    public static ValueTask<WebTransportClientSession> ConnectAsync(
        Uri uri,
        byte[] certificateHash,
        TimeProvider time,
        AccessTokenProvider tokens,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(certificateHash);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(tokens);
        var transport = new WebTransportClientOptions();
        transport.ServerCertificateHashes.Add(certificateHash);
        transport.Headers.Add(new KeyValuePair<string, string>("origin", NotesHost.Origin));
        var session = new SessionClientOptions
        {
            TimeProvider = time,
            CatalogVersion = NotesCatalog.Version,
            EnableAutoRefresh = true,
            RefreshBeforeExpiration = TimeSpan.FromMinutes(
                SessionLimits.RefreshBeforeExpirationMinutes
            ),
            IdleTimeout = TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds),
            KeepAliveInterval = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds),
        };
        return WebTransportSessionConnector.ConnectAsync(
            uri,
            transport,
            session,
            tokens,
            [ProtocolTokens.MessagePack],
            cancellationToken
        );
    }

    /// <summary>Calls the unary and returns the note id the server wrote as text.</summary>
    /// <param name="client">A client that has finished the handshake.</param>
    /// <param name="id">The note id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The text.</returns>
    public static async Task<string> GetAsync(
        SessionClient client,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        var note = await new NotesHubClient(client)
            .GetAsync(id, cancellationToken)
            .ConfigureAwait(false);
        return note.Text;
    }

    /// <summary>Creates a note. The first message is the snapshot (OT-SES-700).</summary>
    /// <param name="client">A client that has finished the handshake.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The record handle, with the snapshot already read.</returns>
    public static Task<NotesHubClient.NotesRecordHandle> CreateAsync(
        SessionClient client,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        return new NotesHubClient(client).OpenAsync(id: null, cancellationToken);
    }

    /// <summary>Writes one edit and reads the next snapshot (OT-SES-701).</summary>
    /// <param name="handle">The open record.</param>
    /// <param name="text">The new body.</param>
    /// <param name="cancellationToken">Cancels the edit.</param>
    /// <returns>The snapshot text.</returns>
    public static async Task<string> EditAsync(
        NotesHubClient.NotesRecordHandle handle,
        string text,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(text);
        var previous = handle.Snapshot;
        await handle
            .ApplyAsync(new NotePatch { Text = text }, cancellationToken)
            .ConfigureAwait(false);
        var next = await handle
            .WaitSnapshotAsync(previous, cancellationToken)
            .ConfigureAwait(false);
        return next.Text;
    }

    /// <summary>Opens the client channel and writes <c>END</c> (OT-SES-610).</summary>
    /// <param name="client">A client that has finished the handshake.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The channel.</returns>
    public static ValueTask<SessionClientChannel> OpenChannelAsync(
        SessionClient client,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        return new NotesHubClient(client).OpenClientChannelAsync(cancellationToken);
    }

    /// <summary>Reads one push of <c>Changed</c>.</summary>
    /// <param name="client">The session the channel belongs to.</param>
    /// <param name="channel">The open channel.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The pushed text.</returns>
    public static Task<string> ReadPushAsync(
        SessionClient client,
        SessionClientChannel channel,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(channel);
        return new NotesHubClient(client).ReadChangedAsync(channel, cancellationToken);
    }
}
