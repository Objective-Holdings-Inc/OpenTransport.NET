// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>The <c>Open</c> protocol object: the operation key and its parameters (OT-SES-300, OT-SES-110).</summary>
public sealed class Open
{
    /// <summary>Builds an open.</summary>
    /// <param name="operation">The operation key, compared byte for byte (OT-SES-301).</param>
    /// <param name="parameters">The parameter values in catalog order.</param>
    public Open(string operation, IReadOnlyList<OpenParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(parameters);
        Operation = operation;
        Parameters = parameters;
    }

    /// <summary>The operation key.</summary>
    public string Operation { get; }

    /// <summary>The parameter values in catalog order.</summary>
    public IReadOnlyList<OpenParameter> Parameters { get; }
}

/// <summary>One named parameter of an <c>OPEN</c>.</summary>
public sealed class OpenParameter
{
    /// <summary>Builds a parameter.</summary>
    /// <param name="name">The catalog name.</param>
    /// <param name="value">The value.</param>
    public OpenParameter(string name, SlotValue value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        Name = name;
        Value = value;
    }

    /// <summary>The catalog name.</summary>
    public string Name { get; }

    /// <summary>The value.</summary>
    public SlotValue Value { get; }
}
