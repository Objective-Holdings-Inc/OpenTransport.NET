// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// One record hub. The session frames the snapshot and the later whole-record messages (OT-SES-700,
/// OT-SES-701). A refresh re-judges the open stream with <see cref="MayRead"/> (OT-SES-253).
/// </summary>
internal sealed class NotesStore : NotesRecordHub
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, string> _notes = [];

    /// <inheritdoc />
    public override ValueTask<RecordOpenResult> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        if (!principal.HoldsAny(NotesHost.Roles))
        {
            return new ValueTask<RecordOpenResult>(RecordOpenResult.Forbidden());
        }

        lock (_gate)
        {
            if (id is null)
            {
                var created = Guid.NewGuid();
                _notes[created] = "draft";
                return new ValueTask<RecordOpenResult>(
                    RecordOpenResult.Opened(
                        created,
                        Encode(new Note { Id = created, Text = "draft" }, codec)
                    )
                );
            }

            if (!_notes.TryGetValue(id.Value, out var text))
            {
                return new ValueTask<RecordOpenResult>(RecordOpenResult.NotFound());
            }

            return new ValueTask<RecordOpenResult>(
                RecordOpenResult.Opened(
                    id.Value,
                    Encode(new Note { Id = id.Value, Text = text }, codec)
                )
            );
        }
    }

    /// <inheritdoc />
    public override ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        NotePatch patch,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(patch);
        _ = cancellationToken;
        if (!principal.HoldsAny(NotesHost.Roles))
        {
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Fault(ProblemCodes.Forbidden)
            );
        }

        lock (_gate)
        {
            if (!_notes.ContainsKey(id))
            {
                return new ValueTask<RecordApplyResult>(
                    RecordApplyResult.Gone(ReadOnlyMemory<byte>.Empty)
                );
            }

            _notes[id] = patch.Text;
        }

        return new ValueTask<RecordApplyResult>(
            RecordApplyResult.Snapshot(Encode(new Note { Id = id, Text = patch.Text }, codec))
        );
    }

    /// <inheritdoc />
    public override bool MayRead(Guid id, SessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        lock (_gate)
        {
            return _notes.ContainsKey(id) && principal.HoldsAny(NotesHost.Roles);
        }
    }
}
