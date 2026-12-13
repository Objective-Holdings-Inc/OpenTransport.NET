// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using OpenTransport.Session;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>The operations the loopback tests open.</summary>
internal sealed class DeskCatalog : IOperationCatalog
{
    private readonly Dictionary<string, OperationDescriptor> _operations = new(
        System.StringComparer.Ordinal
    )
    {
        ["v1/items/get/{id}"] = new(
            "v1/items/get/{id}",
            CallShape.Unary,
            [new ParameterSlot("id", SlotKind.Uuid)],
            []
        ),
        ["v1/boards/open/{id}"] = new(
            "v1/boards/open/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.NullableUuid)],
            ["member"],
            "v1/boards",
            recordHub: true
        ),
        ["v1/items/watch"] = new("v1/items/watch", CallShape.ServerStream, [], []),
        ["v1/items/upload"] = new("v1/items/upload", CallShape.ClientStream, [], []),
        ["v1/public/welcome"] = new("v1/public/welcome", CallShape.Unary, [], [], anonymous: true),
        ["v1/items/sync"] = new("v1/items/sync", CallShape.Duplex, [], []),
        ["v1/items/client"] = new("v1/items/client", CallShape.ClientChannel, [], [], "v1/items"),
        ["v1/items/notify"] = new("v1/items/notify", CallShape.Push, [], [], "v1/items"),
    };

    public string Version => "2.1";

    public bool TryGet(string key, out OperationDescriptor? operation) =>
        _operations.TryGetValue(key, out operation);
}
