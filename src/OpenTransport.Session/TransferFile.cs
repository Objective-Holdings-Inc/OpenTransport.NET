// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// One file of a <c>file-download</c> result or a <c>file-upload</c> request (spec/session.md OT-SES-323, OT-SES-324).
/// </summary>
/// <remarks>
/// <para>
/// A handler that returns a <see cref="TransferFile"/> of a download gives its <see cref="Stream"/> to the library, which
/// reads it and disposes the file on every path. A handler that receives uploaded files gets streams the library closes
/// when the call ends. A caller that sends a file keeps its own stream: the library reads it to the end and does not
/// dispose it.
/// </para>
/// <para>
/// <see cref="Stream.Length"/> is available only when the sender declared the size of the file; otherwise it throws
/// <see cref="NotSupportedException"/>. Synchronous reads are not supported; use <see cref="Stream.ReadAsync(byte[], int, int, System.Threading.CancellationToken)"/>.
/// </para>
/// </remarks>
public sealed class TransferFile : IAsyncDisposable
{
    private int _disposed;

    /// <summary>Creates a file to send or to answer with.</summary>
    /// <param name="stream">The file content. Its length is sent when the stream reports one.</param>
    /// <param name="contentType">The media type, from the operation's <c>file.mediaTypes</c>.</param>
    /// <param name="fileName">An optional file name satisfying OT-SES-113.</param>
    public TransferFile(Stream stream, string contentType, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(contentType);
        Stream = stream;
        ContentType = contentType;
        FileName = fileName;
    }

    /// <summary>The file content.</summary>
    public Stream Stream { get; }

    /// <summary>The media type of the file.</summary>
    public string ContentType { get; }

    /// <summary>The optional file name.</summary>
    public string? FileName { get; }

    /// <summary>Closes the file content.</summary>
    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0
            ? Stream.DisposeAsync()
            : ValueTask.CompletedTask;
}
