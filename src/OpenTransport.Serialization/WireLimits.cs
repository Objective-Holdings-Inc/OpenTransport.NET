// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>Limits and string checks that both wires share (<c>spec/protocol.md</c> section 4.15).</summary>
internal static class WireLimits
{
    /// <summary>The deepest nesting a value may have: every array, map, object, union and <c>json</c> container is one level (OT-WIRE-600).</summary>
    internal const int MAX_DEPTH = 64;

    /// <summary>
    /// Measures a UTF-16 string as UTF-8 and checks it for an unpaired surrogate (OT-WIRE-024), which a writer
    /// must refuse rather than replace.
    /// </summary>
    /// <param name="value">The string.</param>
    /// <param name="length">The length in UTF-8 bytes when the string is well-formed.</param>
    /// <returns><see langword="false"/> when the string holds an unpaired surrogate.</returns>
    internal static bool TryMeasureUtf8(ReadOnlySpan<char> value, out int length)
    {
        length = 0;
        if (Ascii.IsValid(value))
        {
            length = value.Length;
            return true;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (char.IsHighSurrogate(current))
            {
                if (i + 1 == value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(current))
            {
                return false;
            }
        }

        length = Encoding.UTF8.GetByteCount(value);
        return true;
    }
}
