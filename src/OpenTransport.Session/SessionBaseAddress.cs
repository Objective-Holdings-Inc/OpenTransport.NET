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

        if (
            string.Equals(address.Scheme, Uri.UriSchemeWs, StringComparison.OrdinalIgnoreCase)
            && !address.IsLoopback
        )
        {
            // The token travels in AUTHENTICATE: plain ws never leaves the machine.
            throw new InvalidOperationException(
                $"{source} must be an https or wss URI; ws is accepted only for a loopback host."
            );
        }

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
