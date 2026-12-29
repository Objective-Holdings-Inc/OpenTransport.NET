// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The server host an adopter wires. <see cref="ListenAsync"/> is the whole list: validator, refresh
/// policy, <c>OnCredentialRefreshed</c>, keep-alive, the re-judge deadline, the catalog, the unary
/// handler and the record hub.
/// </summary>
internal static class NotesHost
{
    /// <summary>The mount, without a leading slash.</summary>
    public const string Mount = "notes";

    /// <summary>The role every operation on this mount requires (OT-SES-312). Matches catalog <c>security.roles</c>.</summary>
    public static IReadOnlyList<string> Roles { get; } = ["reader"];

    /// <summary>The origin the sample client sends. A request with no Origin is not refused for it.</summary>
    public const string Origin = "https://app.example";

    /// <summary>The session cap: a CONNECT past it is answered 503 before a session is built (OT-SES-005).</summary>
    public const int MaxSessions = 64;

    /// <summary>
    /// Listens on loopback port 0. The caller disposes <see cref="WebTransportSessionHost.Listener"/>
    /// after the host. The per-session byte budget is <see cref="SessionLimits.SessionBufferedBytes"/>
    /// (16 MiB, OT-SES-950) and is not a <see cref="SessionOptions"/> knob. A client channel holds at
    /// most <see cref="SessionLimits.ClientChannelQueueCalls"/> calls or
    /// <see cref="SessionLimits.ClientChannelQueueBytes"/> payload bytes (OT-SES-613).
    /// </summary>
    /// <param name="certificate">The server certificate. On Linux the private key must be exportable.</param>
    /// <param name="time">The session clock. The transport clock stays <see cref="TimeProvider.System"/>.</param>
    /// <param name="onCredentialRefreshed">
    /// Raised after an accepted <c>REFRESH</c>. It must not throw: a throw leaves the new credential in
    /// place, the re-judge still runs, and the session then closes <c>internal-error</c> (OT-SES-260).
    /// Do not log the token.
    /// </param>
    /// <param name="extraOrigins">
    /// Browser origins to let in besides <see cref="Origin"/>, each the exact text a browser sends (the library compares
    /// them exactly, OT-SES-012). Empty for the sample's own origin alone.
    /// </param>
    /// <param name="cancellationToken">Cancels the listen.</param>
    /// <returns>The host.</returns>
    public static Task<WebTransportSessionHost> ListenAsync(
        X509Certificate2 certificate,
        TimeProvider time,
        Action<SessionPrincipal>? onCredentialRefreshed,
        IReadOnlyList<string> extraOrigins,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(extraOrigins);
        ArgumentNullException.ThrowIfNull(time);
        // OT-SES-021: idleTimeout default 30 s, floor 30 s, ceiling 1 h.
        // keepAliveInterval default 10 s, minimum 1 s, maximum 10 s. The QUIC stack sends the PING.
        // OT-SES-259: rejudgeDeadline default 5 s, greater than zero and at most 30 s.
        // OT-SES-261: refreshValidationDeadline default 10 s, greater than zero and at most 30 s.
        // OT-SES-225: expiryGrace default 5 s, at most 30 s.
        // OT-SES-224: maximumCredentialLifetime default 1 h. A token without exp gets this from accept.
        var options = new SessionOptions
        {
            TimeProvider = time,
            IdleTimeout = TimeSpan.FromSeconds(SessionLimits.IdleTimeoutSeconds),
            KeepAliveInterval = TimeSpan.FromSeconds(SessionLimits.KeepAliveIntervalSeconds),
            RejudgeDeadline = TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds),
            RefreshValidationDeadline = TimeSpan.FromSeconds(
                SessionLimits.RefreshValidationDeadlineSeconds
            ),
            ExpiryGrace = TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds),
            MaximumCredentialLifetime = TimeSpan.FromHours(
                SessionLimits.MaximumCredentialLifetimeHours
            ),
            RefreshPolicy = new SameSubjectRefreshPolicy(),
            AllowAnonymous = false,
            OnCredentialRefreshed = onCredentialRefreshed,
        };
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var bound = NotesBindings.Bind(new NotesHandler(), new NotesStore());
        return WebTransportSessionHost.ListenAsync(
            listenerOptions,
            Mount,
            [Origin, .. extraOrigins],
            options,
            new PlaceholderCredentialValidator(),
            bound.Catalog,
            MaxSessions,
            bound.Handler,
            bound.Records,
            cancellationToken
        );
    }

    /// <summary>Queues one <c>v1/notes/changed</c> push on the open client channel (OT-SES-611).</summary>
    /// <param name="server">The accepted session.</param>
    /// <param name="text">The note text. It is not logged with a token.</param>
    /// <param name="cancellationToken">Cancels before the call is queued.</param>
    /// <returns>What happened to the call. <see cref="ClientPushResult.Closed"/> means no open channel took it.</returns>
    public static ValueTask<ClientPushResult> PushChangedAsync(
        SessionServer server,
        string text,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(text);
        return NotesBindings.Push_Notes_ChangedAsync(server, text, cancellationToken);
    }
}
