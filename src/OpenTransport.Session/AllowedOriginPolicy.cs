using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace OpenTransport.Session;

/// <summary>
/// Opt-in browser <c>Origin</c> matching policy supporting exact canonical origins, wildcard subdomain
/// patterns, custom predicates, and development-only HTTP/HTTPS any-origin matching (OT-SES-012, OT-SES-832).
/// Every mode enforces strict canonical RFC 6454 <c>http</c>/<c>https</c> origin syntax before matching,
/// and hosts always echo the exact validated request <c>Origin</c> rather than <c>*</c>.
/// </summary>
public sealed class AllowedOriginPolicy
{
    private const int MaxOriginLength = 2048;

    private readonly PolicyMode _mode;
    private readonly HashSet<string>? _exactOrigins;
    private readonly WildcardRule[]? _wildcardRules;
    private readonly Func<string, bool>? _predicate;

    private AllowedOriginPolicy(
        PolicyMode mode,
        HashSet<string>? exactOrigins = null,
        WildcardRule[]? wildcardRules = null,
        Func<string, bool>? predicate = null
    )
    {
        _mode = mode;
        _exactOrigins = exactOrigins;
        _wildcardRules = wildcardRules;
        _predicate = predicate;
    }

    /// <summary>
    /// Creates a policy from exact canonical origins and wildcard subdomain patterns of the form
    /// <c>&lt;scheme&gt;://*.&lt;domain&gt;[:&lt;port&gt;]</c>. Wildcard base domains must contain at least
    /// two DNS labels and cannot be IP addresses.
    /// </summary>
    /// <param name="patterns">Exact origins or wildcard subdomain patterns.</param>
    /// <returns>An immutable origin policy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="patterns"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An entry is <see langword="null"/>, empty, or malformed.</exception>
    public static AllowedOriginPolicy FromPatterns(IReadOnlyList<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        HashSet<string>? exact = null;
        List<WildcardRule>? wildcards = null;
        for (var i = 0; i < patterns.Count; i++)
        {
            var pattern = patterns[i];
            if (string.IsNullOrEmpty(pattern))
            {
                throw new ArgumentException(
                    "An origin pattern must not be null or empty.",
                    nameof(patterns)
                );
            }

            if (pattern.Contains('*', StringComparison.Ordinal))
            {
                string scheme;
                int prefixLength;
                if (pattern.StartsWith("https://*.", StringComparison.Ordinal))
                {
                    scheme = "https";
                    prefixLength = 10;
                }
                else if (pattern.StartsWith("http://*.", StringComparison.Ordinal))
                {
                    scheme = "http";
                    prefixLength = 9;
                }
                else
                {
                    throw new ArgumentException(
                        "A wildcard origin pattern must use the form 'http://*.domain[:port]' or 'https://*.domain[:port]'.",
                        nameof(patterns)
                    );
                }

                var remainder = pattern[prefixLength..];
                if (remainder.Contains('*', StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        "A wildcard origin pattern may contain only a single leading '*.' label.",
                        nameof(patterns)
                    );
                }

                var synthetic = scheme + "://" + remainder;
                if (
                    !TryParseCanonicalOrigin(
                        synthetic,
                        out var parsedScheme,
                        out var baseDomain,
                        out var port,
                        out var isIpAddress
                    )
                    || isIpAddress
                    || !baseDomain.Contains('.', StringComparison.Ordinal)
                )
                {
                    throw new ArgumentException(
                        "A wildcard origin pattern must specify a canonical DNS base domain with at least two labels.",
                        nameof(patterns)
                    );
                }

                wildcards ??= [];
                wildcards.Add(
                    new WildcardRule(parsedScheme, "." + baseDomain, baseDomain.Length, port)
                );
            }
            else
            {
                if (!TryParseCanonicalOrigin(pattern, out _, out _, out _, out _))
                {
                    throw new ArgumentException(
                        "An exact origin pattern must be a canonical http or https origin.",
                        nameof(patterns)
                    );
                }

                exact ??= new HashSet<string>(StringComparer.Ordinal);
                exact.Add(pattern);
            }
        }

        return new AllowedOriginPolicy(
            PolicyMode.Patterns,
            exact,
            wildcards is null ? null : [.. wildcards]
        );
    }

