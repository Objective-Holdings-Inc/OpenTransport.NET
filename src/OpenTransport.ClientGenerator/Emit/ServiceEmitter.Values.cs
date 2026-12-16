namespace OpenTransport.ClientGenerator.Emit;

internal static partial class ServiceEmitter
{
    // The walk of OT-SES-354 as the dispatcher carries it: the walk of MessageWalk in OpenTransport.Session (the server
    // charges every message it reads with that one) with other helper names; both are run against
    // conformance/session/message-values.json by the tests. The dispatcher charges a message it keeps (OT-SES-353) from the bytes, before it decodes them.
    internal const string ValueWalk = """
private static long CountValues(global::OpenTransport.Session.SessionCodecKind codec, global::System.ReadOnlySpan<byte> payload) =>
    codec == global::OpenTransport.Session.SessionCodecKind.MessagePack ? CountMessagePackValues(payload) : CountJsonValues(payload);

private static long CountMessagePackValues(global::System.ReadOnlySpan<byte> payload)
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
        var (header, data, children) = WalkDescribe(payload, (int)position);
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
private static (int Header, long Data, long Children) WalkDescribe(global::System.ReadOnlySpan<byte> p, int at)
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
        0xc4 or 0xd9 => WalkWithLength(p, at, 1, 2, 1, 0),
        0xc5 or 0xda => WalkWithLength(p, at, 2, 3, 1, 0),
        0xc6 or 0xdb => WalkWithLength(p, at, 4, 5, 1, 0),
        0xc7 => WalkWithLength(p, at, 1, 3, 1, 0),
        0xc8 => WalkWithLength(p, at, 2, 4, 1, 0),
        0xc9 => WalkWithLength(p, at, 4, 6, 1, 0),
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
        0xdc => WalkWithLength(p, at, 2, 3, 0, 1),
        0xdd => WalkWithLength(p, at, 4, 5, 0, 1),
        0xde => WalkWithLength(p, at, 2, 3, 0, 2),
        _ => WalkWithLength(p, at, 4, 5, 0, 2),
    };
}

// A header that carries a length of the given width: the data it announces, or the tokens that follow it.
private static (int Header, long Data, long Children) WalkWithLength(
    global::System.ReadOnlySpan<byte> p,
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

private static long CountJsonValues(global::System.ReadOnlySpan<byte> payload)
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

        if (b is (byte)'-' or (byte)'t' or (byte)'f' or (byte)'n' or (>= (byte)'0' and <= (byte)'9'))
        {
            count++;
            while (i < payload.Length && !WalkIsDelimiter(payload[i]))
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

private static bool WalkIsDelimiter(byte b) =>
    b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)',' or (byte)']' or (byte)'}' or (byte)':';
""";

    /// <summary>Writes the private walk the dispatcher charges a kept message with (OT-SES-353, OT-SES-354).</summary>
    private static void ValueCounter(CodeBuilder code)
    {
        foreach (var line in ValueWalk.Split('\n'))
        {
            code.Line(line.TrimEnd('\r'));
        }
    }
}
