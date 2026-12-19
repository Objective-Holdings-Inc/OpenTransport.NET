using System;
using System.Buffers;
using System.Text;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>Raw-target matching and OT-SES-801 percent-encoding plus kind grammar.</summary>
internal static class RestPath
{
    internal readonly struct Segment
    {
        internal Segment(string? literal, int parameterIndex)
        {
            Literal = literal;
            ParameterIndex = parameterIndex;
        }

        internal string? Literal { get; }

        internal int ParameterIndex { get; }

        internal bool IsParameter => Literal is null;
    }

    internal static Segment[] ParseTemplate(string template)
    {
        var parts = template.Split('/');
        var segments = new Segment[parts.Length];
        var parameter = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length >= 2 && part[0] == '{' && part[^1] == '}')
            {
                segments[i] = new Segment(null, parameter++);
            }
            else
            {
                segments[i] = new Segment(part, -1);
            }
        }

        return segments;
    }

    internal static bool TryMatch(string rawPath, Segment[] template, out string[]? rawParameters)
    {
        rawParameters = null;
        var path = SplitPath(rawPath);
        if (path.Length != template.Length)
        {
            return false;
        }

        string[]? captured = null;
        for (var i = 0; i < template.Length; i++)
        {
            var segment = template[i];
            if (segment.Literal is { } literal)
            {
                if (!string.Equals(path[i], literal, StringComparison.Ordinal))
                {
                    return false;
                }

                continue;
            }

            if (path[i].Length == 0)
            {
                return false;
            }

            captured ??= new string[CountParameters(template)];
            captured[segment.ParameterIndex] = path[i];
        }

        rawParameters = captured ?? [];
        return true;
    }

    internal static WireReason DecodeSegment(ReadOnlySpan<char> raw, out byte[] utf8)
    {
        utf8 = [];
        var rented = ArrayPool<byte>.Shared.Rent(raw.Length);
        var length = 0;
        try
        {
            for (var i = 0; i < raw.Length; i++)
            {
                var c = raw[i];
                if (c == '%')
                {
                    if (i + 2 >= raw.Length)
                    {
                        return WireReason.NonCanonicalText;
                    }

                    var high = HexValue(raw[i + 1], out var highUpper);
                    var low = HexValue(raw[i + 2], out var lowUpper);
                    if (high < 0 || low < 0 || !highUpper || !lowUpper)
                    {
                        return WireReason.NonCanonicalText;
                    }

                    var decoded = (byte)((high << 4) | low);
                    if (IsUnreserved(decoded))
                    {
                        return WireReason.NonCanonicalText;
                    }

                    rented[length++] = decoded;
                    i += 2;
                    continue;
                }

                if (c > 0x7f || !IsUnreserved((byte)c))
                {
                    return WireReason.NonCanonicalText;
                }

                rented[length++] = (byte)c;
            }

            var slice = rented.AsSpan(0, length);
            if (!Utf8Valid(slice))
            {
                return WireReason.InvalidUtf8;
            }

            utf8 = slice.ToArray();
            return WireReason.None;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static WireReason ParseSlot(
        SlotKind kind,
        ReadOnlySpan<byte> utf8,
        out SlotValue? value
    )
    {
        value = null;
        switch (kind)
        {
            case SlotKind.Uuid:
            {
                var reason = WireUuid.Parse(utf8, out var guid);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UuidValue(guid);
                return WireReason.None;
            }
            case SlotKind.String:
            {
                value = new SlotValue.StringValue(Encoding.UTF8.GetString(utf8));
                return WireReason.None;
            }
            case SlotKind.Boolean:
            {
                if (utf8.SequenceEqual("true"u8))
                {
                    value = new SlotValue.BooleanValue(true);
                    return WireReason.None;
                }

                if (utf8.SequenceEqual("false"u8))
                {
                    value = new SlotValue.BooleanValue(false);
                    return WireReason.None;
                }

                return WireReason.Syntax;
            }
            case SlotKind.Date:
            {
                var reason = WireTimes.ParseDate(utf8, out var date);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.DateValue(date);
                return WireReason.None;
            }
            case SlotKind.Time:
            {
                var reason = WireTimes.ParseTime(utf8, out var time);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.TimeValue(time);
                return WireReason.None;
            }
            case SlotKind.DateTime:
            {
                var reason = WireTimes.ParseDateTime(utf8, out var dateTime);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.DateTimeValue(dateTime);
                return WireReason.None;
            }
            case SlotKind.Int8:
            {
                var reason = JsonNumbers.ParseInt8(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int8Value(number);
                return WireReason.None;
            }
            case SlotKind.Int16:
            {
                var reason = JsonNumbers.ParseInt16(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int16Value(number);
                return WireReason.None;
            }
            case SlotKind.Int32:
            {
                var reason = JsonNumbers.ParseInt32(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int32Value(number);
                return WireReason.None;
            }
            case SlotKind.Int64:
            {
                var reason = JsonNumbers.ParseInt64(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int64Value(number);
                return WireReason.None;
            }
            case SlotKind.Int128:
            {
                var reason = JsonNumbers.ParseInt128(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.Int128Value(number);
                return WireReason.None;
            }
            case SlotKind.UInt8:
            {
                var reason = JsonNumbers.ParseUInt8(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UInt8Value(number);
                return WireReason.None;
            }
            case SlotKind.UInt16:
            {
                var reason = JsonNumbers.ParseUInt16(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UInt16Value(number);
                return WireReason.None;
            }
            case SlotKind.UInt32:
            {
                var reason = JsonNumbers.ParseUInt32(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UInt32Value(number);
                return WireReason.None;
            }
            case SlotKind.UInt64:
            {
                var reason = JsonNumbers.ParseUInt64(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UInt64Value(number);
                return WireReason.None;
            }
            case SlotKind.UInt128:
            {
                var reason = JsonNumbers.ParseUInt128(utf8, out var number);
                if (reason != WireReason.None)
                {
                    return reason;
                }

                value = new SlotValue.UInt128Value(number);
                return WireReason.None;
            }
            default:
                return WireReason.WrongType;
        }
    }

    internal static string StripQueryAndFragment(string rawTarget)
    {
        var hash = rawTarget.IndexOf('#', StringComparison.Ordinal);
        var withoutFragment = hash >= 0 ? rawTarget[..hash] : rawTarget;
        var question = withoutFragment.IndexOf('?', StringComparison.Ordinal);
        return question >= 0 ? withoutFragment[..question] : withoutFragment;
    }

    internal static string StripPathBase(string path, string? pathBase)
    {
        if (string.IsNullOrEmpty(pathBase) || pathBase == "/")
        {
            return path;
        }

        if (path.StartsWith(pathBase, StringComparison.Ordinal))
        {
            var rest = path[pathBase.Length..];
            return rest.Length == 0 ? "/" : rest;
        }

        return path;
    }

    private static string[] SplitPath(string rawPath)
    {
        var trimmed = rawPath.Length > 0 && rawPath[0] == '/' ? rawPath[1..] : rawPath;
        if (trimmed.Length == 0)
        {
            return [];
        }

        return trimmed.Split('/');
    }

    private static int CountParameters(Segment[] template)
    {
        var count = 0;
        foreach (var segment in template)
        {
            if (segment.IsParameter)
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsUnreserved(byte value) =>
        value
            is (>= (byte)'A' and <= (byte)'Z')
                or (>= (byte)'a' and <= (byte)'z')
                or (>= (byte)'0' and <= (byte)'9')
                or (byte)'-'
                or (byte)'.'
                or (byte)'_'
                or (byte)'~';

    private static int HexValue(char c, out bool uppercase)
    {
        uppercase = false;
        if (c is >= '0' and <= '9')
        {
            uppercase = true;
            return c - '0';
        }

        if (c is >= 'A' and <= 'F')
        {
            uppercase = true;
            return c - 'A' + 10;
        }

        if (c is >= 'a' and <= 'f')
        {
            return c - 'a' + 10;
        }

        return -1;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    private static bool Utf8Valid(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
