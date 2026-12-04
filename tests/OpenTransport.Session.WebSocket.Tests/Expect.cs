using System;

namespace OpenTransport.Session.WebSocket.Tests;

internal static class Expect
{
    internal static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
