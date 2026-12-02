using System;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

// Roots the binding for Native AOT. A bad target throws before any connection, and a null listener throws
// before the host listens. Exit 0 means both entry points were linked.
var options = new SessionClientOptions { CatalogVersion = "2.1", EnableAutoRefresh = false };

try
{
    _ = WebTransportSessionHost.Start(null!, "desk", [], new SessionOptions(), null!, null!);
    return 1;
}
catch (ArgumentNullException)
{
    // The host entry point is in the binary.
}

try
{
    await WebTransportSessionConnector
        .ConnectAsync(
            new Uri("http://127.0.0.1/desk"),
            new WebTransportClientOptions(),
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
