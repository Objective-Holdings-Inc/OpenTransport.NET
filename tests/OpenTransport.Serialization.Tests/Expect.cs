using System;

namespace OpenTransport.Serialization.Tests;

internal static class Expect
{
    /// <summary>Fails the running test with the message when the condition does not hold.</summary>
    internal static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
