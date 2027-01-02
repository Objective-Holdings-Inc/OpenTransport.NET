// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Closes a subject's sessions on every attached host of every server that shares the revocation
/// backplane channel (#251 R6). Host-level <c>RevokeBySubjectAsync</c> methods remain local-only.
/// </summary>
public interface ISubjectRevoker
{
    /// <summary>
    /// Closes matching sessions on every attached host of this process, then publishes the revocation
    /// on the backplane so other servers close theirs. Local close runs first; a publish failure
    /// throws after the local close. Repeating the call is idempotent and safe.
    /// </summary>
    /// <param name="subject">The principal subject to match (ordinal).</param>
    /// <param name="issuer">The principal issuer to match (ordinal).</param>
    /// <param name="cancellationToken">Cancels the publish (and host close waits); local marks still apply.</param>
    ValueTask RevokeBySubjectAsync(
        string subject,
        string issuer,
        CancellationToken cancellationToken = default
    );
}
