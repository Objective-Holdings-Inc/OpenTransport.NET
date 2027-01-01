// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Text;

namespace OpenTransport.Session;

/// <summary>The <c>Content-Disposition</c> of a <c>file-download</c> operation (spec/catalog.md OT-CAT-069).</summary>
public enum FileDisposition
{
    /// <summary>Download as an attachment (<c>attachment</c>); the default when absent.</summary>
    Attachment = 0,

    /// <summary>Display inline where safe (<c>inline</c>).</summary>
    Inline = 1,
}

/// <summary>
/// The file transfer contract declared by a <c>file-download</c> or <c>file-upload</c> operation
/// (spec/catalog.md OT-CAT-065 to 069).
/// </summary>
public sealed class FileContract
{
    /// <summary>The closed list of active media types forbidden on <c>file-download</c> (OT-CAT-067).</summary>
    private static readonly HashSet<string> ActiveMediaTypes = new(StringComparer.Ordinal)
    {
        "application/ecmascript",
        "application/javascript",
        "application/x-ecmascript",
        "application/x-javascript",
        "application/xhtml+xml",
        "application/xml",
        "image/svg+xml",
        "multipart/x-mixed-replace",
        "text/ecmascript",
        "text/html",
        "text/javascript",
        "text/javascript1.0",
        "text/javascript1.1",
        "text/javascript1.2",
        "text/javascript1.3",
        "text/javascript1.4",
        "text/javascript1.5",
        "text/jscript",
        "text/livescript",
        "text/x-ecmascript",
        "text/x-javascript",
        "text/xml",
        "text/xsl",
    };

    /// <summary>Creates a <see cref="FileContract"/> for a <c>file-download</c> operation (OT-CAT-065).</summary>
    /// <param name="mediaTypes">Allowed media types, lower-case, unique, ascending UTF-8 bytes.</param>
    /// <param name="maxBytes">Maximum bytes of the downloaded file (1..Int64.MaxValue).</param>
    /// <param name="disposition">Download disposition; defaults to <see cref="FileDisposition.Attachment"/>.</param>
    public static FileContract ForDownload(
        IReadOnlyList<string> mediaTypes,
        long maxBytes,
        FileDisposition disposition = FileDisposition.Attachment
    )
    {
        ArgumentNullException.ThrowIfNull(mediaTypes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return new FileContract(mediaTypes, maxBytes, maxBytes, 1, 1, disposition);
    }

    /// <summary>Creates a <see cref="FileContract"/> for a <c>file-upload</c> operation (OT-CAT-066).</summary>
    /// <param name="mediaTypes">Allowed media types, lower-case, unique, ascending UTF-8 bytes.</param>
    /// <param name="maxFileBytes">Maximum bytes per file (1..Int64.MaxValue).</param>
    /// <param name="maxTotalBytes">Maximum total bytes across all files of a call (at least <paramref name="maxFileBytes"/>).</param>
    /// <param name="minFiles">Minimum file count (at least 1).</param>
    /// <param name="maxFiles">Maximum file count (at least <paramref name="minFiles"/>).</param>
    public static FileContract ForUpload(
        IReadOnlyList<string> mediaTypes,
        long maxFileBytes,
        long maxTotalBytes,
        int minFiles = 1,
        int maxFiles = 1
    )
    {
        ArgumentNullException.ThrowIfNull(mediaTypes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFileBytes);
        if (maxTotalBytes < maxFileBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTotalBytes),
                "maxTotalBytes must not be below maxFileBytes (OT-CAT-068)."
            );
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minFiles);
        if (maxFiles < minFiles)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFiles),
                "maxFiles must not be below minFiles (OT-CAT-068)."
            );
        }

        return new FileContract(
            mediaTypes,
            maxFileBytes,
            maxTotalBytes,
            minFiles,
            maxFiles,
            FileDisposition.Attachment
        );
    }

    private FileContract(
        IReadOnlyList<string> mediaTypes,
        long maxFileBytes,
        long maxTotalBytes,
        int minFiles,
        int maxFiles,
        FileDisposition disposition
    )
    {
        var copy = new string[mediaTypes.Count];
        var set = new HashSet<string>(mediaTypes.Count, StringComparer.Ordinal);
        for (var i = 0; i < mediaTypes.Count; i++)
        {
            var mediaType = mediaTypes[i] ?? throw new ArgumentNullException(nameof(mediaTypes));
            copy[i] = mediaType;
            _ = set.Add(mediaType);
        }

        MediaTypes = Array.AsReadOnly(copy);
        _mediaTypeSet = set;
        MaxFileBytes = maxFileBytes;
        MaxTotalBytes = maxTotalBytes;
        MinFiles = minFiles;
        MaxFiles = maxFiles;
        Disposition = disposition;
    }

    private readonly HashSet<string> _mediaTypeSet;

    /// <summary>The allowed media types, compared byte-for-byte.</summary>
    public IReadOnlyList<string> MediaTypes { get; }

    /// <summary>Maximum bytes per file (for <c>file-download</c>, equals <c>maxBytes</c>).</summary>
    public long MaxFileBytes { get; }

    /// <summary>Maximum total bytes across all files of a call (for <c>file-download</c>, equals <c>maxBytes</c>).</summary>
    public long MaxTotalBytes { get; }

    /// <summary>Minimum number of files (always 1 for <c>file-download</c>).</summary>
    public int MinFiles { get; }

    /// <summary>Maximum number of files (always 1 for <c>file-download</c>).</summary>
    public int MaxFiles { get; }

    /// <summary>The download disposition (OT-CAT-069).</summary>
    public FileDisposition Disposition { get; }

    /// <summary>Whether <paramref name="mediaType"/> is listed in <see cref="MediaTypes"/> (exact byte-for-byte match).</summary>
    public bool AllowsMediaType(string mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        return _mediaTypeSet.Contains(mediaType);
    }

    /// <summary>Whether <paramref name="mediaType"/> is an active browser-executable type forbidden on <c>file-download</c> (OT-CAT-067).</summary>
    public static bool IsActiveMediaType(string mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        return ActiveMediaTypes.Contains(mediaType)
            || mediaType.EndsWith("+xml", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="fileName"/> satisfies OT-SES-113: 1 to 255 UTF-8 bytes, not <c>.</c> or <c>..</c>,
    /// and contains no <c>/</c>, no <c>\</c>, no control character (<c>Cc</c>), and no bidirectional control character.
    /// </summary>
    public static bool IsValidFileName(string fileName) => ValidateFileName(fileName) is null;

    /// <summary>
    /// Checks <paramref name="fileName"/> in the order of OT-SES-113 (length, forbidden character, reserved name)
    /// and returns the <see cref="ProblemCodes.FileDetail"/> code on refusal, or <see langword="null"/> when valid.
    /// </summary>
    internal static string? ValidateFileName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (Encoding.UTF8.GetByteCount(fileName) is < 1 or > 255)
        {
            return ProblemCodes.FileDetail.FileNameLength;
        }

        foreach (var ch in fileName)
        {
            if (ch is '/' or '\\' || char.IsControl(ch) || IsBidiControl(ch))
            {
                return ProblemCodes.FileDetail.FileNameCharacter;
            }
        }

        if (fileName is "." or "..")
        {
            return ProblemCodes.FileDetail.FileNameReserved;
        }

        return null;
    }

    private static bool IsBidiControl(char c) =>
        c
            is '\u061c'
                or '\u200e'
                or '\u200f'
                or (>= '\u202a' and <= '\u202e')
                or (>= '\u2066' and <= '\u2069');
}
