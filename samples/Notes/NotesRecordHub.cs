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
internal sealed class NotesRecordHub : IRecordHub
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, string> _notes = [];

    /// <inheritdoc />
    public string OperationKey => NotesCatalog.Open;

    /// <inheritdoc />
    public ValueTask<RecordOpenResult> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        if (!principal.HoldsAny(NotesCatalog.Roles))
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
                    RecordOpenResult.Opened(created, NoteText.Encode("draft"))
                );
            }

            if (!_notes.TryGetValue(id.Value, out var text))
            {
                return new ValueTask<RecordOpenResult>(RecordOpenResult.NotFound());
            }

            return new ValueTask<RecordOpenResult>(
                RecordOpenResult.Opened(id.Value, NoteText.Encode(text))
            );
        }
    }

    /// <inheritdoc />
    public ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        ReadOnlyMemory<byte> message,
        SessionPrincipal principal,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        if (!principal.HoldsAny(NotesCatalog.Roles))
        {
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Fault(ProblemCodes.Forbidden)
            );
        }

        string text;
        try
        {
            text = NoteText.Decode(message.Span);
        }
        catch (InvalidOperationException)
        {
            return new ValueTask<RecordApplyResult>(
                RecordApplyResult.Fault(ProblemCodes.InvalidData)
            );
        }

        lock (_gate)
        {
            if (!_notes.ContainsKey(id))
            {
                return new ValueTask<RecordApplyResult>(
                    RecordApplyResult.Fault(ProblemCodes.InvalidData)
                );
            }

            _notes[id] = text;
        }

        return new ValueTask<RecordApplyResult>(RecordApplyResult.Snapshot(NoteText.Encode(text)));
    }

    /// <inheritdoc />
    public bool MayRead(Guid id, SessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        lock (_gate)
        {
            return _notes.ContainsKey(id) && principal.HoldsAny(NotesCatalog.Roles);
        }
    }
}
