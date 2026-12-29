// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// Builds the mount URI from the endpoint a listener reported after it bound port 0. A client takes
/// that URI through <see cref="SessionBaseAddress.Resolve"/>; there is no default host or port.
/// </summary>
internal static class NotesAddress
{
    /// <summary>
    /// Builds the mount URI from the listener's bound endpoint. The host is the bound IP, not a shared
    /// DNS name.
    /// </summary>
    /// <param name="localEndPoint">The endpoint the listener reported after listen.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <returns>The absolute https URI of the mount.</returns>
    /// <exception cref="InvalidOperationException">
    /// The listener reported no bound IP endpoint and port, or a wildcard address that names no host.
    /// </exception>
    public static Uri FromListener(EndPoint localEndPoint, string mount)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(mount);
        if (localEndPoint is not IPEndPoint bound || bound.Port == 0)
        {
            throw new InvalidOperationException(
                "The listener has not reported a bound IP endpoint and port."
            );
        }

        var address = bound.Address;
        if (
            IPAddress.Any.Equals(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            || IPAddress.IPv6Any.Equals(address)
        )
        {
            throw new InvalidOperationException(
                $"The listener is bound to the wildcard address {address}, which names no host. Inject the address through {SessionBaseAddress.EnvironmentVariable} or {SessionBaseAddress.ConfigurationKey}."
            );
        }

        var builder = new UriBuilder
        {
            Scheme = Uri.UriSchemeHttps,
            Host = address.ToString(),
            Port = bound.Port,
            Path = "/" + mount.Trim('/'),
        };
        return builder.Uri;
    }
}
