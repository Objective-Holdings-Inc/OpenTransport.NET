// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors.Infrastructure;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// Settings from <c>AddOpenTransportCors</c>. Read when the services are first used, so the plain and configured calls
/// can be made in either order.
/// </summary>
internal sealed class OpenTransportCorsRegistration
{
    internal Func<
        IServiceProvider,
        CorsPolicyBuilder,
        CancellationToken,
        ValueTask
    >? ConfigurePolicy { get; set; }

    internal TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(60);

    internal Dictionary<
        string,
        (
            Func<IServiceProvider, CorsPolicyBuilder, CancellationToken, ValueTask> Configure,
            TimeSpan RefreshInterval
        )
    > NamedPolicies { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, string> ServicePolicyNames { get; } = new(StringComparer.Ordinal);

    internal ConcurrentDictionary<string, byte> BoundPolicyNames { get; } =
        new(StringComparer.Ordinal);

    internal bool HasCustomAppProvider { get; set; }
}
