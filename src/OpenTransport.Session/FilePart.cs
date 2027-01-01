// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// A protocol <c>FilePart</c> union value carried in a <c>MESSAGE</c> frame of a <c>file-download</c> or
/// <c>file-upload</c> operation (spec/session.md OT-SES-113).
/// </summary>
[SuppressMessage(
    "Design",
    "CA1034:Nested types should not be visible",
    Justification = "A closed union: the cases are nested in FilePart, the approved shape (OT-SES-113)."
)]
public abstract record FilePart
{
    private FilePart() { }

    /// <summary>Case <c>chunk</c> (tag 0): a non-empty slice of file bytes.</summary>
    /// <param name="Data">The file bytes; MUST NOT be empty on the wire (OT-SES-113, OT-SES-325).</param>
    public sealed record Chunk(ReadOnlyMemory<byte> Data) : FilePart;

    /// <summary>Case <c>head</c> (tag 1): the metadata introducing one file.</summary>
    /// <param name="ContentLength">Total byte length of the file when known, or <see langword="null"/>.</param>
    /// <param name="ContentType">Declared media type from the operation's <c>file.mediaTypes</c>.</param>
    /// <param name="FileName">Optional file name (1 to 255 UTF-8 bytes, no separators, controls, or bidi controls).</param>
    public sealed record Head(long? ContentLength, string ContentType, string? FileName) : FilePart
    {
        /// <summary>Validates that <c>ContentType</c> is non-null.</summary>
        public string ContentType { get; init; } =
            ContentType ?? throw new ArgumentNullException(nameof(ContentType));
    }
}
