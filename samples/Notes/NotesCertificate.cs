using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// A short-lived certificate for a loopback run. The validity window is under 14 days, which is what
/// the WebTransport client accepts for a certificate hash.
/// </summary>
internal static class NotesCertificate
{
    /// <summary>Creates a certificate whose private key is exportable.</summary>
    /// <returns>The certificate. The caller disposes it.</returns>
    public static X509Certificate2 Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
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
}
