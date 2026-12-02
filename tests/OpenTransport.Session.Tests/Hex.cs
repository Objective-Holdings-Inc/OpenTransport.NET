using System;

namespace OpenTransport.Session.Tests;

internal static class Hex
{
    internal static byte[] Parse(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        return Convert.FromHexString(hex);
    }

    internal static string Format(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);
}
