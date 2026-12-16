using System;

namespace OpenTransport.Session;

/// <summary>
/// The walk of OT-SES-354: how many values the token stream of a message payload opens, counted from the bytes without
/// building any value, with no recursion and no state per level. A server charges every <c>MESSAGE</c> that a client sends
/// and the payload of every <c>OPEN</c> with it, before the value is decoded and before it is judged (OT-SES-353).
/// </summary>
/// <remarks>The reference is <c>tools/VectorGen/MessageValues.cs</c> of the spec; <c>conformance/session/message-values.json</c> holds the counts.</remarks>
internal static class MessageWalk
{
    /// <summary>What a held value costs beyond its payload bytes, for each value (OT-SES-353).</summary>
    internal const int BytesPerValue = 64;

    /// <summary>
    /// The charge of a payload: its length plus 64 bytes for each value the walk counts (OT-SES-353). A payload is at most
    /// 4 MiB and a value takes a byte at least, so the charge is under 273 MB.
    /// </summary>
    /// <param name="codec">The codec of the session.</param>
    /// <param name="payload">The payload of the <c>MESSAGE</c> or <c>OPEN</c>.</param>
    /// <returns>The bytes to charge.</returns>
    internal static long Charge(SessionCodecKind codec, ReadOnlySpan<byte> payload) =>
        payload.Length + (BytesPerValue * Count(codec, payload));

    /// <summary>The values the walk counts in the payload.</summary>
    /// <param name="codec">The codec of the session.</param>
    /// <param name="payload">The payload.</param>
    /// <returns>The count; zero for an empty payload.</returns>
    internal static long Count(SessionCodecKind codec, ReadOnlySpan<byte> payload) =>
        codec == SessionCodecKind.MessagePack ? CountMessagePack(payload) : CountJson(payload);

    internal static long CountMessagePack(ReadOnlySpan<byte> payload)
    {
        long count = 0;
        long remaining = 1;
        long position = 0;
        while (remaining > 0 && position < payload.Length)
        {
            var b = payload[(int)position];
            if (b == 0xc1)
            {
                break;
            }

            count++;
            remaining--;
            var (header, data, children) = Describe(payload, (int)position);
            if (header < 0 || position + header + data > payload.Length)
            {
                break;
            }

            position += header + data;
            remaining += children;
        }

        return count;
    }

    // The header length, the data length after it and the tokens that follow, of the token at the position; a header the
    // payload ends inside gives -1.
    private static (int Header, long Data, long Children) Describe(ReadOnlySpan<byte> p, int at)
    {
        var b = p[at];
        if (b is <= 0x7f or >= 0xe0)
        {
            return (1, 0, 0);
        }

        if (b <= 0x8f)
        {
            return (1, 0, 2L * (b & 0x0f));
        }

        if (b <= 0x9f)
        {
            return (1, 0, b & 0x0f);
        }

        if (b <= 0xbf)
        {
            return (1, b & 0x1f, 0);
        }

        return b switch
        {
            0xc0 or 0xc2 or 0xc3 => (1, 0, 0),
            0xc4 or 0xd9 => WithLength(p, at, 1, 2, 1, 0),
            0xc5 or 0xda => WithLength(p, at, 2, 3, 1, 0),
            0xc6 or 0xdb => WithLength(p, at, 4, 5, 1, 0),
            0xc7 => WithLength(p, at, 1, 3, 1, 0),
            0xc8 => WithLength(p, at, 2, 4, 1, 0),
            0xc9 => WithLength(p, at, 4, 6, 1, 0),
            0xca => (1, 4, 0),
            0xcb => (1, 8, 0),
            0xcc or 0xd0 => (1, 1, 0),
            0xcd or 0xd1 => (1, 2, 0),
            0xce or 0xd2 => (1, 4, 0),
            0xcf or 0xd3 => (1, 8, 0),
            0xd4 => (2, 1, 0),
            0xd5 => (2, 2, 0),
            0xd6 => (2, 4, 0),
            0xd7 => (2, 8, 0),
            0xd8 => (2, 16, 0),
            0xdc => WithLength(p, at, 2, 3, 0, 1),
            0xdd => WithLength(p, at, 4, 5, 0, 1),
            0xde => WithLength(p, at, 2, 3, 0, 2),
            _ => WithLength(p, at, 4, 5, 0, 2),
        };
    }

    // A header that carries a length of the given width: the data it announces, or the tokens that follow it.
    private static (int Header, long Data, long Children) WithLength(
        ReadOnlySpan<byte> p,
        int at,
        int width,
        int header,
        long dataFactor,
        long childFactor
    )
    {
        if (at + 1 + width > p.Length)
        {
            return (-1, 0, 0);
        }

        long n = 0;
        for (var i = 0; i < width; i++)
        {
            n = (n << 8) | p[at + 1 + i];
        }

        return (header, dataFactor * n, childFactor * n);
    }

    internal static long CountJson(ReadOnlySpan<byte> payload)
    {
        long count = 0;
        var depth = 0L;
        var i = 0;
        while (i < payload.Length)
        {
            var b = payload[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)',' or (byte)':')
            {
                i++;
                continue;
            }

            if (b is (byte)'[' or (byte)'{')
            {
                count++;
                depth++;
                i++;
                continue;
            }

            if (b is (byte)']' or (byte)'}')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
                i++;
                if (depth == 0)
                {
                    break;
                }

                continue;
            }

            if (b == (byte)'"')
            {
                count++;
                i++;
                while (i < payload.Length && payload[i] != (byte)'"')
                {
                    i += payload[i] == (byte)'\\' ? 2 : 1;
                }

                i++;
                if (depth == 0)
                {
                    break;
                }

                continue;
            }

            if (
                b
                is (byte)'-'
                    or (byte)'t'
                    or (byte)'f'
                    or (byte)'n'
                    or (>= (byte)'0' and <= (byte)'9')
            )
            {
                count++;
                while (i < payload.Length && !IsDelimiter(payload[i]))
                {
                    i++;
                }

                if (depth == 0)
                {
                    break;
                }

                continue;
            }

            break;
        }

        return count;
    }

    private static bool IsDelimiter(byte b) =>
        b
            is (byte)' '
                or (byte)'\t'
                or (byte)'\n'
                or (byte)'\r'
                or (byte)','
                or (byte)']'
                or (byte)'}'
                or (byte)':';
}
