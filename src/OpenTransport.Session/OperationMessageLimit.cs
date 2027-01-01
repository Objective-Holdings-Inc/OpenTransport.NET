// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// The message limit of one operation stream, judged from the payload of its <c>OPEN</c> (OT-SES-950). A transport's
/// frame reader calls this when the <c>OPEN</c> has been read, before any byte after it is read from the wire: a file
/// operation's <c>MESSAGE</c> frames are held to <see cref="SessionOptions.FileMessageLimitBytes"/>, every other frame
/// keeps <see cref="SessionLimits.MessagePayload"/>. The session judges the same catalog entry when it resolves the
/// operation.
/// </summary>
internal static class OperationMessageLimit
{
    /// <summary>
    /// The message limit of the operation an <c>OPEN</c> payload names. An <c>OPEN</c> that does not decode, or names
    /// no operation of <paramref name="catalog"/>, keeps <see cref="SessionLimits.MessagePayload"/>: the session refuses
    /// it.
    /// </summary>
    internal static int Judge(
        SessionCodecKind codec,
        IOperationCatalog catalog,
        int fileMessageLimitBytes,
        ReadOnlySpan<byte> openPayload
    )
    {
        if (
            ProtocolCodec.ReadOpen(codec, openPayload, catalog, out var open) != WireReason.None
            || open is null
        )
        {
            return SessionLimits.MessagePayload;
        }

        return
            catalog.TryGet(open.Operation, out var operation)
            && operation is { Shape: CallShape.FileDownload or CallShape.FileUpload }
            ? fileMessageLimitBytes
            : SessionLimits.MessagePayload;
    }
}
