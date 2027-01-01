// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;

namespace OpenTransport.Session;

/// <summary>
/// Normative security response headers and <c>Content-Disposition</c> formatting for <c>file-download</c>
/// responses on REST (spec/session.md OT-SES-821, OT-SES-834).
/// </summary>
public static class FileTransferHeaders
{
    /// <summary>Required <c>X-Content-Type-Options</c> value on every <c>file-download</c> response.</summary>
    public const string ContentTypeOptions = "nosniff";

    /// <summary>Required <c>Referrer-Policy</c> value on every <c>file-download</c> response.</summary>
    public const string ReferrerPolicy = "no-referrer";

    /// <summary>Required <c>Cache-Control</c> value on every <c>file-download</c> response.</summary>
    public const string CacheControl = "no-store";

    /// <summary>
    /// Formats a <c>Content-Disposition</c> header value per OT-SES-821: <c>attachment</c> or <c>inline</c>,
    /// followed when <paramref name="fileName"/> is non-null by <c>; filename*=UTF-8''</c> with every byte outside
    /// the RFC 3986 unreserved set (OT-SES-801) percent-encoded in uppercase hex.
    /// Throws <see cref="ArgumentException"/> when <paramref name="fileName"/> violates OT-SES-113.
    /// </summary>
    public static string FormatContentDisposition(FileDisposition disposition, string? fileName)
    {
        var token = disposition == FileDisposition.Inline ? "inline" : "attachment";
        if (fileName is null)
        {
            return token;
        }

        if (!FileContract.IsValidFileName(fileName))
        {
            throw new ArgumentException("fileName violates OT-SES-113.", nameof(fileName));
        }

        var utf8 = Encoding.UTF8.GetBytes(fileName);
        var encoded = new StringBuilder(utf8.Length * 3);
        foreach (var b in utf8)
        {
            if (IsUnreserved(b))
            {
                encoded.Append((char)b);
            }
            else
            {
                encoded.Append('%');
                encoded.Append(HexUpper(b >> 4));
                encoded.Append(HexUpper(b & 0xf));
            }
        }

        return $"{token}; filename*=UTF-8''{encoded}";
    }

    // RFC 3986 section 2.3 unreserved set (OT-SES-801, OT-SES-821).
    private static bool IsUnreserved(byte b) =>
        b is >= (byte)'A' and <= (byte)'Z'
        || b is >= (byte)'a' and <= (byte)'z'
        || b is >= (byte)'0' and <= (byte)'9'
        || b is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~';

    private static char HexUpper(int nibble) =>
        (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
}
