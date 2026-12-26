using System;
using System.Buffers.Binary;
using System.Text;

namespace OpenTransport.Session;

/// <summary>
/// Deterministic, length-prefixed binary codec for cross-host subject revocation payloads.
/// Format: [int32 big-endian subjectUtf8Length][subjectUtf8][int32 big-endian issuerUtf8Length][issuerUtf8].
/// Fails closed on truncated, negative-length, empty, or trailing-byte payloads.
/// </summary>
internal static class SubjectRevocationCodec
{
    internal static byte[] Encode(string subject, string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);

        var subjectByteCount = Encoding.UTF8.GetByteCount(subject);
        var issuerByteCount = Encoding.UTF8.GetByteCount(issuer);
        var buffer = new byte[sizeof(int) + subjectByteCount + sizeof(int) + issuerByteCount];

        var offset = 0;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, sizeof(int)), subjectByteCount);
        offset += sizeof(int);
        _ = Encoding.UTF8.GetBytes(subject, buffer.AsSpan(offset, subjectByteCount));
        offset += subjectByteCount;

        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, sizeof(int)), issuerByteCount);
        offset += sizeof(int);
        _ = Encoding.UTF8.GetBytes(issuer, buffer.AsSpan(offset, issuerByteCount));

        return buffer;
    }

    internal static bool TryDecode(
        ReadOnlySpan<byte> payload,
        out string subject,
        out string issuer
    )
    {
        subject = string.Empty;
        issuer = string.Empty;

        if (payload.Length < sizeof(int) * 2)
        {
            return false;
        }

        var subjectLength = BinaryPrimitives.ReadInt32BigEndian(payload[..sizeof(int)]);
        if (subjectLength <= 0 || subjectLength > payload.Length - (sizeof(int) * 2))
        {
            return false;
        }

        var issuerHeaderOffset = sizeof(int) + subjectLength;
        var issuerLength = BinaryPrimitives.ReadInt32BigEndian(
            payload.Slice(issuerHeaderOffset, sizeof(int))
        );
        if (issuerLength <= 0)
        {
            return false;
        }

        var expectedTotal = issuerHeaderOffset + sizeof(int) + issuerLength;
        if (expectedTotal != payload.Length)
        {
            return false;
        }

        var decodedSubject = Encoding.UTF8.GetString(payload.Slice(sizeof(int), subjectLength));
        var decodedIssuer = Encoding.UTF8.GetString(
            payload.Slice(issuerHeaderOffset + sizeof(int), issuerLength)
        );
        if (string.IsNullOrWhiteSpace(decodedSubject) || string.IsNullOrWhiteSpace(decodedIssuer))
        {
            return false;
        }

        subject = decodedSubject;
        issuer = decodedIssuer;
        return true;
    }
}
