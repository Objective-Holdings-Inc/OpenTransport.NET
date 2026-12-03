using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The unary <c>v1/notes/get/{id}</c>. The session has already judged the <c>OPEN</c> (OT-SES-310 to 312).
/// A unary keeps the principal from <c>OPEN</c> across a refresh (OT-SES-253).
/// </summary>
internal sealed class NotesHandler : IOperationHandler
{
    /// <inheritdoc />
    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.Open.Parameters[0].Value is not SlotValue.UuidValue id)
        {
            await operation
                .WriteProblemAsync(ProblemCodes.InvalidData, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var text = id.Value.ToString("D");
        await operation
            .WriteMessageAsync(NoteText.Encode(text), cancellationToken)
            .ConfigureAwait(false);
        await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
