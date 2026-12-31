// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace OpenTransport.Session.WebTransport;

/// <summary>
/// The host names a listener certificate is valid for: its subjectAltName DNS names (including RFC 6125 single-label
/// left-most wildcards such as <c>*.example.com</c>) and IP addresses (RFC 5280 4.2.1.6). A WebTransport server's own
/// origin is counted as allowed only for a host these names cover (design section 2).
/// </summary>
internal sealed class ListenerCertificateNames
{
    private const string SubjectAltNameOid = "2.5.29.17";
    private static readonly Asn1Tag DnsNameTag = new(TagClass.ContextSpecific, 2);
    private static readonly Asn1Tag IpAddressTag = new(TagClass.ContextSpecific, 7);

    private readonly HashSet<string> _exact;
    private readonly List<string> _wildcardSuffixes;

    private ListenerCertificateNames(HashSet<string> exact, List<string> wildcardSuffixes)
    {
        _exact = exact;
        _wildcardSuffixes = wildcardSuffixes;
    }

    /// <summary>The names of <paramref name="certificate"/>, or null when there is no certificate.</summary>
    internal static ListenerCertificateNames? Of(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return null;
        }

        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wildcards = new List<string>();
        foreach (var extension in certificate.Extensions)
        {
            if (extension.Oid?.Value != SubjectAltNameOid)
            {
                continue;
            }

            var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER);
            var generalNames = reader.ReadSequence();
            while (generalNames.HasData)
            {
                var tag = generalNames.PeekTag();
                if (tag.TagClass == DnsNameTag.TagClass && tag.TagValue == DnsNameTag.TagValue)
                {
                    var dns = generalNames.ReadCharacterString(
                        UniversalTagNumber.IA5String,
                        DnsNameTag
                    );
                    if (dns.StartsWith("*.", StringComparison.Ordinal))
                    {
                        var suffix = dns[1..]; // includes leading '.'
                        // RFC 6125: left-most single wildcard only, no further '*', and at least two domain labels.
                        if (
                            suffix.Length > 3
                            && suffix[1] != '.'
                            && !suffix.AsSpan(1).Contains('*')
                            && suffix.AsSpan(1).Contains('.')
                        )
                        {
                            wildcards.Add(suffix);
                        }
                    }
                    else if (dns.IndexOf('*', StringComparison.Ordinal) < 0)
                    {
                        exact.Add(dns);
                    }
                }
                else if (
                    tag.TagClass == IpAddressTag.TagClass
                    && tag.TagValue == IpAddressTag.TagValue
                )
                {
                    var address = new IPAddress(generalNames.ReadOctetString(IpAddressTag));
                    exact.Add(address.ToString());
                }
                else
                {
                    generalNames.ReadEncodedValue();
                }
            }
        }

        return new ListenerCertificateNames(exact, wildcards);
    }

    /// <summary>
    /// True when <paramref name="host"/> matches an exact SAN DNS/IP entry, or matches a single-label left-most
    /// wildcard DNS SAN entry (never IP literals, apex, or multi-label subdomains).
    /// </summary>
    internal bool Matches(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (_exact.Contains(host))
        {
            return true;
        }

        if (_wildcardSuffixes.Count == 0 || IPAddress.TryParse(host, out _))
        {
            return false;
        }

        var firstDot = host.IndexOf('.', StringComparison.Ordinal);
        if (firstDot <= 0)
        {
            return false;
        }

        var hostSuffix = host[firstDot..];
        foreach (var suffix in _wildcardSuffixes)
        {
            if (string.Equals(hostSuffix, suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
