using System;

namespace OpenTransport.Serialization.Tests;

/// <summary>The texts of the <c>uri</c> vectors that <see cref="Uri"/> can be asked about.</summary>
internal static class UriVectors
{
    /// <summary>Whether <see cref="Uri"/> cannot be built from <paramref name="text"/> at all: it throws or refuses it.</summary>
    internal static bool Unholdable(string text) =>
        !Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out _);
}
