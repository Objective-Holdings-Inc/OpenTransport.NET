// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The <c>Push</c> protocol object: a server-to-client call on a client channel (OT-SES-611).</summary>
public sealed class Push
{
    /// <summary>Builds a push whose value payload is already encoded in the session codec.</summary>
    /// <param name="operation">The key of a <c>push</c> operation.</param>
    /// <param name="valuePayload">The encoded <c>response</c> value.</param>
    public Push(string operation, ReadOnlyMemory<byte> valuePayload)
    {
        ArgumentNullException.ThrowIfNull(operation);
        Operation = operation;
        ValuePayload = valuePayload;
    }

    /// <summary>The key of the <c>push</c> operation.</summary>
    public string Operation { get; }

    /// <summary>The encoded value.</summary>
    public ReadOnlyMemory<byte> ValuePayload { get; }
}
