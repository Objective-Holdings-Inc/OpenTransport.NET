// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// Declares the file transfer contract for a <c>file-download</c> or <c>file-upload</c> endpoint or hub
/// operation (spec/catalog.md OT-CAT-065 to 069).
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Method,
    Inherited = false,
    AllowMultiple = false
)]
public sealed class OpenTransportFileAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportFileAttribute"/>.</summary>
    /// <param name="mediaTypes">Allowed media types (lower-case <c>type/subtype</c>, no parameters or wildcards, OT-CAT-067).</param>
    public OpenTransportFileAttribute(params string[] mediaTypes)
    {
        MediaTypes = mediaTypes ?? throw new ArgumentNullException(nameof(mediaTypes));
    }

    /// <summary>Allowed media types (OT-CAT-067).</summary>
    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "C# attribute constructor/named parameters only permit single-dimensional arrays."
    )]
    public string[] MediaTypes { get; }

    /// <summary>Maximum byte count for a <c>file-download</c> (OT-CAT-065, OT-CAT-068).</summary>
    public long MaxBytes { get; set; }

    /// <summary>Download disposition for a <c>file-download</c> (OT-CAT-069). Defaults to <see cref="FileDisposition.Attachment"/>.</summary>
    public FileDisposition Disposition { get; set; } = FileDisposition.Attachment;

    /// <summary>Maximum byte count per file for a <c>file-upload</c> (OT-CAT-066, OT-CAT-068).</summary>
    public long MaxFileBytes { get; set; }

    /// <summary>Maximum total byte count across all files of a <c>file-upload</c> (OT-CAT-066, OT-CAT-068).</summary>
    public long MaxTotalBytes { get; set; }

    /// <summary>Minimum number of files for a <c>file-upload</c> (OT-CAT-068). Defaults to 1.</summary>
    public int MinFiles { get; set; } = 1;

    /// <summary>Maximum number of files for a <c>file-upload</c> (OT-CAT-068). Defaults to 1.</summary>
    public int MaxFiles { get; set; } = 1;
}
