// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Net;
using System.Text;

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
    /// with a host, a port other than 0, and no query, fragment, or user info (OT-SES-005), or its host has no IDN form, an
    /// IPv6 zone identifier or is a wildcard address.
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

    /// <summary>
    /// Refuses an IPv6 literal carrying a zone identifier (percent-encoded, raw or empty) for every scheme before
    /// <see cref="RefusePlainWsOffLoopback"/> (OT-SES-032; RFC 3986 section 3.2.2, RFC 9844). Judged on the address
    /// text and on <see cref="Uri.IdnHost"/> so neither empty zones nor backslash-separated authorities are missed.
    /// The message names the fault class, never the host, a token or user info.
    /// </summary>
    internal static void RefuseIPv6ZoneIdentifier(Uri address, string source)
    {
        if (
            HasIPv6ZoneIdentifier(address.OriginalString)
            || (
                address.HostNameType == UriHostNameType.IPv6
                && address.IdnHost.Contains('%', StringComparison.Ordinal)
            )
        )
        {
            throw ZoneIdentifierError(source);
        }
    }

    private static InvalidOperationException ZoneIdentifierError(string source) =>
        new(
            $"{source} has an IPv6 zone identifier, which the host of a URI cannot hold (RFC 3986 section 3.2.2, RFC 9844)."
        );

    /// <summary>
    /// Refuses a host that no connector connects to, judged on <see cref="Uri.IdnHost"/>, the form a connector connects
    /// to: an IPv6 zone identifier (OT-SES-032), a host with no IDN form, and a wildcard address. Resolution and both
    /// connectors call it.
    /// </summary>
    internal static void RefuseUnconnectableHost(Uri address, string source)
    {
        RefuseIPv6ZoneIdentifier(address, source);

        string connected;
        try
        {
            connected = address.IdnHost;
        }
        catch (UriFormatException error)
        {
            throw new InvalidOperationException($"{source} has a host with no IDN form.", error);
        }

        // Uri hands back a host it cannot read as a DNS name, such as one whose label starts with "-", as it is written.
        if (address.HostNameType != UriHostNameType.IPv6 && !Ascii.IsValid(connected))
        {
            throw new InvalidOperationException($"{source} has a host with no IDN form.");
        }

        // An IPv4-mapped address is its IPv4 address (RFC 4291 section 2.5.5.2), so ::ffff:0.0.0.0 is 0.0.0.0, which is
        // not a destination (RFC 1122 section 3.2.1.3).
        if (
            IPAddress.TryParse(connected, out var host)
            && (
                IPAddress.Any.Equals(host.IsIPv4MappedToIPv6 ? host.MapToIPv4() : host)
                || IPAddress.IPv6Any.Equals(host)
            )
        )
        {
            throw new InvalidOperationException(
                $"{source} names the wildcard address {host}, which a client cannot connect to."
            );
        }
    }

    // OT-SES-031: the host is judged as the RFC 3986 grammar reads it from the text of the address, not as Uri
    // normalizes it (Uri turns 127.1, 0x7f.0.0.1 and 2130706433 into 127.0.0.1, and those are names, not addresses).
    // Loopback is an IPv4address of 127.0.0.0/8 (four decimal octets without a leading zero), an IPv6 literal that is
    // ::1 or the IPv4-mapped form of such an address in any spelling (a zone identifier makes it remote, and so does
    // the deprecated IPv4-compatible form), or exactly the name localhost in any ASCII case.
    private static bool IsLoopbackHost(Uri address)
    {
        var host = HostText(address.OriginalString);
        if (host.Length > 1 && host[0] == '[' && host[^1] == ']')
        {
            var literal = host[1..^1];

            // A zone identifier makes the address remote, whatever the parser takes of it, and so does a dotted tail
            // that is not an RFC 3986 IPv4address ([::ffff:127.1]).
            var dotted = literal.LastIndexOf(':', StringComparison.Ordinal) + 1;
            return literal.IndexOf('%', StringComparison.Ordinal) < 0
                && (
                    literal.IndexOf('.', StringComparison.Ordinal) < 0
                    || IsStrictIPv4(literal[dotted..], out _)
                )
                && IPAddress.TryParse(literal, out var ip)
                && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                && IPAddress.IsLoopback(ip)
                && IPAddress.TryParse(address.DnsSafeHost, out var connected)
                && ip.Equals(connected);
        }

        if (IsStrictIPv4(host, out var first))
        {
            // The connector connects to Uri.IdnHost, which is Uri.Host for an IPv4 address: the host it judged is the
            // host it reaches.
            return first == 127 && string.Equals(address.Host, host, StringComparison.Ordinal);
        }

        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            && string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    // OT-SES-032: an IPv6 literal carrying a zone identifier (percent-encoded, raw or empty) is refused for every
    // scheme before OT-SES-031, judged on the literal in the address text so an empty zone is never silently dropped.
    private static bool HasIPv6ZoneIdentifier(string text)
    {
        var start = text.IndexOf("://", StringComparison.Ordinal);
        if (start <= 0)
        {
            return false;
        }

        var host = HostText(text);
        return host.Length > 1
            && host[0] == '['
            && host[^1] == ']'
            && host.Contains('%', StringComparison.Ordinal);
    }

    // The host of the authority of an absolute address: after the scheme and "//", before the path, query or fragment,
    // after the user information, before the port. An IPv6 literal keeps its brackets.
    private static string HostText(string text)
    {
        var start = text.IndexOf("://", StringComparison.Ordinal);
        var authority = start < 0 ? text : text[(start + 3)..];
        var end = authority.IndexOfAny(['/', '?', '#']);
        if (end >= 0)
        {
            authority = authority[..end];
        }

        authority = authority[(authority.LastIndexOf('@', StringComparison.Ordinal) + 1)..];
        if (authority.Length > 0 && authority[0] == '[')
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            return close < 0 ? authority : authority[..(close + 1)];
        }

        var colon = authority.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? authority : authority[..colon];
    }

    // The RFC 3986 IPv4address: four decimal octets, each 0 to 255, none with a leading zero.
    private static bool IsStrictIPv4(string host, out int first)
    {
        first = -1;
        var parts = host.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            var part = parts[i];
            if (
                part.Length is 0 or > 3
                || (part.Length > 1 && part[0] == '0')
                || !part.All(char.IsAsciiDigit)
            )
            {
                return false;
            }

            var octet = int.Parse(part, System.Globalization.CultureInfo.InvariantCulture);
            if (octet > 255)
            {
                return false;
            }

            if (i == 0)
            {
                first = octet;
            }
        }

        return true;
    }

    private static Uri Parse(string text, string source)
    {
        var trimmed = text.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            if (HasIPv6ZoneIdentifier(trimmed))
            {
                throw ZoneIdentifierError(source);
            }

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

        RefuseIPv6ZoneIdentifier(address, source);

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

        RefuseUnconnectableHost(address, source);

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
