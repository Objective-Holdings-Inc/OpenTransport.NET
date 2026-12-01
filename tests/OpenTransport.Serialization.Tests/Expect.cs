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

    /// <summary>Fails the running test unless <paramref name="action"/> throws exactly <typeparamref name="T"/>.</summary>
    internal static void Throws<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"{typeof(T).Name} was not thrown");
    }
}
