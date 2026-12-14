// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using OpenTransport.Samples.Notes;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>Certificate helpers take caller SANs and mint in memory.</summary>
internal sealed class CertificateHelperTests
{
    [Test]
    public void Create_DefaultHasLoopbackIpSansAndNoSharedDnsName()
    {
        using var loopback = LoopbackCertificate.Create();
        using var notes = NotesCertificate.Create();
        ExpectDefault(loopback);
        ExpectDefault(notes);
        ExpectNoProcessGlobalPfx();
    }

    [Test]
    public void Create_UsesCallerSansAndDoesNotReuseAGlobalFile()
    {
        using var first = LoopbackCertificate.Create(["session-a.local"], []);
        using var second = LoopbackCertificate.Create(["session-b.local"], [IPAddress.Loopback]);
        using var notes = NotesCertificate.Create(["session-a.local"], []);

        ExpectSans(first, ["session-a.local"], []);
        ExpectSans(second, ["session-b.local"], [IPAddress.Loopback]);
        ExpectSans(notes, ["session-a.local"], []);
        Expect.That(
            string.Equals(
                first.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                "session-a.local",
                StringComparison.Ordinal
            ),
            first.Subject
        );
        Expect.That(
            string.Equals(
                second.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                "session-b.local",
                StringComparison.Ordinal
            ),
            second.Subject
        );
        Expect.That(
            !Convert
                .ToHexString(first.GetCertHash())
                .Equals(Convert.ToHexString(second.GetCertHash()), StringComparison.Ordinal),
            "a second mint reused the first certificate"
        );
        ExpectNoProcessGlobalPfx();
    }

    [Test]
    public void Create_EmptySansFailsClosed()
    {
        InvalidOperationException? loopback = null;
        InvalidOperationException? notes = null;
        try
        {
            LoopbackCertificate.Create([], []).Dispose();
        }
        catch (InvalidOperationException ex)
        {
            loopback = ex;
        }

        try
        {
            NotesCertificate.Create([], []).Dispose();
        }
        catch (InvalidOperationException ex)
        {
            notes = ex;
        }

        Expect.That(loopback is not null, "LoopbackCertificate accepted empty SANs");
        Expect.That(notes is not null, "NotesCertificate accepted empty SANs");
    }

    private static void ExpectDefault(X509Certificate2 certificate)
    {
        var (dns, ips) = Sans(certificate);
        Expect.That(dns.Count == 0, string.Join(',', dns));
        Expect.That(
            ips.Contains(IPAddress.Loopback) && ips.Contains(IPAddress.IPv6Loopback),
            string.Join(',', ips)
        );
        Expect.That(
            string.Equals(
                certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false),
                IPAddress.Loopback.ToString(),
                StringComparison.Ordinal
            ),
            certificate.Subject
        );
    }

    private static void ExpectSans(
        X509Certificate2 certificate,
        IReadOnlyList<string> dnsNames,
        IReadOnlyList<IPAddress> ipAddresses
    )
    {
        var (dns, ips) = Sans(certificate);
        Expect.That(
            dns.Count == dnsNames.Count && dnsNames.All(dns.Contains),
            string.Join(',', dns)
        );
        Expect.That(
            ips.Count == ipAddresses.Count && ipAddresses.All(ips.Contains),
            string.Join(',', ips)
        );
    }

    private static (IReadOnlyList<string> Dns, IReadOnlyList<IPAddress> Ips) Sans(
        X509Certificate2 certificate
    )
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is X509SubjectAlternativeNameExtension san)
            {
                return ([.. san.EnumerateDnsNames()], [.. san.EnumerateIPAddresses()]);
            }
        }

        throw new InvalidOperationException("The certificate has no SAN extension.");
    }

    private static void ExpectNoProcessGlobalPfx()
    {
        Expect.That(!File.Exists("/tmp/ot-loopback.pfx"), "/tmp/ot-loopback.pfx exists");
        Expect.That(
            !File.Exists(Path.Combine(Path.GetTempPath(), "ot-loopback.pfx")),
            "temp ot-loopback.pfx exists"
        );
    }
}
