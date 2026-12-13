// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Text;

namespace OpenTransport.Serialization;

/// <summary>
/// The text of the <c>uri</c> kind (OT-WIRE-420 to OT-WIRE-422, <c>number-text.md</c> section 9): an absolute URI with an
/// authority, <c>scheme://host[:port]</c> and a path, a query and a fragment when it has them, in ASCII, at most
/// 8,192 bytes. The grammar narrows RFC 3986 to the texts that <see cref="Uri"/> holds. It checks syntax only; nothing is
/// decoded, resolved, lowercased or rewritten, and the text a reader returns is the text it read.
/// </summary>
internal static class WireUri
{
    /// <summary>The longest text of a uri, in UTF-8 bytes (OT-WIRE-421).</summary>
    internal const int MAX_BYTES = 8192;

    /// <summary>The size of the stack buffer a writer gives <see cref="Encode"/>; a longer text takes an array.</summary>
    internal const int STACK_BYTES = 512;

    private const int MIN_SCHEME = 2;
    private const int MAX_SCHEME = 64;
    private const int MAX_HOST_NAME = 253;
    private const int MAX_LABEL = 63;

    private static readonly SearchValues<byte> _schemeChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+-."u8
    );

    private static readonly SearchValues<byte> _labelChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-"u8
    );

    // pchar and "/", which a path holds besides pct-encoded: unreserved, sub-delims, ":" and "@".
    private static readonly SearchValues<byte> _pathChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$&'()*+,;=:@/"u8
    );

    // A query and a fragment hold the path's characters and "?".
    private static readonly SearchValues<byte> _queryChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$&'()*+,;=:@/?"u8
    );

    /// <summary>
    /// Reads the text of a uri that a reader found: the bound first, then the grammar, then the <see cref="Uri"/> built from
    /// the text (OT-WIRE-421).
    /// </summary>
    /// <param name="text">The bytes of the string, well-formed UTF-8.</param>
    /// <param name="value">The value when the read succeeds; <see cref="Uri.OriginalString"/> is the text.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.TooLong"/> or <see cref="WireReason.NonCanonicalText"/>.</returns>
    /// <exception cref="InvalidOperationException">The grammar accepts the text and <see cref="Uri"/> does not hold it as written: a defect to report against the specification (OT-WIRE-422), never a refusal of the text.</exception>
    internal static WireReason Parse(ReadOnlySpan<byte> text, out Uri? value)
    {
        value = null;
        if (text.Length > MAX_BYTES)
        {
            return WireReason.TooLong;
        }

        if (!IsUri(text))
        {
            return WireReason.NonCanonicalText;
        }

        // The grammar is ASCII, so the text is exactly the characters of the string, and Uri keeps them as OriginalString.
        if (!Uri.TryCreate(Encoding.ASCII.GetString(text), UriKind.Absolute, out var built))
        {
            throw new InvalidOperationException(
                "System.Uri does not hold a text that the uri grammar accepts, which is a defect of the specification to report (OT-WIRE-422); the text is not refused with another reason."
            );
        }

        value = built;
        return WireReason.None;
    }

    /// <summary>
    /// Judges what a writer can tell without the grammar, in the order of OT-WIRE-422: an unpaired surrogate, then the bound
    /// counted in UTF-8 bytes, then a character above U+007F, which no uri holds.
    /// </summary>
    /// <param name="text">The text, <see cref="Uri.OriginalString"/> of the value.</param>
    /// <param name="length">The bytes of the text, which is ASCII, when the result is <see cref="WireReason.None"/>.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.TooLong"/> or <see cref="WireReason.NonCanonicalText"/>.</returns>
    private static WireReason Measure(ReadOnlySpan<char> text, out int length)
    {
        length = 0;
        if (!WireLimits.TryMeasureUtf8(text, out var bytes))
        {
            return WireReason.UnpairedSurrogate;
        }

        if (bytes > MAX_BYTES)
        {
            return WireReason.TooLong;
        }

        // A text of one byte per character holds no character above U+007F.
        if (bytes != text.Length)
        {
            return WireReason.NonCanonicalText;
        }

        length = bytes;
        return WireReason.None;
    }

    /// <summary>Gives the ASCII bytes of a text that <see cref="Measure"/> accepted, when the grammar accepts it.</summary>
    /// <param name="text">The text.</param>
    /// <param name="destination">Exactly the length that <see cref="Measure"/> gave.</param>
    /// <returns><see cref="WireReason.None"/> or <see cref="WireReason.NonCanonicalText"/>.</returns>
    private static WireReason Fill(ReadOnlySpan<char> text, Span<byte> destination)
    {
        _ = Ascii.FromUtf16(text, destination, out _);
        return IsUri(destination) ? WireReason.None : WireReason.NonCanonicalText;
    }

    /// <summary>
    /// Judges the text of a uri a writer holds in the order of OT-WIRE-422 and gives its ASCII bytes. The buffer is a
    /// stack buffer when the text is short and an array when it is not.
    /// </summary>
    /// <param name="text">The text, <see cref="Uri.OriginalString"/> of the value.</param>
    /// <param name="stack">A buffer of <see cref="STACK_BYTES"/> bytes on the stack of the caller.</param>
    /// <param name="ascii">The bytes of the text when the result is <see cref="WireReason.None"/>.</param>
    /// <returns><see cref="WireReason.None"/>, <see cref="WireReason.UnpairedSurrogate"/>, <see cref="WireReason.TooLong"/> or <see cref="WireReason.NonCanonicalText"/>.</returns>
    internal static WireReason Encode(
        ReadOnlySpan<char> text,
        Span<byte> stack,
        out ReadOnlySpan<byte> ascii
    )
    {
        ascii = default;
        var reason = Measure(text, out var length);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var buffer = length <= stack.Length ? stack[..length] : new byte[length];
        reason = Fill(text, buffer);
        ascii = reason == WireReason.None ? buffer : default;
        return reason;
    }

    /// <summary>The production <c>uri</c> of <c>number-text.md</c> section 9.</summary>
    /// <param name="text">The bytes of the text.</param>
    /// <returns><see langword="true"/> when the text is in the grammar; the bound is not judged here.</returns>
    internal static bool IsUri(ReadOnlySpan<byte> text)
    {
        // Every byte is a visible ASCII character: no space, no control character, no DEL, nothing above U+007E.
        if (text.IndexOfAnyExceptInRange((byte)0x21, (byte)0x7e) >= 0)
        {
            return false;
        }

        var colon = text.IndexOf((byte)':');
        if (colon < 0 || !IsScheme(text[..colon]) || !text[colon..].StartsWith("://"u8))
        {
            return false;
        }

        var rest = text[(colon + 3)..];
        var hash = rest.IndexOf((byte)'#');
        if (hash >= 0)
        {
            if (!IsRun(rest[(hash + 1)..], _queryChars))
            {
                return false;
            }

            rest = rest[..hash];
        }

        var question = rest.IndexOf((byte)'?');
        if (question >= 0)
        {
            if (!IsRun(rest[(question + 1)..], _queryChars))
            {
                return false;
            }

            rest = rest[..question];
        }

        var slash = rest.IndexOf((byte)'/');
        return slash < 0
            ? IsAuthority(rest)
            : IsAuthority(rest[..slash]) && IsRun(rest[slash..], _pathChars);
    }

    /// <summary>
    /// A scheme of 2 to 64 characters, a letter and then letters, digits, <c>+</c>, <c>-</c> or <c>.</c>, that is not one of the
    /// seven names that a platform parses specially and cannot hold, in any case.
    /// </summary>
    private static bool IsScheme(ReadOnlySpan<byte> scheme) =>
        scheme.Length is >= MIN_SCHEME and <= MAX_SCHEME
        && IsAlpha(scheme[0])
        && !scheme.ContainsAnyExcept(_schemeChars)
        && !Ascii.EqualsIgnoreCase(scheme, "data"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "file"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "mailto"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "net.pipe"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "news"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "uuid"u8)
        && !Ascii.EqualsIgnoreCase(scheme, "vsmacros"u8);

    /// <summary>authority = host [ ":" port ], with no user name; the host is an IPv6 literal in brackets or a hostname.</summary>
    private static bool IsAuthority(ReadOnlySpan<byte> authority)
    {
        if (!authority.IsEmpty && authority[0] == (byte)'[')
        {
            var close = authority.IndexOf((byte)']');
            if (close < 0 || !IsIpv6(authority[1..close]))
            {
                return false;
            }

            var after = authority[(close + 1)..];
            return after.IsEmpty || (after[0] == (byte)':' && IsPort(after[1..]));
        }

        var colon = authority.IndexOf((byte)':');
        return colon < 0
            ? IsHostName(authority)
            : IsHostName(authority[..colon]) && IsPort(authority[(colon + 1)..]);
    }

    /// <summary>One digit or more, with the value 0 to 65535; leading zeros are digits.</summary>
    private static bool IsPort(ReadOnlySpan<byte> port)
    {
        if (port.IsEmpty || port.ContainsAnyExceptInRange((byte)'0', (byte)'9'))
        {
            return false;
        }

        var significant = port.TrimStart((byte)'0');
        return significant.Length < 5
            || (significant.Length == 5 && significant.SequenceCompareTo("65535"u8) <= 0);
    }

    /// <summary>hostname = label *( "." label ), at most 253 bytes; a label is 1 to 63 letters, digits and hyphens, and neither starts nor ends with a hyphen.</summary>
    private static bool IsHostName(ReadOnlySpan<byte> host)
    {
        if (host.IsEmpty || host.Length > MAX_HOST_NAME)
        {
            return false;
        }

        while (true)
        {
            var dot = host.IndexOf((byte)'.');
            var label = dot < 0 ? host : host[..dot];
            if (
                label.IsEmpty
                || label.Length > MAX_LABEL
                || label[0] == (byte)'-'
                || label[^1] == (byte)'-'
                || label.ContainsAnyExcept(_labelChars)
            )
            {
                return false;
            }

            if (dot < 0)
            {
                return true;
            }

            host = host[(dot + 1)..];
        }
    }

    /// <summary>
    /// The nine alternatives of <c>ipv6address</c> say: eight groups of 16 bits without <c>::</c>, or at most seven with it, the
    /// last two groups being an <c>ipv4address</c> when the text ends with one; an address holds one <c>::</c> at most.
    /// </summary>
    private static bool IsIpv6(ReadOnlySpan<byte> text)
    {
        var compressed = text.IndexOf("::"u8);
        if (compressed < 0)
        {
            return Groups(text, allowIpv4: true) == 8;
        }

        if (text[(compressed + 1)..].IndexOf("::"u8) >= 0)
        {
            return false;
        }

        var left = Groups(text[..compressed], allowIpv4: false);
        var right = Groups(text[(compressed + 2)..], allowIpv4: true);
        return left >= 0 && right >= 0 && left + right <= 7;
    }

    /// <summary>The number of 16-bit groups of a text of colon-separated groups (an <c>ipv4address</c> ends it and counts 2), or -1.</summary>
    private static int Groups(ReadOnlySpan<byte> text, bool allowIpv4)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        var count = 0;
        while (true)
        {
            var colon = text.IndexOf((byte)':');
            var part = colon < 0 ? text : text[..colon];
            if (colon < 0 && allowIpv4 && part.Contains((byte)'.'))
            {
                return IsIpv4(part) ? count + 2 : -1;
            }

            if (!IsGroup(part))
            {
                return -1;
            }

            count++;
            if (colon < 0)
            {
                return count;
            }

            text = text[(colon + 1)..];
        }
    }

    private static bool IsGroup(ReadOnlySpan<byte> text)
    {
        if (text.Length is < 1 or > 4)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!IsHex(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Four <c>dec-octet</c> joined by dots: 0 to 255, with no leading zero.</summary>
    private static bool IsIpv4(ReadOnlySpan<byte> text)
    {
        for (var octet = 0; octet < 4; octet++)
        {
            var dot = text.IndexOf((byte)'.');
            if ((dot < 0) != (octet == 3))
            {
                return false;
            }

            var part = dot < 0 ? text : text[..dot];
            if (
                part.Length is < 1 or > 3
                || (part.Length > 1 && part[0] == (byte)'0')
                || part.ContainsAnyExceptInRange((byte)'0', (byte)'9')
                || (part.Length == 3 && part.SequenceCompareTo("255"u8) > 0)
            )
            {
                return false;
            }

            if (dot >= 0)
            {
                text = text[(dot + 1)..];
            }
        }

        return true;
    }

    /// <summary>Every byte is in <paramref name="allowed"/>, or is a <c>pct-encoded</c>: a percent sign and two hex digits of either case.</summary>
    private static bool IsRun(ReadOnlySpan<byte> text, SearchValues<byte> allowed)
    {
        while (true)
        {
            var stop = text.IndexOfAnyExcept(allowed);
            if (stop < 0)
            {
                return true;
            }

            if (
                text[stop] != (byte)'%'
                || stop + 2 >= text.Length
                || !IsHex(text[stop + 1])
                || !IsHex(text[stop + 2])
            )
            {
                return false;
            }

            text = text[(stop + 3)..];
        }
    }

    private static bool IsAlpha(byte c) =>
        c is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z';

    private static bool IsHex(byte c) =>
        c
            is >= (byte)'0'
                and <= (byte)'9'
                or >= (byte)'A'
                and <= (byte)'F'
                or >= (byte)'a'
                and <= (byte)'f';
}
