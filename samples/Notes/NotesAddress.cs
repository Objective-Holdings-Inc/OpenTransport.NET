using System;
using System.Net;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// Resolves the session base address. Listeners bind port 0 and report the bound URI. Clients take
/// that URI, or an injected <see cref="EnvironmentVariable"/> / <see cref="ConfigKey"/> value. There
/// is no default host or port.
/// </summary>
internal static class NotesAddress
{
    /// <summary>Configuration key for the injected base address.</summary>
    public const string ConfigKey = "OpenTransport:BaseAddress";

    /// <summary>Environment variable for the injected base address. Overrides <see cref="ConfigKey"/>.</summary>
    public const string EnvironmentVariable = "OT_BASE_ADDRESS";

    /// <summary>
    /// Returns <paramref name="uri"/> when it is set, otherwise <see cref="EnvironmentVariable"/>,
    /// otherwise <paramref name="configurationBaseAddress"/>. Missing injection fails closed.
    /// </summary>
    /// <param name="uri">The connect URI. When set, it is the only address used.</param>
    /// <param name="configurationBaseAddress">The <see cref="ConfigKey"/> value, when the host mapped it.</param>
    /// <returns>The absolute base address.</returns>
    /// <exception cref="InvalidOperationException">No absolute URI was injected.</exception>
    public static Uri Require(Uri? uri, string? configurationBaseAddress = null)
    {
        if (uri is not null)
        {
            if (!uri.IsAbsoluteUri)
            {
                throw new InvalidOperationException(
                    "The base address must be an absolute URI. OpenTransport does not default a host or port."
                );
            }

            return uri;
        }

        var environment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(environment))
        {
            return new Uri(environment, UriKind.Absolute);
        }

        if (!string.IsNullOrWhiteSpace(configurationBaseAddress))
        {
            return new Uri(configurationBaseAddress, UriKind.Absolute);
        }

        throw new InvalidOperationException(
            "A base address is required. Pass a Uri, set OT_BASE_ADDRESS, or set OpenTransport:BaseAddress. OpenTransport does not default a host or port."
        );
    }

    /// <summary>
    /// Builds the mount URI from the listener's bound endpoint. The host is the bound IP, not a shared
    /// DNS name.
    /// </summary>
    /// <param name="localEndPoint">The endpoint the listener reported after listen.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <returns>The absolute https URI of the mount.</returns>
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
        if (IPAddress.Any.Equals(address) || IPAddress.IPv6Any.Equals(address))
        {
            address = IPAddress.Loopback;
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
