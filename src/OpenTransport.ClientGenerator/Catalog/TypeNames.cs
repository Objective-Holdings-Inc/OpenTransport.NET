// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// The parts of the name that identifies a declared type (OT-CAT-097): in format 1.1 the qualified name
/// <c>&lt;namespace&gt;.&lt;name&gt;</c>, in format 1.0 the name alone.
/// </summary>
internal static class TypeNames
{
    /// <summary>The name without its namespace.</summary>
    public static string Simple(string name) => name[(name.LastIndexOf('.') + 1)..];

    /// <summary>The namespace; empty for a name of format 1.0.</summary>
    public static string Namespace(string name) => name[..Math.Max(0, name.LastIndexOf('.'))];
}
