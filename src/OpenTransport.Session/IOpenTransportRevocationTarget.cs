// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Host-implemented surface that <see cref="SubjectRevoker"/> uses to revoke and recover subjects
/// locally (#251 R6/R7). Implemented by WebSocket, WebTransport, and REST hosts.
/// </summary>
public interface IOpenTransportRevocationTarget
{
    /// <summary>
    /// Closes matching sessions or calls on this host only. Mid-handshake / validating work that later
    /// commits a matching principal is refused. Repeating the call is idempotent.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <param name="cancellationToken">Cancels close waits; sessions already marked still end.</param>
    /// <returns>The number of matching active sessions or calls marked.</returns>
    ValueTask<int> RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Adds distinct authenticated <c>(Subject, Issuer)</c> pairs currently known to this host into
    /// <paramref name="destination"/>: tracked ready sessions, held or post-auth sessions still
    /// referenced by the host, and active authenticated REST calls. Anonymous work is never added.
    /// Subjects and issuers are never logged.
    /// </summary>
    /// <param name="destination">Receives distinct pairs (ordinal equality).</param>
    void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination);
}