    /// <summary>
    /// Creates a policy backed by a custom predicate. The predicate is only invoked after
    /// <paramref name="predicate"/> inputs pass strict canonical <c>http</c>/<c>https</c> origin parsing.
    /// </summary>
    /// <param name="predicate">Returns <see langword="true"/> to allow the canonical origin.</param>
    /// <returns>An immutable origin policy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="predicate"/> is <see langword="null"/>.</exception>
    public static AllowedOriginPolicy FromPredicate(Func<string, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new AllowedOriginPolicy(PolicyMode.Predicate, predicate: predicate);
    }

    /// <summary>
    /// Creates a development-only policy that allows any syntactically canonical <c>http</c> or
    /// <c>https</c> origin (still refusing <c>"null"</c>, <c>"*"</c>, other schemes, and malformed values).
    /// </summary>
    /// <returns>A development-only origin policy.</returns>
    public static AllowedOriginPolicy AllowAnyHttpOriginForDevelopment() =>
        new(PolicyMode.AllowAnyHttpDevelopment);

    /// <summary>
    /// Evaluates whether <paramref name="origin"/> is allowed by this policy.
    /// Strict canonical RFC 6454 <c>http</c>/<c>https</c> origin validation runs first for every mode.
    /// </summary>
    /// <param name="origin">The raw <c>Origin</c> header value.</param>
    /// <returns><see langword="true"/> when canonical and permitted by this policy; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// IPv4-mapped IPv6 addresses are formatted in dotted form by <see cref="IPAddress.ToString"/> while browsers
    /// emit hex, so such origins are always refused (fail-closed). Callers using <c>FromPatterns</c> must avoid
    /// multi-label public suffixes such as <c>*.co.uk</c>.
    /// </remarks>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An origin predicate that throws must fail closed rather than crashing the host accept loop or leaking unhandled 500 responses."
    )]
    public bool IsAllowed(string origin)
    {
        if (
            !TryParseCanonicalOrigin(
                origin,
                out var scheme,
                out var host,
                out var port,
                out var isIpAddress
            )
        )
        {
            return false;
        }

        switch (_mode)
        {
            case PolicyMode.AllowAnyHttpDevelopment:
                return true;
            case PolicyMode.Predicate:
                try
                {
                    return _predicate!(origin);
                }
                catch (Exception)
                {
                    return false;
                }
            case PolicyMode.Patterns:
                if (_exactOrigins is not null && _exactOrigins.Contains(origin))
                {
                    return true;
                }

                if (isIpAddress || _wildcardRules is null)
                {
                    return false;
                }

                foreach (var rule in _wildcardRules)
                {
                    if (
                        string.Equals(scheme, rule.Scheme, StringComparison.Ordinal)
                        && port == rule.Port
                        && host.Length > rule.BaseDomainLength + 1
                        && host.EndsWith(rule.DotBaseDomain, StringComparison.Ordinal)
                    )
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    internal static bool TryParseCanonicalOrigin(
        string? origin,
        out string scheme,
        out string host,
        out int port,
        out bool isIpAddress
    )
    {
        scheme = string.Empty;
        host = string.Empty;
        port = 0;
        isIpAddress = false;
        if (
            string.IsNullOrEmpty(origin)
            || origin.Length > MaxOriginLength
            || string.Equals(origin, "null", StringComparison.Ordinal)
            || string.Equals(origin, "*", StringComparison.Ordinal)
        )
        {
            return false;
        }

        for (var i = 0; i < origin.Length; i++)
        {
            if (origin[i] is < (char)0x21 or > (char)0x7E)
            {
                return false;
            }
        }

        int defaultPort;
        int authorityStart;
        if (origin.StartsWith("https://", StringComparison.Ordinal))
        {
            scheme = "https";
            defaultPort = 443;
            authorityStart = 8;
        }
        else if (origin.StartsWith("http://", StringComparison.Ordinal))
        {
            scheme = "http";
            defaultPort = 80;
            authorityStart = 7;
        }
        else
        {
            return false;
        }

        var authority = origin.AsSpan(authorityStart);
        if (authority.IsEmpty || authority.IndexOfAny('/', '?', '#', '@', '\\', ' ') >= 0)
        {
            return false;
        }

        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close <= 1)
            {
                return false;
            }

            var inner = authority[1..close];
            if (inner.IndexOf('%') >= 0)
            {
                return false;
            }

            var innerText = inner.ToString();
            if (
                !IPAddress.TryParse(innerText, out var ipv6)
                || ipv6.AddressFamily != AddressFamily.InterNetworkV6
                || !string.Equals(innerText, ipv6.ToString(), StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (close + 1 == authority.Length)
            {
                port = defaultPort;
            }
            else if (
                authority[close + 1] != ':'
                || !TryParseCanonicalPort(authority[(close + 2)..], defaultPort, out port)
            )
            {
                return false;
            }

            host = authority[..(close + 1)].ToString();
            isIpAddress = true;
            return true;
        }

        if (authority.IndexOfAny('[', ']') >= 0)
        {
            return false;
        }

        var colon = authority.IndexOf(':');
        ReadOnlySpan<char> hostSpan;
        if (colon >= 0)
        {
            hostSpan = authority[..colon];
            var portSpan = authority[(colon + 1)..];
            if (
                portSpan.IndexOf(':') >= 0
                || !TryParseCanonicalPort(portSpan, defaultPort, out port)
            )
            {
                return false;
            }
        }
        else
        {
            hostSpan = authority;
            port = defaultPort;
        }

        if (hostSpan.Length is < 1 or > 253 || hostSpan[0] == '.' || hostSpan[^1] == '.')
        {
            return false;
        }

        var labelLength = 0;
        var prevChar = '\0';
        var lastLabelAllDigits = true;
        for (var i = 0; i < hostSpan.Length; i++)
        {
            var c = hostSpan[i];
            if (c == '.')
            {
                if (labelLength == 0 || prevChar == '-')
                {
                    return false;
                }

                labelLength = 0;
                prevChar = c;
                lastLabelAllDigits = true;
                continue;
            }

            var isLowerAlpha = c is >= 'a' and <= 'z';
            var isDigit = c is >= '0' and <= '9';
            if (
                (!isLowerAlpha && !isDigit && c != '-')
                || (labelLength == 0 && c == '-')
                || labelLength >= 63
            )
            {
                return false;
            }

            if (!isDigit)
            {
                lastLabelAllDigits = false;
            }

            labelLength++;
            prevChar = c;
        }

        if (labelLength == 0 || prevChar == '-')
        {
            return false;
        }

        var hostText = hostSpan.ToString();
        if (IPAddress.TryParse(hostText, out var parsed))
        {
            if (
                parsed.AddressFamily != AddressFamily.InterNetwork
                || !string.Equals(parsed.ToString(), hostText, StringComparison.Ordinal)
            )
            {
                return false;
            }

            isIpAddress = true;
        }
        else if (lastLabelAllDigits)
        {
            return false;
        }

        host = hostText;
        return true;
    }

    private static bool TryParseCanonicalPort(
        ReadOnlySpan<char> portSpan,
        int defaultPort,
        out int port
    )
    {
        port = 0;
        if (portSpan.IsEmpty || portSpan.Length > 5 || portSpan[0] == '0')
        {
            return false;
        }

        var value = 0;
        for (var i = 0; i < portSpan.Length; i++)
        {
            var c = portSpan[i];
            if (c is < '0' or > '9')
            {
                return false;
            }

            value = value * 10 + (c - '0');
        }

        if (value is < 1 or > 65535 || value == defaultPort)
        {
            return false;
        }

        port = value;
        return true;
    }

    private enum PolicyMode : byte
    {
        Patterns = 0,
        Predicate = 1,
        AllowAnyHttpDevelopment = 2,
    }

    private readonly struct WildcardRule(
        string scheme,
        string dotBaseDomain,
        int baseDomainLength,
        int port
    )
    {
        internal string Scheme { get; } = scheme;

        internal string DotBaseDomain { get; } = dotBaseDomain;

        internal int BaseDomainLength { get; } = baseDomainLength;

        internal int Port { get; } = port;
    }
}
