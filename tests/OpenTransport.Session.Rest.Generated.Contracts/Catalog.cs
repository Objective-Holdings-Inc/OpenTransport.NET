// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace Acme.Uploads;

[DataContract]
public sealed record Receipt
{
    [DataMember]
    public required long Total { get; init; }

    [DataMember]
    public required string Names { get; init; }
}

[DataContract]
public sealed record Note
{
    [DataMember]
    public required string Title { get; init; }
}

[OpenTransportService("files", "v1/files", "files/.well-known/files", Roles = ["member"])]
public sealed class FilesService { }

// One file, no request: the raw form (OT-SES-815).
[OpenTransportEndpoint(
    typeof(FilesService),
    "RawUpload",
    "raw",
    Method = OpenTransportMethod.Post,
    Transports = OpenTransportTransports.All
)]
[OpenTransportFile("text/plain", MaxFileBytes = 1024, MaxTotalBytes = 1024)]
public sealed class RawUploadEndpoint
{
    private readonly int _bufferSize = 4096;

    public async ValueTask<Receipt> HandleAsync(
        TransferFile file,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(file);
        var total = await CountAsync(file, _bufferSize, cancellationToken).ConfigureAwait(false);
        return new Receipt { Total = total, Names = file.FileName ?? string.Empty };
    }

    internal static async ValueTask<long> CountAsync(
        TransferFile file,
        int bufferSize,
        CancellationToken cancellationToken
    )
    {
        var buffer = new byte[bufferSize];
        long total = 0;
        int read;
        while (
            (read = await file.Stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false))
            > 0
        )
        {
            total += read;
        }

        return total;
    }
}

// A request and up to two files: the multipart form (OT-SES-816), with the part name files.
[OpenTransportEndpoint(
    typeof(FilesService),
    "MultiUpload",
    "multi",
    Method = OpenTransportMethod.Post,
    Transports = OpenTransportTransports.All
)]
[OpenTransportFile("text/plain", MaxFileBytes = 1024, MaxTotalBytes = 4096, MaxFiles = 2)]
public sealed class MultiUploadEndpoint
{
    private readonly int _bufferSize = 4096;

    public async ValueTask<Receipt> HandleAsync(
        Note request,
        IAsyncEnumerable<TransferFile> files,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(files);
        var names = new List<string>();
        long total = 0;
        await foreach (var file in files.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            total += await RawUploadEndpoint
                .CountAsync(file, _bufferSize, cancellationToken)
                .ConfigureAwait(false);
            names.Add(file.FileName ?? string.Empty);
        }

        return new Receipt { Total = total, Names = request.Title + "|" + string.Join(",", names) };
    }
}
