// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>The parameter kinds this slice reads on <c>OPEN</c> (OT-SES-110, OT-CAT-062).</summary>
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

    /// <summary>A boolean.</summary>
    Boolean = 5,

    /// <summary>An int8.</summary>
    Int8 = 6,

    /// <summary>An int16.</summary>
    Int16 = 7,

    /// <summary>An int64.</summary>
    Int64 = 8,

    /// <summary>An int128.</summary>
    Int128 = 9,

    /// <summary>A uint8.</summary>
    UInt8 = 10,

    /// <summary>A uint16.</summary>
    UInt16 = 11,

    /// <summary>A uint32.</summary>
    UInt32 = 12,

    /// <summary>A uint64.</summary>
    UInt64 = 13,

    /// <summary>A uint128.</summary>
    UInt128 = 14,

    /// <summary>A time of day.</summary>
    Time = 15,

    /// <summary>A date and time with offset.</summary>
    DateTime = 16,
}
