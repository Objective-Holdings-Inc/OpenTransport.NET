// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenTransport.Session;

/// <summary>
/// Turns origin text from configuration, a database, a request or a host name into the one form compared
/// (OT-SES-012). Shared by the ASP.NET and WebTransport packages.
/// </summary>
internal static class OriginText
{
    /// <summary>
    /// Reduces a URL to its origin: scheme, host in the form browsers send (lower case, IDN as xn--, IPv6 in its
    /// canonical compressed form), and the port only when it is not the scheme default. A path, query or fragment is
    /// dropped. User information, white space, control characters, port 0, a trailing dot, and any host a browser
    /// would not send are refused. Returns false for anything that is not an http or https origin.
    /// </summary>
    internal static bool TryNormalize(string? value, out string origin)
    {
        origin = string.Empty;
        if (
            value is null
            || value.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
        )
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (uri.UserInfo.Length != 0 || uri.Port == 0 || !TryCanonicalHost(uri.Host, out var host))
        {
            return false;
        }

        origin = string.Concat(
            uri.Scheme,
            "://",
            host,
            uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(CultureInfo.InvariantCulture)
        );
        return true;
    }

    /// <summary>
    /// The origin of a server reached at <paramref name="scheme"/> and <paramref name="authority"/> (a Host header or the
    /// HTTP/3 :authority), or null when that is not an http or https origin.
    /// </summary>
    internal static string? OwnOriginOf(string scheme, string authority) =>
        authority.Length == 0 ? null
        : TryNormalize(scheme + "://" + authority, out var origin) ? origin
        : null;

    private static bool TryCanonicalHost(string raw, out string host)
    {
        host = string.Empty;
        if (raw.Length == 0)
        {
            return false;
        }

        if (raw[0] == '[')
        {
            if (raw[^1] != ']')
            {
                return false;
            }

            var literal = raw[1..^1];
            if (
                literal.Contains('%', StringComparison.Ordinal)
                || !IPAddress.TryParse(literal, out var address)
                || address.AddressFamily != AddressFamily.InterNetworkV6
            )
            {
                return false;
            }

            host = "[" + CanonicalIPv6(address) + "]";
            return true;
        }

        var ascii = raw;
        if (raw.Any(static c => c > 127))
        {
            try
            {
                ascii = new IdnMapping().GetAscii(raw);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        ascii = AsciiLower(ascii);
        if (ascii.Length == 0 || ascii[^1] == '.')
        {
            return false;
        }

        // A dotted-decimal host is an IPv4 literal: exactly four decimal parts, 0 to 255, with no leading zeros.
        if (ascii.All(static c => char.IsAsciiDigit(c) || c == '.'))
        {
            var parts = ascii.Split('.');
            if (
                parts.Length != 4
                || !parts.All(static p =>
                    p.Length is >= 1 and <= 3
                    && (p.Length == 1 || p[0] != '0')
                    && int.Parse(p, CultureInfo.InvariantCulture) <= 255
                )
            )
            {
                return false;
            }

            host = ascii;
            return true;
        }

        // A last label that is all digits or 0x-prefixed is a numeric host form browsers rewrite, so it is refused.
        var labels = ascii.Split('.');
        var last = labels[^1];
        if (
            last.All(static c => char.IsAsciiDigit(c))
            || last.StartsWith("0x", StringComparison.Ordinal)
        )
        {
            return false;
        }

        foreach (var label in labels)
        {
            if (
                label.Length == 0
                || label[0] == '-'
                || label[^1] == '-'
                || !label.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
            )
            {
                return false;
            }
        }

        host = ascii;
        return true;
    }

    // Lower-cases ASCII letters only. IDN names are already in their ASCII form here, so no culture is involved.
    private static string AsciiLower(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'A' and <= 'Z')
            {
                chars[i] = (char)(chars[i] + ('a' - 'A'));
            }
        }

        return new string(chars);
    }

    // The WHATWG URL serialization: eight lower-case hex groups without leading zeros, and the longest run of two or
    // more zero groups written as "::".
    private static string CanonicalIPv6(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        var groups = new int[8];
        for (var i = 0; i < 8; i++)
        {
            groups[i] = (bytes[2 * i] << 8) | bytes[(2 * i) + 1];
        }

        var bestStart = -1;
        var bestLength = 0;
        for (var i = 0; i < 8; )
        {
            if (groups[i] != 0)
            {
                i++;
                continue;
            }

            var end = i;
            while (end < 8 && groups[end] == 0)
            {
                end++;
            }

            if (end - i >= 2 && end - i > bestLength)
            {
                bestStart = i;
                bestLength = end - i;
            }

            i = end;
        }

        if (bestStart < 0)
        {
            return Join(groups, 0, 8);
        }

        return Join(groups, 0, bestStart) + "::" + Join(groups, bestStart + bestLength, 8);
    }

    private static string Join(int[] groups, int from, int to)
    {
        var text = new StringBuilder();
        for (var i = from; i < to; i++)
        {
            if (i > from)
            {
                text.Append(':');
            }

            text.Append(groups[i].ToString("x", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}
