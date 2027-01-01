// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>One operation or client channel of the session's service, as the catalog describes it.</summary>
public sealed class OperationDescriptor
{
    /// <summary>Builds a descriptor.</summary>
    /// <param name="key">The composed path.</param>
    /// <param name="shape">The shape.</param>
    /// <param name="parameters">The parameters in catalog order.</param>
    /// <param name="roles">
    /// The effective <c>security.roles</c>: <see langword="null"/> means anonymous (no authentication or role gate;
    /// never a client channel, a <c>push</c>, or a record hub's <c>Open</c>, OT-CAT-120), empty means fail-closed
    /// deny-all (401 unauthenticated, 403 forbidden), and non-empty requires an authenticated principal holding at
    /// least one listed role (OT-SES-312, OT-SES-316).
    /// </param>
    /// <param name="hubKey">The hub path of a client channel, a <c>push</c>, or a record <c>Open</c>.</param>
    /// <param name="recordHub"><see langword="true"/> when this descriptor is a record hub's <c>Open</c> (OT-SES-700).</param>
    /// <param name="problems">The operation's catalog <c>problems</c> statuses (OT-CAT-063, OT-SES-410).</param>
    /// <param name="file">The file transfer contract for <see cref="CallShape.FileDownload"/> or <see cref="CallShape.FileUpload"/> (OT-CAT-065 to 069).</param>
    public OperationDescriptor(
        string key,
        CallShape shape,
        IReadOnlyList<ParameterSlot> parameters,
        IReadOnlyList<string>? roles,
        string? hubKey = null,
        bool recordHub = false,
        IReadOnlyList<int>? problems = null,
        FileContract? file = null
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(parameters);
        if (shape == CallShape.ClientChannel && string.IsNullOrEmpty(hubKey))
        {
            throw new ArgumentException("A client channel names its hub.", nameof(hubKey));
        }

        if (shape == CallShape.Push && string.IsNullOrEmpty(hubKey))
        {
            throw new ArgumentException("A push operation names its hub.", nameof(hubKey));
        }

        if (recordHub && shape != CallShape.Duplex)
        {
            throw new ArgumentException("A record hub Open is duplex.", nameof(recordHub));
        }

        if (recordHub && !(parameters.Count == 1 && parameters[0].Kind == SlotKind.NullableUuid))
        {
            throw new ArgumentException(
                "A record hub Open takes the id of the record, a nullable uuid, and nothing else (spec/session.md section 9).",
                nameof(parameters)
            );
        }

        if (roles is null && (shape is CallShape.ClientChannel or CallShape.Push || recordHub))
        {
            throw new ArgumentException(
                "A client channel, a push and a record hub Open are never anonymous (OT-CAT-120).",
                nameof(roles)
            );
        }

        var isFileShape = shape is CallShape.FileDownload or CallShape.FileUpload;
        if (isFileShape && file is null)
        {
            throw new ArgumentException(
                "A file-download or file-upload operation requires a FileContract (OT-CAT-065, OT-CAT-066).",
                nameof(file)
            );
        }

        if (!isFileShape && file is not null)
        {
            throw new ArgumentException(
                "Only file-download and file-upload operations may carry a FileContract (OT-CAT-065, OT-CAT-066).",
                nameof(file)
            );
        }

        if (shape == CallShape.FileDownload && file is { } download)
        {
            foreach (var mediaType in download.MediaTypes)
            {
                if (FileContract.IsActiveMediaType(mediaType))
                {
                    throw new ArgumentException(
                        $"A file-download operation must not allow active media type '{mediaType}' (OT-CAT-067).",
                        nameof(file)
                    );
                }
            }
        }

        Key = key;
        Shape = shape;
        Parameters = parameters;
        if (roles is null)
        {
            Roles = null;
        }
        else
        {
            var copied = new string[roles.Count];
            for (var i = 0; i < copied.Length; i++)
            {
                copied[i] = roles[i];
            }

            Roles = Array.AsReadOnly(copied);
        }

        HubKey = hubKey;
        IsRecordHub = recordHub;
        Problems = problems ?? [];
        File = file;
    }

    /// <summary>The composed path.</summary>
    public string Key { get; }

    /// <summary>The shape.</summary>
    public CallShape Shape { get; }

    /// <summary>The parameters in catalog order.</summary>
    public IReadOnlyList<ParameterSlot> Parameters { get; }

    /// <summary>The effective roles; <see langword="null"/> means anonymous and empty means deny-all (OT-SES-312, OT-SES-316).</summary>
    public IReadOnlyList<string>? Roles { get; }

    /// <summary>The hub path, when this operation belongs to a hub.</summary>
    public string? HubKey { get; }

    /// <summary>Whether this is a record hub's <c>Open</c> (OT-SES-700).</summary>
    public bool IsRecordHub { get; }

    /// <summary>The catalog <c>problems</c> statuses this operation may raise (OT-SES-410).</summary>
    public IReadOnlyList<int> Problems { get; }

    /// <summary>The file transfer contract for <see cref="CallShape.FileDownload"/> or <see cref="CallShape.FileUpload"/> (OT-CAT-065 to 069).</summary>
    public FileContract? File { get; }

    /// <summary>Whether this stream lives on across a refresh and must be re-judged (OT-SES-253).</summary>
    public bool IsLongLived =>
        Shape
            is CallShape.ServerStream
                or CallShape.Duplex
                or CallShape.ClientChannel
                or CallShape.FileDownload;
}

/// <summary>The operations of one service mount.</summary>
public interface IOperationCatalog
{
    /// <summary>The catalog <c>info.version</c> the server writes in <c>HELLO</c>.</summary>
    string Version { get; }

    /// <summary>Looks up an operation key byte for byte (OT-SES-301).</summary>
    /// <param name="key">The key.</param>
    /// <param name="operation">The descriptor when found.</param>
    /// <returns><see langword="true"/> when the key names an operation of this service.</returns>
    bool TryGet(string key, out OperationDescriptor? operation);
}
