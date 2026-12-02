using System;

namespace OpenTransport.Session.Tests;

internal sealed class Box<T>
{
    internal T? Value;
}

internal static class Expect
{
    internal static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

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
