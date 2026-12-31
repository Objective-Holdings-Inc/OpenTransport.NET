// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Tests.Shared;

/// <summary>
/// Test stand-ins for <see cref="IOpenTransportOriginPolicy"/>. Matching rules for real deployments belong to ASP.NET's
/// CORS policy (OpenTransport.Session.AspNetCore); these fakes only let the session hosts be tested with a fixed answer.
/// </summary>
internal static class OriginPolicyFakes
{
    /// <summary>Allows exactly the listed origins, compared ordinally.</summary>
    internal static IOpenTransportOriginPolicy Exact(params string[] origins) =>
        new ListPolicy(origins);

    /// <summary>Allows the origins for which <paramref name="allow"/> returns true.</summary>
    internal static IOpenTransportOriginPolicy Predicate(Func<string, bool> allow) =>
        new PredicatePolicy(allow);

    private sealed class ListPolicy(string[] origins) : IOpenTransportOriginPolicy
    {
        public ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
                request.Origin is not null && Array.IndexOf(origins, request.Origin) >= 0
            );
    }

    private sealed class PredicatePolicy(Func<string, bool> allow) : IOpenTransportOriginPolicy
    {
        public ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(request.Origin is not null && allow(request.Origin));
    }
}
