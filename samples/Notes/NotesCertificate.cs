// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// A short-lived certificate for a loopback run. The validity window is under 14 days, which is what
/// the WebTransport client accepts for a certificate hash. Certificates are minted in memory. There is
/// no process-global PFX path.
/// </summary>
internal static class NotesCertificate
{
    private static readonly IPAddress[] LoopbackAddresses =
    [
        IPAddress.Loopback,
        IPAddress.IPv6Loopback,
    ];

    /// <summary>
    /// Creates a certificate whose private key is exportable and whose SANs are the loopback IP
    /// addresses. The subject is the IPv4 loopback address, not a shared DNS name.
    /// </summary>
    /// <returns>The certificate. The caller disposes it.</returns>
    public static X509Certificate2 Create() => Create([], LoopbackAddresses);

    /// <summary>
    /// Creates a certificate whose subject and SANs are exactly the DNS names and IP addresses the
    /// caller will use. The subject is the first DNS name, or the first IPv4 address, and is never a
    /// default host name when the caller passed another name.
    /// </summary>
    /// <param name="dnsNames">DNS SANs. Empty when the caller connects by IP.</param>
    /// <param name="ipAddresses">IP SANs. Empty when the caller connects by DNS name only.</param>
    /// <returns>The certificate. The caller disposes it.</returns>
    public static X509Certificate2 Create(
        IReadOnlyList<string> dnsNames,
        IReadOnlyList<IPAddress> ipAddresses
    )
    {
        ArgumentNullException.ThrowIfNull(dnsNames);
        ArgumentNullException.ThrowIfNull(ipAddresses);
        if (dnsNames.Count == 0 && ipAddresses.Count == 0)
        {
            throw new InvalidOperationException(
                "A certificate helper requires at least one DNS name or IP SAN."
            );
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var distinguished = new X500DistinguishedNameBuilder();
        distinguished.AddCommonName(CommonName(dnsNames, ipAddresses));
        var request = new CertificateRequest(distinguished.Build(), key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in dnsNames)
        {
            san.AddDnsName(name);
        }

        foreach (var address in ipAddresses)
        {
            san.AddIpAddress(address);
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false)
        );
        using var issued = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        var pfx = issued.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(
            pfx,
            ReadOnlySpan<char>.Empty,
            X509KeyStorageFlags.Exportable
        );
    }

    private static string CommonName(
        IReadOnlyList<string> dnsNames,
        IReadOnlyList<IPAddress> ipAddresses
    )
    {
        if (dnsNames.Count > 0)
        {
            return dnsNames[0];
        }

        foreach (var address in ipAddresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return address.ToString();
            }
        }

        return ipAddresses[0].ToString();
    }
}
