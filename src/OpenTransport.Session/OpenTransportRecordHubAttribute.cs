using System;

namespace OpenTransport.Session;

/// <summary>
/// Marks a hub class as a record hub with a record type and a distinct patch type (OT-CAT-080).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class OpenTransportRecordHubAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportRecordHubAttribute"/>.</summary>
    /// <param name="recordType">The concrete record contract type whose root ancestor declares <c>id</c> of type <c>uuid</c>.</param>
    /// <param name="patchType">The distinct concrete patch contract type for partial updates.</param>
    public OpenTransportRecordHubAttribute(Type recordType, Type patchType)
    {
        RecordType = recordType;
        PatchType = patchType;
    }

    /// <summary>The record contract type.</summary>
    public Type RecordType { get; }

    /// <summary>The partial-update patch contract type.</summary>
    public Type PatchType { get; }
}
