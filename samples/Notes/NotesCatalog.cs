using System;
using System.Collections.Generic;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The operations one notes mount exposes. Keys are compared byte for byte (OT-SES-301).
/// </summary>
internal sealed class NotesCatalog : IOperationCatalog
{
    /// <summary>Catalog <c>info.version</c> written in <c>HELLO</c> (OT-SES-210).</summary>
    public const string Version = "1.0";

    /// <summary>Unary get. The parameter is the note id.</summary>
    public const string Get = "v1/notes/get/{id}";

    /// <summary>Record <c>Open</c>. A null id creates a note (OT-SES-700).</summary>
    public const string Open = "v1/notes/open/{id}";

    /// <summary>The hub path of the record and of the client channel.</summary>
    public const string Hub = "v1/notes";

    /// <summary>The client channel, <c>&lt;hub&gt;/client</c> (OT-SES-610).</summary>
    public const string Client = "v1/notes/client";

    /// <summary>The one <c>push</c> of <see cref="Hub"/> (OT-SES-611).</summary>
    public const string Changed = "v1/notes/changed";

    /// <summary>The role every operation on this mount requires (OT-SES-312).</summary>
    public const string Role = "reader";

    /// <summary>The role list passed to the catalog and to <see cref="SessionPrincipal.HoldsAny"/>.</summary>
    public static IReadOnlyList<string> Roles { get; } = [Role];

    private readonly Dictionary<string, OperationDescriptor> _operations = new(
        StringComparer.Ordinal
    )
    {
        [Get] = new(Get, CallShape.Unary, [new ParameterSlot("id", SlotKind.Uuid)], Roles),
        [Open] = new(
            Open,
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.NullableUuid)],
            Roles,
            Hub,
            recordHub: true
        ),
        [Client] = new(Client, CallShape.ClientChannel, [], Roles, Hub),
        [Changed] = new(Changed, CallShape.Push, [], Roles, Hub),
    };

    /// <inheritdoc />
    string IOperationCatalog.Version => Version;

    /// <inheritdoc />
    public bool TryGet(string key, out OperationDescriptor? operation) =>
        _operations.TryGetValue(key, out operation);
}
