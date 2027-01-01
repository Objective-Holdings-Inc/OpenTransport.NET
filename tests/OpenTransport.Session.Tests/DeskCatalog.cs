// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;

namespace OpenTransport.Session.Tests;

/// <summary>The operations of <c>conformance/scenarios/session.catalog.json</c> this slice opens.</summary>
internal sealed class DeskCatalog : IOperationCatalog
{
    private readonly Dictionary<string, OperationDescriptor> _operations;

    internal DeskCatalog()
    {
        _operations = new Dictionary<string, OperationDescriptor>(System.StringComparer.Ordinal)
        {
            ["v1/items/get/{id}"] = Op(
                "v1/items/get/{id}",
                CallShape.Unary,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404, 503]
            ),
            ["v1/items/at/{index}/{day}"] = Op(
                "v1/items/at/{index}/{day}",
                CallShape.Unary,
                [
                    new ParameterSlot("index", SlotKind.Int32),
                    new ParameterSlot("day", SlotKind.Date),
                ],
                ["member"],
                problems: [404]
            ),
            ["v1/items/audit"] = Op("v1/items/audit", CallShape.Unary, [], ["admin"]),
            ["v1/items"] = Op(
                "v1/items",
                CallShape.Unary,
                [],
                ["member"],
                problems: [400, 409, 422]
            ),
            ["v1/items/client"] = Op(
                "v1/items/client",
                CallShape.ClientChannel,
                [],
                ["member"],
                "v1/items"
            ),
            ["v1/items/watch/{id}"] = Op(
                "v1/items/watch/{id}",
                CallShape.ServerStream,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404]
            ),
            ["v1/items/chat/{id}"] = Op(
                "v1/items/chat/{id}",
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404]
            ),
            ["v1/items/notify"] = Op("v1/items/notify", CallShape.Push, [], ["member"], "v1/items"),
            ["v1/items/remove/{id}"] = Op(
                "v1/items/remove/{id}",
                CallShape.Unary,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404]
            ),
            ["v1/items/upload"] = Op(
                "v1/items/upload",
                CallShape.ClientStream,
                [],
                ["member"],
                problems: [400, 413]
            ),
            ["v1/items/file/{id}"] = new OperationDescriptor(
                "v1/items/file/{id}",
                CallShape.FileDownload,
                [new ParameterSlot("id", SlotKind.Uuid)],
                ["member"],
                problems: [404],
                file: FileContract.ForDownload(["application/octet-stream"], maxBytes: 1_024)
            ),
            ["v1/alerts/client"] = Op(
                "v1/alerts/client",
                CallShape.ClientChannel,
                [],
                ["admin"],
                "v1/alerts"
            ),
            ["v1/alerts/alert"] = Op("v1/alerts/alert", CallShape.Push, [], ["admin"], "v1/alerts"),
            ["v1/alerts/raise"] = Op("v1/alerts/raise", CallShape.Unary, [], ["admin"]),
            ["v1/alerts/watch"] = Op("v1/alerts/watch", CallShape.ServerStream, [], ["admin"]),
            ["v1/boards/open/{id}"] = Op(
                "v1/boards/open/{id}",
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.NullableUuid)],
                ["member"],
                "v1/boards",
                recordHub: true,
                problems: [403, 404, 409, 422]
            ),
            ["v1/local/collect"] = Op("v1/local/collect", CallShape.ClientStream, [], ["member"]),
            ["v1/local/follow"] = Op("v1/local/follow", CallShape.ServerStream, [], ["member"]),
            ["v1/local/latest"] = Op("v1/local/latest", CallShape.Unary, [], ["member"]),
            ["v1/lounge/feed"] = Op("v1/lounge/feed", CallShape.ServerStream, [], null),
            ["v1/lounge/hello"] = Op("v1/lounge/hello", CallShape.Unary, [], null),
            ["v1/lounge/members"] = Op("v1/lounge/members", CallShape.Unary, [], ["member"]),
            ["v1/lounge/talk"] = Op("v1/lounge/talk", CallShape.Duplex, [], null),
            ["v1/echo"] = Op("v1/echo", CallShape.Unary, [], ["member"]),
            ["v1/public/announce"] = Op("v1/public/announce", CallShape.Push, [], [], "v1/public"),
            ["v1/public/client"] = Op(
                "v1/public/client",
                CallShape.ClientChannel,
                [],
                [],
                "v1/public"
            ),
            ["v1/public/feed"] = Op("v1/public/feed", CallShape.ServerStream, [], null),
            ["v1/public/locked"] = Op("v1/public/locked", CallShape.Unary, [], []),
            ["v1/public/submit"] = Op(
                "v1/public/submit",
                CallShape.Unary,
                [],
                null,
                problems: [413]
            ),
            ["v1/public/welcome"] = Op("v1/public/welcome", CallShape.Unary, [], null),
            ["v1/public/lobby/watch"] = Op(
                "v1/public/lobby/watch",
                CallShape.ServerStream,
                [],
                null
            ),
            ["v1/public/lobby/upload"] = Op(
                "v1/public/lobby/upload",
                CallShape.ClientStream,
                [],
                null
            ),
            ["v1/public/lobby/chat"] = Op("v1/public/lobby/chat", CallShape.Duplex, [], null),
        };
    }

    public string Version => "2.1";

    public bool TryGet(string key, out OperationDescriptor? operation) =>
        _operations.TryGetValue(key, out operation);

    private static OperationDescriptor Op(
        string key,
        CallShape shape,
        ParameterSlot[] parameters,
        string[]? roles,
        string? hubKey = null,
        bool recordHub = false,
        int[]? problems = null
    ) => new(key, shape, parameters, roles, hubKey, recordHub, problems);
}
