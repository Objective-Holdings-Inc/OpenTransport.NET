// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Decides whether a browser <c>Origin</c> may open a session (OT-SES-012, OT-SES-832). It is asked only for a request
/// that carries an <c>Origin</c> the host does not already allow; a request without one is never refused for it, so a
/// native, mobile or server client is not affected. The answer is awaited, so an implementation may read a cache or a
/// database. It must not block the calling thread.
/// </summary>
public interface IOpenTransportOriginPolicy
{
    /// <summary>Whether the browser <c>Origin</c> of <paramref name="request"/> is allowed.</summary>
    /// <param name="request">The request. Its <see cref="SessionConnectRequest.Origin"/> is not <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancelled when the answer is no longer wanted.</param>
    ValueTask<bool> IsAllowedAsync(
        SessionConnectRequest request,
        CancellationToken cancellationToken
    );
}
