using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>The parameter kinds this slice reads on <c>OPEN</c> (OT-SES-110).</summary>
[SuppressMessage(
    "Naming",
    "CA1720:Identifier contains type name",
    Justification = "Member names match the catalog slot kinds (OT-SES-110)."
)]
public enum SlotKind
{
    /// <summary>A uuid.</summary>
    Uuid = 0,

    /// <summary>A nullable uuid (record hub <c>Open</c>).</summary>
    NullableUuid = 1,

    /// <summary>An int32.</summary>
    [SuppressMessage(
        "Naming",
        "CA1720:Identifier contains type name",
        Justification = "The catalog slot kind is int32 (OT-SES-110)."
    )]
    Int32 = 2,

    /// <summary>A date.</summary>
    Date = 3,

    /// <summary>A string.</summary>
    [SuppressMessage(
        "Naming",
        "CA1720:Identifier contains type name",
        Justification = "The catalog slot kind is string (OT-SES-110)."
    )]
    String = 4,
}
