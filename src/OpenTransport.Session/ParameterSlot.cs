// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>One operation parameter: its catalog name and kind, in catalog order (OT-CAT-062).</summary>
public sealed class ParameterSlot
{
    /// <summary>Builds a slot.</summary>
    /// <param name="name">The wire name.</param>
    /// <param name="kind">The kind.</param>
    public ParameterSlot(string name, SlotKind kind)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        Kind = kind;
    }

    /// <summary>The wire name.</summary>
    public string Name { get; }

    /// <summary>The kind.</summary>
    public SlotKind Kind { get; }
}
