// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using OpenTransport.Session;
using OpenTransport.Session.WebSocket;

// Roots the binding for Native AOT. A bad target throws before any socket is opened, and a
// null validator throws before a session is accepted. Exit 0 means those entry points were linked.
var options = new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false };

try
{
    var builder = WebApplication.CreateBuilder();
    var app = builder.Build();
    _ = app.MapOpenTransportWebSocket(
        "desk",
        [],
        new OpenTransport.Session.SessionOptions(),
        null!,
        null!,
        maxSessions: 1
    );
    return 1;
}
catch (ArgumentNullException)
{
    // The host entry point is in the binary.
}

try
{
    await WebSocketSessionConnector
        .ConnectAsync(
            new Uri("http://127.0.0.1/desk-ws"),
            options,
            static (_, _) => new ValueTask<string>("member"),
            ["opentransport.1.msgpack"]
        )
        .ConfigureAwait(false);
    return 1;
}
catch (InvalidOperationException)
{
    return 0;
}
