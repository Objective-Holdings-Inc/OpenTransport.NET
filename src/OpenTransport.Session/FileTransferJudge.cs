// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>
/// Pure state machine enforcing OT-SES-325 (upload judging) and OT-SES-327 (download judging) without overflow.
/// Every check returns <see langword="null"/> when accepted or the exact protocol <see cref="Problem"/> to answer.
/// </summary>
public sealed class FileTransferJudge
{
    // Distinct from ProblemCodes.PayloadTooLarge so OperationCall.WriteProblemAsync sends
    // STOP_SENDING cancel (file byte-limit refusal) rather than too-large (oversized frame header).
    private static readonly Problem FileTooLargeProblem = ProblemCodes.Create(
        413,
        "payload-too-large",
        ProblemCodes.FileDetail.FileTooLarge
    );

    private static readonly Problem FilesTooLargeProblem = ProblemCodes.Create(
        413,
        "payload-too-large",
        ProblemCodes.FileDetail.FilesTooLarge
    );

    private readonly FileContract _contract;
    private readonly bool _isDownload;
    private int _fileCount;
    private bool _inFile;
    private long? _expectedFileLength;
    private long _currentFileBytes;
    private long _totalBytes;

    /// <summary>Creates a judge for the given operation contract.</summary>
    /// <param name="contract">The operation's <see cref="FileContract"/>.</param>
    /// <param name="isDownload"><see langword="true"/> for a <c>file-download</c> (exactly one file); <see langword="false"/> for a <c>file-upload</c>.</param>
    public FileTransferJudge(FileContract contract, bool isDownload)
    {
        ArgumentNullException.ThrowIfNull(contract);
        _contract = contract;
        _isDownload = isDownload;
    }

    /// <summary>Number of files started so far.</summary>
    public int FileCount => _fileCount;

    /// <summary>Total bytes accepted across all files so far.</summary>
    public long TotalBytes => _totalBytes;

    /// <summary>Judges the next <see cref="FilePart"/> in order.</summary>
    public Problem? OnPart(FilePart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return part switch
        {
            FilePart.Head head => OnHead(head),
            FilePart.Chunk chunk => OnChunk(chunk),
            _ => ProblemCodes.Create(400, "invalid-data", "wrong-type"),
        };
    }

    /// <summary>Judges a <see cref="FilePart.Head"/> frame (OT-SES-325 row order).</summary>
    public Problem? OnHead(FilePart.Head head)
    {
        ArgumentNullException.ThrowIfNull(head);

        // Previous file ended short of its declared contentLength.
        if (_inFile && _expectedFileLength is { } prevExpected && _currentFileBytes < prevExpected)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.FileTooShort);
        }

        // File count check (a download always allows at most 1 file).
        var maxFiles = _isDownload ? 1 : _contract.MaxFiles;
        if (_fileCount >= maxFiles)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.TooManyFiles);
        }

        if (!_contract.AllowsMediaType(head.ContentType))
        {
            return ProblemCodes.UnsupportedMediaType;
        }

        if (
            head.FileName is { } fileName
            && FileContract.ValidateFileName(fileName) is { } nameFault
        )
        {
            return ProblemCodes.Create(400, "invalid-data", nameFault);
        }

        if (head.ContentLength is { } declared)
        {
            if (declared < 0)
            {
                return ProblemCodes.Create(
                    400,
                    "invalid-data",
                    ProblemCodes.FileDetail.NegativeLength
                );
            }

            if (declared > _contract.MaxFileBytes)
            {
                return FileTooLargeProblem;
            }

            if (declared > _contract.MaxTotalBytes - _totalBytes)
            {
                return FilesTooLargeProblem;
            }
        }

        _fileCount++;
        _inFile = true;
        _expectedFileLength = head.ContentLength;
        _currentFileBytes = 0;
        return null;
    }

    /// <summary>Judges a <see cref="FilePart.Chunk"/> frame (OT-SES-325).</summary>
    public Problem? OnChunk(FilePart.Chunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (!_inFile)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.DataBeforeHead);
        }

        var len = chunk.Data.Length;
        if (len == 0)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.EmptyData);
        }

        if (_expectedFileLength is { } expected && len > expected - _currentFileBytes)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.FileTooLong);
        }

        if (len > _contract.MaxFileBytes - _currentFileBytes)
        {
            return FileTooLargeProblem;
        }

        if (len > _contract.MaxTotalBytes - _totalBytes)
        {
            return FilesTooLargeProblem;
        }

        _currentFileBytes += len;
        _totalBytes += len;
        return null;
    }

    /// <summary>Judges the <c>END</c> of the file sequence (OT-SES-325, OT-SES-327).</summary>
    public Problem? OnEnd()
    {
        if (_inFile && _expectedFileLength is { } expected && _currentFileBytes < expected)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.FileTooShort);
        }

        var minFiles = _isDownload ? 1 : _contract.MinFiles;
        if (_fileCount < minFiles)
        {
            return ProblemCodes.Create(400, "invalid-data", ProblemCodes.FileDetail.TooFewFiles);
        }

        return null;
    }
}
