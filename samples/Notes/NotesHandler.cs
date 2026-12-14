// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The unary <c>v1/notes/get/{id}</c>. The session has already judged the <c>OPEN</c> (OT-SES-310 to 312).
/// A unary keeps the principal from <c>OPEN</c> across a refresh (OT-SES-253).
/// </summary>
internal sealed class NotesHandler : NotesHub
{
    /// <inheritdoc />
    public override Task<Note> GetAsync(
        Guid id,
        OperationCall call,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(call);
        _ = cancellationToken;
        return Task.FromResult(new Note { Id = id, Text = id.ToString("D") });
    }
}
