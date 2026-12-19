using System;

namespace OpenTransport.Session.Rest.Tests;

internal static class Expect
{
    internal static void That(bool condition, string? message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal static void Throws<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "expected " + typeof(TException).Name + ", got " + ex.GetType().Name,
                ex
            );
        }

        throw new InvalidOperationException("expected " + typeof(TException).Name);
    }
}
