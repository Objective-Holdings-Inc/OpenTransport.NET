// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>UTF-8 length of a token (OT-SES-111) and a <see cref="WireString"/> as a string.</summary>
internal static class ProtocolText
{
    internal static bool TryUtf8Length(ReadOnlySpan<char> value, out int length)
    {
        length = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 == value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }
        }

        length = Encoding.UTF8.GetByteCount(value);
        return true;
    }

    internal static bool IsTokenWellFormed(string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        return TryUtf8Length(token, out var length)
            && length >= 1
            && length <= SessionLimits.TokenUtf8Bytes;
    }

    internal static string ToString(WireString value)
    {
        if (value.TryGetUtf8(out var utf8))
        {
            return Encoding.UTF8.GetString(utf8);
        }

        var buffer = new byte[value.Utf8Length];
        _ = value.TryCopyTo(buffer, out var written);
        return Encoding.UTF8.GetString(buffer.AsSpan(0, written));
    }

    internal static WireReason ReadString(ref MessagePackReader reader, out string? value)
    {
        value = null;
        var reason = reader.ReadString(out var wire);
        if (reason != WireReason.None)
        {
            return reason;
        }

        value = ToString(wire);
        return WireReason.None;
    }

    internal static WireReason ReadString(ref JsonReader reader, out string? value)
    {
        value = null;
        var reason = reader.ReadString(out var wire);
        if (reason != WireReason.None)
        {
            return reason;
        }

        value = ToString(wire);
        return WireReason.None;
    }
}
