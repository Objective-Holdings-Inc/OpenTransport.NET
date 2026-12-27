using System;
using System.Buffers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing.Patterns;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>Raw-target matching and OT-SES-801 percent-encoding plus kind grammar.</summary>
internal static class RestPath
{
    private static readonly SearchValues<char> NotInAName = SearchValues.Create("{}*?:=");

    internal readonly struct Segment
    {
        internal Segment(string? literal, int parameterIndex, bool isRest = false)
        {
            Literal = literal;
            ParameterIndex = parameterIndex;
            IsRest = isRest;
        }

        internal string? Literal { get; }

        internal int ParameterIndex { get; }

        internal bool IsParameter => Literal is null;

        /// <summary>A trailing <c>{**name}</c>: any number of further segments, none included.</summary>
        internal bool IsRest { get; }
    }

    internal static Segment[] ParseTemplate(string template)
    {
        if (template.Length == 0)
        {
            return [];
        }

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

    /// <summary>
    /// The template of a path that serves no REST method, which alone may end in a <c>{**name}</c>
    /// catch-all (the client channel and every path below it, OT-SES-800).
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A segment is not a literal, <c>{name}</c> or that trailing catch-all: it would match nothing.
    /// </exception>
    internal static Segment[] ParseNotAllowedTemplate(string path)
    {
        var segments = ParseTemplate(path);
        var parts = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var part = parts[i];
            if (
                i == segments.Length - 1
                && part is ['{', '*', '*', .. var rest, '}']
                && IsName(rest)
            )
            {
                segments[i] = new Segment(null, -1, isRest: true);
            }
            else if (
                !(part is ['{', .. var name, '}'] && IsName(name))
                && part.AsSpan().IndexOfAny('{', '}') >= 0
            )
            {
                throw new ArgumentException(
                    "A segment is a literal, {name} or a trailing {**name}: '" + part + "'.",
                    nameof(path)
                );
            }
        }

        return segments;
    }

    private static bool IsName(string name) =>
        name.Length > 0 && !name.AsSpan().ContainsAny(NotInAName);

    /// <summary>
    /// The segments of a built endpoint: the group prefix, which is what precedes the template in
    /// <paramref name="pattern"/>, then <paramref name="template"/>.
    /// </summary>
    internal static Segment[] Compose(RoutePattern pattern, Segment[] template)
    {
        var prefix = pattern.PathSegments.Count - template.Length;
        var segments = new Segment[pattern.PathSegments.Count];
        for (var i = 0; i < prefix; i++)
        {
            var parts = pattern.PathSegments[i].Parts;
            segments[i] = parts switch
            {
                [RoutePatternLiteralPart literal] => new Segment(literal.Content, -1),
                [
                    RoutePatternParameterPart
                    {
                        IsOptional: false,
                        IsCatchAll: false,
                        Default: null,
                        ParameterPolicies.Count: 0
                    },
                ] => new Segment(null, -1),
                _ => throw new InvalidOperationException(
                    "A group prefix of an OpenTransport route holds only literal and {name} "
                        + "segments: '"
                        + pattern.RawText
                        + "'."
                ),
            };
        }

        template.CopyTo(segments, prefix);
        return segments;
    }

    /// <summary>Whether both templates have the same literals and placeholders.</summary>
    internal static bool SameShape(Segment[] left, Segment[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (
                left[i].IsRest != right[i].IsRest
                || !string.Equals(left[i].Literal, right[i].Literal, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryMatch(string rawPath, Segment[] template, out string[]? rawParameters)
    {
        string[]? captured = null;
        var matched = Walk(rawPath, template, capture: true, ref captured);
        rawParameters = matched ? captured ?? [] : null;
        return matched;
    }

    /// <summary>As <see cref="TryMatch"/>, without copying any segment.</summary>
    internal static bool Matches(string rawPath, Segment[] template)
    {
        string[]? captured = null;
        return Walk(rawPath, template, capture: false, ref captured);
    }

    private static bool Walk(
        string rawPath,
        Segment[] template,
        bool capture,
        ref string[]? captured
    )
    {
        var count = FixedCount(template);

        // Walked segment by segment, never split: the path is unauthenticated input, and matching
        // stops at the first segment that differs or is one too many.
        var rest = rawPath.AsSpan(rawPath is ['/', ..] ? 1 : 0);
        var ended = rest.IsEmpty;
        for (var i = 0; i < count; i++)
        {
            if (ended)
            {
                return false;
            }

            var slash = rest.IndexOf('/');
            var part = slash < 0 ? rest : rest[..slash];
            ended = slash < 0;
            rest = slash < 0 ? [] : rest[(slash + 1)..];

            var segment = template[i];
            if (segment.Literal is { } literal)
            {
                if (!part.SequenceEqual(literal))
                {
                    return false;
                }

                continue;
            }

            if (part.IsEmpty)
            {
                return false;
            }

            // A placeholder of a group prefix has no index and is not captured.
            if (capture && segment.ParameterIndex >= 0)
            {
                captured ??= new string[CountParameters(template)];
                captured[segment.ParameterIndex] = part.ToString();
            }
        }

        return ended || EndsInRest(template);
    }

    /// <summary>
    /// Orders two overlapping templates: at the first segment where one is literal and the other a
    /// placeholder, the literal ranks first. Then a template without a catch-all ranks before one with,
    /// and of two catch-alls the longer. Zero when they have the same shape.
    /// </summary>
    internal static int CompareRank(Segment[] left, Segment[] right)
    {
        var count = Math.Min(FixedCount(left), FixedCount(right));
        for (var i = 0; i < count; i++)
        {
            if (left[i].IsParameter != right[i].IsParameter)
            {
                return left[i].IsParameter ? 1 : -1;
            }
        }

        var byRest = EndsInRest(left).CompareTo(EndsInRest(right));
        return byRest != 0 ? byRest : right.Length.CompareTo(left.Length);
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

    /// <summary>The path of the request target before percent-decoding, without the path base.</summary>
    internal static string RawPath(HttpContext context)
    {
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            rawTarget =
                (context.Request.Path.Value ?? "/") + (context.Request.QueryString.Value ?? "");
        }

        return StripPathBase(StripQueryAndFragment(rawTarget), context.Request.PathBase.Value);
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

    private static bool EndsInRest(Segment[] template) => template is [.., { IsRest: true }];

    private static int FixedCount(Segment[] template) =>
        EndsInRest(template) ? template.Length - 1 : template.Length;

    private static int CountParameters(Segment[] template)
    {
        var count = 0;
        foreach (var segment in template)
        {
            if (segment.ParameterIndex >= 0)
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
