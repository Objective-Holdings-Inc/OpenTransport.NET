// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

// Roots the binding for Native AOT. A null listener and a null validator throw before any socket is bound,
// and a bad target throws before any connection. Exit 0 means those entry points were linked.
var options = new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false };

try
{
    _ = WebTransportSessionHost.Start(
        null!,
        "desk",
        [],
        new SessionOptions(),
        null!,
        null!,
        maxSessions: 1
    );
    _ = WebTransportSessionHost.Start(
        null!,
        "desk",
        [],
        new SessionOptions(),
        null!,
        null!,
        maxSessions: 1,
        static () => throw new InvalidOperationException()
    );
    return 1;
}
catch (ArgumentNullException)
{
    // The host entry point is in the binary.
}

try
{
    _ = await WebTransportSessionHost
        .ListenAsync(
            new WebTransportListenerOptions(),
            "desk",
            [],
            new SessionOptions(),
            null!,
            null!,
            maxSessions: 1
        )
        .ConfigureAwait(false);
    return 1;
}
catch (ArgumentNullException)
{
    // ListenAsync is in the binary. A null validator throws before the socket is bound.
}

try
{
    await WebTransportSessionConnector
        .ConnectAsync(
            new Uri("http://127.0.0.1/desk"),
            new WebTransportClientOptions(),
            options,
            static (_, _) => new ValueTask<string?>("member"),
            ["opentransport.1.msgpack"]
        )
        .ConfigureAwait(false);
    return 1;
}
catch (InvalidOperationException)
{
    return 0;
}
