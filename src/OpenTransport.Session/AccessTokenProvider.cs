// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The client's token source (OT-SES-258, SignalR <c>AccessTokenProvider</c>): invoked for every <c>REFRESH</c>,
/// never to send the same token twice. After a 409 <c>stale-credential</c> the client asks with
/// <paramref name="forceRefresh"/> true. A source that returns the token of the last <c>REFRESH</c> again when asked
/// for a new one cannot refresh: the client writes no <c>REFRESH</c> and the call fails.
/// </summary>
/// <param name="forceRefresh">Whether the source must mint a new token, not one from its cache.</param>
/// <param name="cancellationToken">Cancels the fetch.</param>
/// <returns>The bearer token.</returns>
public delegate ValueTask<string> AccessTokenProvider(
    bool forceRefresh,
    CancellationToken cancellationToken
);
