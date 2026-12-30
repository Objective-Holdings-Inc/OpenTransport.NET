// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// One in-process loopback of the notes mount: handshake, unary, record create and edit, client
/// channel, and a push. The caller keeps the client open so it can observe a refresh.
/// </summary>
internal sealed class NotesLoop : IAsyncDisposable
{
    private readonly WebTransportClientSession _client;
    private readonly WebTransportServerSession _server;
    private readonly WebTransportSessionHost _host;
    private int _disposed;

    private NotesLoop(
        WebTransportClientSession client,
        WebTransportServerSession server,
        WebTransportSessionHost host,
        string unaryText,
        string openedText,
        string editedText,
        string? pushText,
        NotesHubClient.NotesRecordHandle record,
        RefreshSeen refreshed
    )
    {
        _client = client;
        _server = server;
        _host = host;
        UnaryText = unaryText;
        OpenedText = openedText;
        EditedText = editedText;
        PushText = pushText;
        Record = record;
        Refreshed = refreshed;
    }

    /// <summary>The unary response.</summary>
    public string UnaryText { get; }

    /// <summary>The snapshot from <c>RecordOpen</c>.</summary>
    public string OpenedText { get; }

    /// <summary>The snapshot after the edit.</summary>
    public string EditedText { get; }

    /// <summary>The pushed text, when <c>armChannel</c> waited for the server to accept the channel.</summary>
    public string? PushText { get; }

    /// <summary>The open record handle.</summary>
    public NotesHubClient.NotesRecordHandle Record { get; }

    /// <summary>The client. Auto-refresh uses its clock (OT-SES-258).</summary>
    public SessionClient Client => _client.Client;

    /// <summary>The server session, for a test that waits until the client channel is ready.</summary>
    public SessionServer Server => _server.Server;

    /// <summary>Completes when <c>OnCredentialRefreshed</c> first runs.</summary>
    public RefreshSeen Refreshed { get; }

    /// <summary>
    /// Runs the flow. <paramref name="armChannel"/> is invoked after the session is up and before the
    /// client channel opens. Its task is awaited after the client has written <c>END</c> and before
    /// the push. The in-process test returns a wait on <c>NotesBindings.WhenClientReady_NotesAsync</c>
    /// from here: <see cref="SessionClient.OpenClientChannelAsync"/> returns after writing <c>END</c>,
    /// and the server accepts the channel only after it reads that frame, so a push before that is
    /// <see cref="ClientPushResult.Closed"/>. A plain run passes null and does not push.
    /// </summary>
    /// <param name="certificate">The server certificate.</param>
    /// <param name="time">The session clock for both sides.</param>
    /// <param name="tokens">The token provider.</param>
    /// <param name="armChannel">Optional wait that completes when the server has accepted the channel.</param>
    /// <param name="beforeRefreshSeen">
    /// Optional; runs inside <c>OnCredentialRefreshed</c> before <see cref="Refreshed"/> records the
    /// principal. A test blocks it to hold the hook after <c>REFRESHED</c> starts to write (which on a
    /// healthy connection puts it on the wire first), so the client event can come first.
    /// </param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The open loop. The caller disposes it.</returns>
    public static async Task<NotesLoop> RunAsync(
        X509Certificate2 certificate,
        TimeProvider time,
        NotesTokens tokens,
        Func<SessionServer, Task>? armChannel,
        Action? beforeRefreshSeen,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(tokens);
        var refreshed = new RefreshSeen();
        WebTransportSessionHost? host = null;
        WebTransportClientSession? client = null;
        WebTransportServerSession? server = null;
        NotesHubClient.NotesRecordHandle? record = null;
        try
        {
            host = await NotesHost
                .ListenAsync(
                    certificate,
                    time,
                    principal =>
                    {
                        beforeRefreshSeen?.Invoke();
                        refreshed.Report(principal);
                    },
                    [],
                    cancellationToken
                )
                .ConfigureAwait(false);
            var accept = AcceptOneAsync(host, cancellationToken);
            var hash = SHA256.HashData(certificate.RawData);
            var address = SessionBaseAddress.Resolve(
                NotesAddress.FromListener(host.Listener.LocalEndPoint, NotesHost.Mount)
            );
            client = await NotesClient
                .ConnectAsync(address, hash, time, tokens.Provide, cancellationToken)
                .ConfigureAwait(false);
            await client.Client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
            server = await accept.ConfigureAwait(false);
            var armed = armChannel?.Invoke(server.Server) ?? Task.CompletedTask;
            var id = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");
            var unary = await NotesClient
                .GetAsync(client.Client, id, cancellationToken)
                .ConfigureAwait(false);
#pragma warning disable CA2000 // The handle is IAsyncDisposable; NotesLoop.DisposeAsync disposes it.
            record = await NotesClient
                .CreateAsync(client.Client, cancellationToken)
                .ConfigureAwait(false);
#pragma warning restore CA2000
            var opened = record.Snapshot.Text;
            var edited = await NotesClient
                .EditAsync(record, "revised", cancellationToken)
                .ConfigureAwait(false);
            var channel = await NotesClient
                .OpenChannelAsync(client.Client, cancellationToken)
                .ConfigureAwait(false);
            string? pushText = null;
            if (armChannel is not null)
            {
                await armed.WaitAsync(cancellationToken).ConfigureAwait(false);
                var pushed = await NotesHost
                    .PushChangedAsync(server.Server, "ping", cancellationToken)
                    .ConfigureAwait(false);
                if (pushed != ClientPushResult.Queued)
                {
                    throw new InvalidOperationException($"The push was {pushed}.");
                }

                pushText = await NotesClient
                    .ReadPushAsync(client.Client, channel, cancellationToken)
                    .ConfigureAwait(false);
            }
            return new NotesLoop(
                client,
                server,
                host,
                unary,
                opened,
                edited,
                pushText,
                record,
                refreshed
            );
        }
        catch
        {
            if (record is not null)
            {
                await record.DisposeAsync().ConfigureAwait(false);
            }

            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }

            if (host is not null)
            {
                var listener = host.Listener;
                await host.DisposeAsync().ConfigureAwait(false);
                await listener.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Record.DisposeAsync().ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        var listener = _host.Listener;
        await _host.DisposeAsync().ConfigureAwait(false);
        await listener.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task<WebTransportServerSession> AcceptOneAsync(
        WebTransportSessionHost host,
        CancellationToken cancellationToken
    )
    {
        await foreach (var session in host.AcceptAsync(cancellationToken).ConfigureAwait(false))
        {
            return session;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }
}

/// <summary>
/// The principal the first <c>OnCredentialRefreshed</c> reported. The server runs that hook after it has
/// started to write <c>REFRESHED</c> (the order is this implementation's choice, consistent with OT-SES-253 and
/// OT-SES-260); the write may still be completing, and the client can raise
/// <see cref="SessionClient.AuthenticationRefreshed"/> before the hook has run: await <see cref="First"/>.
/// </summary>
internal sealed class RefreshSeen
{
    private readonly TaskCompletionSource<SessionPrincipal> _first = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>Completes when the hook first runs, with the principal it reported.</summary>
    public Task<SessionPrincipal> First => _first.Task;

    /// <summary>Called from the hook. A later refresh does not replace the first principal.</summary>
    /// <param name="principal">The principal the hook reported.</param>
    public void Report(SessionPrincipal principal) => _first.TrySetResult(principal);
}
