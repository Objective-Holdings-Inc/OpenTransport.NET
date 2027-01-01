// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>The operations the WebSocket loopback tests open.</summary>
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
            ["member"],
            problems: [404, 503]
        ),
        ["v1/items/audit"] = new("v1/items/audit", CallShape.Unary, [], ["admin"]),
        ["v1/items/remove/{id}"] = new(
            "v1/items/remove/{id}",
            CallShape.Unary,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["member"],
            problems: [404]
        ),
        ["v1/boards/open/{id}"] = new(
            "v1/boards/open/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.NullableUuid)],
            ["member"],
            "v1/boards",
            recordHub: true,
            problems: [403, 404, 409, 422]
        ),
        ["v1/items/client"] = new(
            "v1/items/client",
            CallShape.ClientChannel,
            [],
            ["member"],
            "v1/items"
        ),
        ["v1/items/notify"] = new("v1/items/notify", CallShape.Push, [], ["member"], "v1/items"),
        ["v1/alerts/client"] = new(
            "v1/alerts/client",
            CallShape.ClientChannel,
            [],
            ["admin"],
            "v1/alerts"
        ),
        ["v1/alerts/alert"] = new("v1/alerts/alert", CallShape.Push, [], ["admin"], "v1/alerts"),
        ["v1/items/chat/{id}"] = new(
            "v1/items/chat/{id}",
            CallShape.Duplex,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["member"],
            problems: [404]
        ),
        ["v1/items/watch/{id}"] = new(
            "v1/items/watch/{id}",
            CallShape.ServerStream,
            [new ParameterSlot("id", SlotKind.Uuid)],
            ["member"],
            problems: [404]
        ),
        ["v1/items/upload"] = new(
            "v1/items/upload",
            CallShape.ClientStream,
            [],
            ["member"],
            problems: [400, 413]
        ),
        ["v1/files/import"] = new(
            "v1/files/import",
            CallShape.FileUpload,
            [],
            ["member"],
            file: FileContract.ForUpload(
                ["application/octet-stream"],
                4 * 1024 * 1024,
                4 * 1024 * 1024
            )
        ),
        ["v1/public/announce"] = new("v1/public/announce", CallShape.Push, [], [], "v1/public"),
        ["v1/public/client"] = new(
            "v1/public/client",
            CallShape.ClientChannel,
            [],
            [],
            "v1/public"
        ),
        ["v1/public/feed"] = new("v1/public/feed", CallShape.ServerStream, [], null),
        ["v1/public/locked"] = new("v1/public/locked", CallShape.Unary, [], []),
        ["v1/public/submit"] = new("v1/public/submit", CallShape.Unary, [], null, problems: [413]),
        ["v1/public/welcome"] = new("v1/public/welcome", CallShape.Unary, [], null),
    };

    public string Version => "2.1";

    public bool TryGet(string key, out OperationDescriptor? operation) =>
        _operations.TryGetValue(key, out operation);
}
