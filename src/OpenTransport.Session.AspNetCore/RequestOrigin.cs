// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace OpenTransport.Session.AspNetCore;

/// <summary>
/// The server's own origin for an HTTP request (OT-SES-012). Over plain http, <c>localhost</c> (in any case, on any
/// port) is trusted only until <see cref="HostFilteringOptions.AllowedHosts"/> explicitly names real hosts (not
/// <c>*</c>); once real hosts are named, only those hosts are trusted.
/// </summary>
internal static class RequestOrigin
{
    internal static string? OwnOrigin(HttpContext context)
    {
        var host = context.Request.Host;
        if (!host.HasValue)
        {
            return null;
        }

        var scheme = context.Request.Scheme;
        if (
            string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !HostAllowed(context, host.Host)
        )
        {
            return null;
        }

        return OriginText.OwnOriginOf(scheme, host.Value);
    }

    private static bool HostAllowed(HttpContext context, string host)
    {
        var allowed = context
            .RequestServices?.GetService<IOptions<HostFilteringOptions>>()
            ?.Value.AllowedHosts;
        if (allowed is not null && HasRealHosts(allowed))
        {
            return Matches(allowed, host);
        }

        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasRealHosts(IEnumerable<string> allowed)
    {
        foreach (var entry in allowed)
        {
            if (entry != "*")
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(IEnumerable<string> allowed, string host)
    {
        foreach (var entry in allowed)
        {
            // Wildcard "*" is ASP.NET Core's default and does not name a real host for plain http own-origin.
            if (entry == "*")
            {
                continue;
            }

            if (string.Equals(entry, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (
                entry.StartsWith("*.", StringComparison.Ordinal)
                && host.Length > entry.Length - 1
                && host.EndsWith(entry[1..], StringComparison.OrdinalIgnoreCase)
            )
            {
                return true;
            }
        }

        return false;
    }
}
