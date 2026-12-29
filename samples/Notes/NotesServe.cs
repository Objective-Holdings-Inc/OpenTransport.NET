// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// Listens on loopback until stdin closes. Prints the URL, the certificate SHA-256, <c>ready</c>,
/// then <c>push=</c> and <c>closed</c> for the one session it accepts.
/// </summary>
internal static class NotesServe
{
    /// <summary>Runs the host. Returns 0 when stdin closes.</summary>
    /// <param name="extraOrigins">The browser origins to let in besides <see cref="NotesHost.Origin"/>, each exact.</param>
    /// <returns>0.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> extraOrigins)
    {
        ArgumentNullException.ThrowIfNull(extraOrigins);
        var certificate = NotesCertificate.Create();
        WebTransportSessionHost? host = null;
        WebTransportServerSession? session = null;
        try
        {
            host = await NotesHost
                .ListenAsync(
                    certificate,
                    TimeProvider.System,
                    static _ => { },
                    extraOrigins,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            var address = NotesAddress.FromListener(host.Listener.LocalEndPoint, NotesHost.Mount);
            var hash = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"url={address}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"sha256={hash}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ready"));
            await Console.Out.FlushAsync().ConfigureAwait(false);

            var stdinClosed = ReadStdinAsync();
            using var acceptStop = new CancellationTokenSource();
            var stopAccept = StopAcceptOnStdinAsync(stdinClosed, acceptStop);
            try
            {
                session = await AcceptOneAsync(host, acceptStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (acceptStop.IsCancellationRequested)
            {
                await stopAccept.ConfigureAwait(false);
                return 0;
            }

            // True once the server has read the client channel's END (OT-SES-610), so the push is queued
            // (OT-SES-613); false when the session ends first.
            var channelReady = NotesBindings
                .WhenClientReady_NotesAsync(session.Server, CancellationToken.None)
                .AsTask();

            var closed = session.Transport.WhenClosed;
            var winner = await Task.WhenAny(channelReady, closed, stdinClosed)
                .ConfigureAwait(false);
            if (ReferenceEquals(winner, channelReady) && await channelReady.ConfigureAwait(false))
            {
                var pushed = await NotesHost
                    .PushChangedAsync(session.Server, "ping", CancellationToken.None)
                    .ConfigureAwait(false);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"push={pushed}"));
                await Console.Out.FlushAsync().ConfigureAwait(false);
            }

            if (!closed.IsCompleted)
            {
                await Task.WhenAny(closed, stdinClosed).ConfigureAwait(false);
            }

            var reason = session.Transport.CloseCode?.ToReason() ?? "none";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"closed {reason}"));
            await Console.Out.FlushAsync().ConfigureAwait(false);
            await stdinClosed.ConfigureAwait(false);
            await stopAccept.ConfigureAwait(false);
            return 0;
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            if (host is not null)
            {
                var listener = host.Listener;
                await host.DisposeAsync().ConfigureAwait(false);
                await listener.DisposeAsync().ConfigureAwait(false);
            }

            certificate.Dispose();
        }
    }

    private static async Task<WebTransportServerSession> AcceptOneAsync(
        WebTransportSessionHost host,
        CancellationToken cancellationToken
    )
    {
        await foreach (var accepted in host.AcceptAsync(cancellationToken).ConfigureAwait(false))
        {
            return accepted;
        }

        throw new InvalidOperationException("The host stopped before a session was accepted.");
    }

    private static async Task StopAcceptOnStdinAsync(
        Task stdinClosed,
        CancellationTokenSource acceptStop
    )
    {
        try
        {
            await stdinClosed.ConfigureAwait(false);
        }
        finally
        {
            await acceptStop.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task ReadStdinAsync()
    {
        using var stdin = Console.OpenStandardInput();
        var buffer = new byte[256];
        while (true)
        {
            var read = await stdin.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }
        }
    }
}
