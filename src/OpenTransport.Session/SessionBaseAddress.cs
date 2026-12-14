// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net;

namespace OpenTransport.Session;

/// <summary>
/// Resolves the injected base address of a session. There is no default host and no default port: an
/// application host and a client factory both call <see cref="Resolve"/> and pass the result to a connector.
/// </summary>
public static class SessionBaseAddress
{
    /// <summary>The configuration key a host maps to <c>configuredAddress</c>.</summary>
    public const string ConfigurationKey = "OpenTransport:BaseAddress";

    /// <summary>The environment variable. When it is set it overrides <see cref="ConfigurationKey"/>.</summary>
    public const string EnvironmentVariable = "OT_BASE_ADDRESS";

    /// <summary>
    /// Returns <paramref name="address"/> when it is set, otherwise the <see cref="EnvironmentVariable"/> value,
    /// otherwise <paramref name="configuredAddress"/>. A blank environment value is not set. Each call reads the
    /// environment again.
    /// </summary>
    /// <param name="address">The connect URI the caller passed in. When set, it is the only address used.</param>
    /// <param name="configuredAddress">The <see cref="ConfigurationKey"/> value, when the host read it.</param>
    /// <param name="environment">Reads one environment variable. Null reads the process environment.</param>
    /// <returns>The absolute address as a <see cref="Uri"/>; text is trimmed of surrounding white space first.</returns>
    /// <exception cref="InvalidOperationException">
    /// No address was injected, or the injected one is not an absolute <c>https</c>, <c>wss</c>, or loopback <c>ws</c> URI
    /// with a host, a port other than 0, and no query, fragment, or user info (OT-SES-005).
    /// </exception>
    public static Uri Resolve(
        Uri? address,
        string? configuredAddress = null,
        Func<string, string?>? environment = null
    )
    {
        if (address is not null)
        {
            return Validate(address, "the connect Uri");
        }

        var fromEnvironment = (environment ?? Environment.GetEnvironmentVariable)(
            EnvironmentVariable
        );
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Parse(fromEnvironment, EnvironmentVariable);
        }

        if (!string.IsNullOrWhiteSpace(configuredAddress))
        {
            return Parse(configuredAddress, ConfigurationKey);
        }

        throw new InvalidOperationException(
            $"No base address was injected. Pass a Uri, set {EnvironmentVariable}, or set {ConfigurationKey}. "
                + "OpenTransport does not default a host or a port."
        );
    }

    /// <summary>
    /// The one rule for plain <c>ws</c>: the token travels in <c>AUTHENTICATE</c>, so a session authenticates inside
    /// TLS (section 14 of the session specification) and plain <c>ws</c> never leaves the machine. Resolution and the
    /// WebSocket connector both call it, so a <see cref="Uri"/> handed straight to a connector is as safe as a
    /// resolved one. The message names the host class, never the host, a token or user info.
    /// </summary>
    internal static void RefusePlainWsOffLoopback(Uri address, string source)
    {
        if (
            string.Equals(address.Scheme, Uri.UriSchemeWs, StringComparison.OrdinalIgnoreCase)
            && !IsLoopbackHost(address)
        )
        {
            throw new InvalidOperationException(
                $"{source} names a remote host over plain ws; ws is accepted only for a loopback host, so a remote host needs TLS (wss or https)."
            );
        }
    }

    // An IP literal is loopback when IPAddress.IsLoopback says so (127.0.0.0/8, ::1, ::ffff:127.x): Uri.IsLoopback
    // is wider and also accepts the deprecated IPv4-compatible IPv6 forms. The one name accepted is exactly
    // localhost (the Uri has already lower-cased the host), so localhost. and localhost.example are refused.
    private static bool IsLoopbackHost(Uri address) =>
        IPAddress.TryParse(address.DnsSafeHost, out var ip)
            ? IPAddress.IsLoopback(ip)
            : string.Equals(address.DnsSafeHost, "localhost", StringComparison.Ordinal);

    private static Uri Parse(string text, string source)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
        {
            throw new InvalidOperationException($"{source} is not an absolute URI.");
        }

        return Validate(parsed, source);
    }

    private static Uri Validate(Uri address, string source)
    {
        if (!address.IsAbsoluteUri)
        {
            throw new InvalidOperationException($"{source} is not an absolute URI.");
        }

        if (
            !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(address.Scheme, Uri.UriSchemeWss, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(address.Scheme, Uri.UriSchemeWs, StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new InvalidOperationException(
                $"{source} must be an https, wss or loopback ws URI."
            );
        }

        RefusePlainWsOffLoopback(address, source);

        if (address.Port == 0)
        {
            throw new InvalidOperationException($"{source} must not use port 0.");
        }

        if (
            IPAddress.TryParse(address.DnsSafeHost, out var host)
            && (IPAddress.Any.Equals(host) || IPAddress.IPv6Any.Equals(host))
        )
        {
            throw new InvalidOperationException(
                $"{source} names the wildcard address {host}, which a client cannot connect to."
            );
        }

        if (address.Query.Length > 0)
        {
            throw new InvalidOperationException($"{source} must not have a query (OT-SES-005).");
        }

        if (address.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{source} must not have a fragment (OT-SES-005).");
        }

        if (address.UserInfo.Length > 0)
        {
            throw new InvalidOperationException($"{source} must not carry user info.");
        }

        return address;
    }
}
