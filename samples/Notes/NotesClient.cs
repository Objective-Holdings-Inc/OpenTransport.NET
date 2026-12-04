using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

namespace OpenTransport.Samples.Notes;

/// <summary>The client an adopter wires onto <see cref="WebTransportSessionConnector"/>.</summary>
internal static class NotesClient
{
    private static readonly HashSet<string> Pushes = new(StringComparer.Ordinal)
    {
        NotesCatalog.Changed,
    };

    /// <summary>
    /// Connects. The token is not a header and not a query (OT-SES-013, OT-SES-005).
    /// <paramref name="tokens"/> is the access-token provider, called again for every <c>REFRESH</c>
    /// (OT-SES-258). <see cref="SessionClientOptions.RefreshBeforeExpiration"/> is the margin, default
    /// five minutes. The schedule is <see cref="RefreshSchedule.Delay"/>.
    /// </summary>
    /// <param name="uri">
    /// The absolute https URL of the mount. Required. There is no default host or port; a missing
    /// value must fail closed (<see cref="NotesAddress.Require"/>).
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

    /// <summary>Calls the unary and returns the note id the server wrote.</summary>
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
        var stream = await client
            .OpenCallAsync(
                new Open(NotesCatalog.Get, [new OpenParameter("id", new SlotValue.UuidValue(id))]),
                cancellationToken
            )
            .ConfigureAwait(false);
        var message = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (message.Type != FrameType.Message)
        {
            throw new InvalidOperationException(message.Type.ToString());
        }

        var text = NoteText.Decode(message.Payload.Span);
        var end = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (end.Type != FrameType.End)
        {
            throw new InvalidOperationException(end.Type.ToString());
        }

        return text;
    }

    /// <summary>Creates a note. The first message is the snapshot (OT-SES-700).</summary>
    /// <param name="client">A client that has finished the handshake.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The record stream, positioned after the snapshot.</returns>
    public static async Task<(IDuplexStream Stream, string Text)> CreateAsync(
        SessionClient client,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        var stream = await client
            .OpenCallAsync(
                new Open(
                    NotesCatalog.Open,
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        var snapshot = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (snapshot.Type != FrameType.Message)
        {
            throw new InvalidOperationException(snapshot.Type.ToString());
        }

        return (stream, NoteText.Decode(snapshot.Payload.Span));
    }

    /// <summary>Writes one edit and reads the next snapshot (OT-SES-701).</summary>
    /// <param name="stream">The open record stream.</param>
    /// <param name="text">The new body.</param>
    /// <param name="cancellationToken">Cancels the edit.</param>
    /// <returns>The snapshot text.</returns>
    public static async Task<string> EditAsync(
        IDuplexStream stream,
        string text,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(text);
        var frame = NoteText.Frame(new SessionFrame(FrameType.Message, NoteText.Encode(text)));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        var snapshot = await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false);
        if (snapshot.Type != FrameType.Message)
        {
            throw new InvalidOperationException(snapshot.Type.ToString());
        }

        return NoteText.Decode(snapshot.Payload.Span);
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
        return client.OpenClientChannelAsync(NotesCatalog.Client, Pushes, cancellationToken);
    }

    /// <summary>Reads one push of <see cref="NotesCatalog.Changed"/>.</summary>
    /// <param name="channel">The open channel.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The pushed text.</returns>
    public static async Task<string> ReadPushAsync(
        SessionClientChannel channel,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(channel);
        var frame = await channel.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (frame is not { Type: FrameType.Push })
        {
            throw new InvalidOperationException(frame?.Type.ToString() ?? "closed");
        }

        var reason = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            frame.Payload.Span,
            out var push
        );
        if (reason != WireReason.None || push is null || push.Operation != NotesCatalog.Changed)
        {
            throw new InvalidOperationException(reason.ToString());
        }

        return NoteText.Decode(push.ValuePayload.Span);
    }

    private static async Task<SessionFrame> ReadFrameAsync(
        IDuplexStream stream,
        CancellationToken cancellationToken
    )
    {
        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        if (reason != FrameReason.None || frame is null || consumed != raw.Length)
        {
            throw new InvalidOperationException(reason.ToString());
        }

        return frame;
    }
}
