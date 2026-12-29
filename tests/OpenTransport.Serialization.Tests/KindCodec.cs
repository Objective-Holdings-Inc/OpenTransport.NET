// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

internal delegate WireReason MsgPackWrite<T>(IBufferWriter<byte> output, T value);

internal delegate WireReason MsgPackRead<T>(ReadOnlySpan<byte> input, out T value);

internal delegate WireReason JsonWrite<T>(T value, Span<byte> destination, out int written);

internal delegate WireReason JsonRead<T>(ReadOnlySpan<byte> json, out T value);

/// <summary>One numeric kind seen through the vector format: parse a vector value, write and read both wires, compare.</summary>
internal abstract class KindCodec
{
    internal abstract object ParseValue(JsonElement value);

    internal abstract WireReason WriteMsgPack(object value, out byte[] bytes);

    internal abstract WireReason WriteJson(object value, out byte[] text);

    internal abstract WireReason ReadMsgPack(byte[] bytes, out object? value);

    internal abstract WireReason ReadJson(byte[] text, out object? value);

    internal abstract bool Same(object left, object right);

    /// <summary>A random value of the kind that the writers accept, with sizes spread over the whole range.</summary>
    internal abstract object RandomValue(Prng prng);

    internal static BigInteger ParseInt(JsonElement value) =>
        BigInteger.Parse(value.GetProperty("int").GetString()!, CultureInfo.InvariantCulture);

    internal static UInt128 ParseBits(JsonElement value) =>
        UInt128.Parse(
            value.GetProperty("bits").GetString()!,
            NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture
        );
}

internal sealed class KindCodec<T>(
    Func<JsonElement, T> parse,
    MsgPackWrite<T> msgPackWrite,
    MsgPackRead<T> msgPackRead,
    JsonWrite<T> jsonWrite,
    JsonRead<T> jsonRead,
    Func<T, T, bool> same,
    Func<Prng, T> random
) : KindCodec
{
    internal override object ParseValue(JsonElement value) => parse(value)!;

    internal override WireReason WriteMsgPack(object value, out byte[] bytes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var reason = msgPackWrite(buffer, (T)value);
        bytes = reason == WireReason.None ? buffer.WrittenSpan.ToArray() : [];
        return reason;
    }

    internal override WireReason WriteJson(object value, out byte[] text)
    {
        var buffer = new byte[JsonNumbers.MaxLength];
        var reason = jsonWrite((T)value, buffer, out var written);
        text = reason == WireReason.None ? buffer[..written] : [];
        return reason;
    }

    internal override WireReason ReadMsgPack(byte[] bytes, out object? value)
    {
        var reason = msgPackRead(bytes, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override WireReason ReadJson(byte[] text, out object? value)
    {
        var reason = jsonRead(text, out var typed);
        value = reason == WireReason.None ? typed : null;
        return reason;
    }

    internal override bool Same(object left, object right) => same((T)left, (T)right);

    internal override object RandomValue(Prng prng) => random(prng)!;
}

/// <summary>The numeric kinds the S1a codecs implement, by their slot id.</summary>
internal static class KindCodecs
{
    private static readonly Dictionary<string, KindCodec> _codecs = Build();

    internal static KindCodec? For(string kind) =>
        _codecs.GetValueOrDefault(kind) ?? WireKindCodecs.Scalar(kind);

    /// <summary>The codec of a case: its kind, or its slot expression when it has one (<c>list&lt;int32&gt;</c>, a fixture enum).</summary>
    internal static KindCodec? For(string kind, string? slot) =>
        slot is null ? For(kind) : WireKindCodecs.Slot(slot);

    internal static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    private static Dictionary<string, KindCodec> Build() =>
        new()
        {
            ["int8"] = new KindCodec<sbyte>(
                v => (sbyte)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteInt8(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out sbyte v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadInt8(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (sbyte v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatInt8(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseInt8,
                (a, b) => a == b,
                p => (sbyte)RandomSigned(p)
            ),
            ["int16"] = new KindCodec<short>(
                v => (short)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteInt16(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out short v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadInt16(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (short v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatInt16(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseInt16,
                (a, b) => a == b,
                p => (short)RandomSigned(p)
            ),
            ["int32"] = new KindCodec<int>(
                v => (int)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteInt32(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out int v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadInt32(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (int v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatInt32(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseInt32,
                (a, b) => a == b,
                p => (int)RandomSigned(p)
            ),
            ["int64"] = Int64Codec(),
            ["duration"] = Int64Codec(),
            ["int128"] = new KindCodec<Int128>(
                v => (Int128)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteInt128(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out Int128 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadInt128(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (Int128 v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatInt128(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseInt128,
                (a, b) => a == b,
                p => (Int128)RandomWide(p)
            ),
            ["uint8"] = new KindCodec<byte>(
                v => (byte)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteUInt8(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out byte v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadUInt8(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (byte v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatUInt8(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseUInt8,
                (a, b) => a == b,
                p => (byte)RandomUnsigned(p)
            ),
            ["uint16"] = new KindCodec<ushort>(
                v => (ushort)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteUInt16(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out ushort v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadUInt16(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (ushort v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatUInt16(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseUInt16,
                (a, b) => a == b,
                p => (ushort)RandomUnsigned(p)
            ),
            ["uint32"] = new KindCodec<uint>(
                v => (uint)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteUInt32(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out uint v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadUInt32(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (uint v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatUInt32(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseUInt32,
                (a, b) => a == b,
                p => (uint)RandomUnsigned(p)
            ),
            ["uint64"] = new KindCodec<ulong>(
                v => (ulong)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteUInt64(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out ulong v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadUInt64(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (ulong v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatUInt64(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseUInt64,
                (a, b) => a == b,
                p => RandomUnsigned(p)
            ),
            ["uint128"] = new KindCodec<UInt128>(
                v => (UInt128)KindCodec.ParseInt(v),
                (o, v) =>
                {
                    new MessagePackWriter(o).WriteUInt128(v);
                    return WireReason.None;
                },
                (ReadOnlySpan<byte> i, out UInt128 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadUInt128(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                (UInt128 v, Span<byte> d, out int w) =>
                {
                    w = JsonNumbers.FormatUInt128(v, d);
                    return WireReason.None;
                },
                JsonNumbers.ParseUInt128,
                (a, b) => a == b,
                p => (UInt128)RandomUnsignedWide(p)
            ),
            ["binary16"] = new KindCodec<Half>(
                v => BitConverter.UInt16BitsToHalf((ushort)KindCodec.ParseBits(v)),
                (o, v) => new MessagePackWriter(o).WriteBinary16(v),
                (ReadOnlySpan<byte> i, out Half v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadBinary16(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatBinary16,
                JsonNumbers.ParseBinary16,
                (a, b) => BitConverter.HalfToUInt16Bits(a) == BitConverter.HalfToUInt16Bits(b),
                p => BitConverter.UInt16BitsToHalf((ushort)(p.NextUInt64() & 0xbfff))
            ),
            ["binary32"] = new KindCodec<float>(
                v => BitConverter.UInt32BitsToSingle((uint)KindCodec.ParseBits(v)),
                (o, v) => new MessagePackWriter(o).WriteBinary32(v),
                (ReadOnlySpan<byte> i, out float v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadBinary32(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatBinary32,
                JsonNumbers.ParseBinary32,
                (a, b) => BitConverter.SingleToUInt32Bits(a) == BitConverter.SingleToUInt32Bits(b),
                p => BitConverter.UInt32BitsToSingle((uint)(p.NextUInt64() & 0xbfffffff))
            ),
            ["binary64"] = new KindCodec<double>(
                v => BitConverter.UInt64BitsToDouble((ulong)KindCodec.ParseBits(v)),
                (o, v) => new MessagePackWriter(o).WriteBinary64(v),
                (ReadOnlySpan<byte> i, out double v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadBinary64(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatBinary64,
                JsonNumbers.ParseBinary64,
                (a, b) => BitConverter.DoubleToUInt64Bits(a) == BitConverter.DoubleToUInt64Bits(b),
                p => BitConverter.UInt64BitsToDouble(p.NextUInt64() & 0xbfffffffffffffff)
            ),
            ["binary128"] = new KindCodec<Binary128>(
                v => new Binary128(KindCodec.ParseBits(v)),
                (o, v) => new MessagePackWriter(o).WriteBinary128(v),
                (ReadOnlySpan<byte> i, out Binary128 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadBinary128(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatBinary128,
                JsonNumbers.ParseBinary128,
                (a, b) => a.Equals(b),
                p => new Binary128(p.NextUInt128() & ~(UInt128.One << 126))
            ),
            ["decimal32"] = new KindCodec<Decimal32>(
                v => DecimalValues.Decimal32(v),
                (o, v) => new MessagePackWriter(o).WriteDecimal32(v),
                (ReadOnlySpan<byte> i, out Decimal32 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadDecimal32(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatDecimal32,
                JsonNumbers.ParseDecimal32,
                (a, b) => Decimal32.EncodeBinary(a) == Decimal32.EncodeBinary(b),
                p => OtDecimalRandom.Decimal32(p)
            ),
            ["decimal64"] = new KindCodec<Decimal64>(
                v => DecimalValues.Decimal64(v),
                (o, v) => new MessagePackWriter(o).WriteDecimal64(v),
                (ReadOnlySpan<byte> i, out Decimal64 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadDecimal64(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatDecimal64,
                JsonNumbers.ParseDecimal64,
                (a, b) => Decimal64.EncodeBinary(a) == Decimal64.EncodeBinary(b),
                p => OtDecimalRandom.Decimal64(p)
            ),
            ["decimal128"] = new KindCodec<Decimal128>(
                v => DecimalValues.Decimal128(v),
                (o, v) => new MessagePackWriter(o).WriteDecimal128(v),
                (ReadOnlySpan<byte> i, out Decimal128 v) =>
                {
                    var r = new MessagePackReader(i);
                    var x = r.ReadDecimal128(out v);
                    return x == WireReason.None ? r.Finish() : x;
                },
                JsonNumbers.FormatDecimal128,
                JsonNumbers.ParseDecimal128,
                (a, b) => Decimal128.EncodeBinary(a) == Decimal128.EncodeBinary(b),
                p => OtDecimalRandom.Decimal128(p)
            ),
        };

    private static KindCodec<long> Int64Codec() =>
        new(
            v =>
                v.TryGetProperty("nanoseconds", out _)
                    ? throw new InvalidOperationException("nanoseconds value")
                    : (long)KindCodec.ParseInt(v),
            (o, v) =>
            {
                new MessagePackWriter(o).WriteInt64(v);
                return WireReason.None;
            },
            (ReadOnlySpan<byte> i, out long v) =>
            {
                var r = new MessagePackReader(i);
                var x = r.ReadInt64(out v);
                return x == WireReason.None ? r.Finish() : x;
            },
            (long v, Span<byte> d, out int w) =>
            {
                w = JsonNumbers.FormatInt64(v, d);
                return WireReason.None;
            },
            JsonNumbers.ParseInt64,
            (a, b) => a == b,
            p => RandomSigned(p)
        );

    private static long RandomSigned(Prng prng)
    {
        var magnitude = (long)(prng.NextUInt64() >> prng.Next(64));
        return (prng.NextUInt64() & 1) == 0 ? magnitude : ~magnitude;
    }

    private static ulong RandomUnsigned(Prng prng) => prng.NextUInt64() >> prng.Next(64);

    private static BigInteger RandomWide(Prng prng)
    {
        var magnitude = (BigInteger)(prng.NextUInt128() >> (1 + prng.Next(127)));
        return (prng.NextUInt64() & 1) == 0 ? magnitude : -magnitude - 1;
    }

    private static BigInteger RandomUnsignedWide(Prng prng) => prng.NextUInt128() >> prng.Next(128);
}

/// <summary>Decimal values of the vector format: a datum (sign, coefficient, exponent), or raw bits for a value that is no datum.</summary>
internal static class OtDecimalRandom
{
    internal static System.Numerics.Decimal32 Decimal32(Prng prng)
    {
        Draw(prng, 7, -101, 90, out var negative, out var coefficient, out var exponent);
        _ = OtDecimal.TryCreateDecimal32(negative, coefficient, exponent, out var value);
        return value;
    }

    internal static System.Numerics.Decimal64 Decimal64(Prng prng)
    {
        Draw(prng, 16, -398, 369, out var negative, out var coefficient, out var exponent);
        _ = OtDecimal.TryCreateDecimal64(negative, coefficient, exponent, out var value);
        return value;
    }

    internal static System.Numerics.Decimal128 Decimal128(Prng prng)
    {
        Draw(prng, 34, -6176, 6111, out var negative, out var coefficient, out var exponent);
        _ = OtDecimal.TryCreateDecimal128(negative, coefficient, exponent, out var value);
        return value;
    }

    /// <summary>A datum with a coefficient of one to p digits and an exponent that is often near zero, sometimes anywhere; never a negative zero.</summary>
    internal static void Draw(
        Prng prng,
        int digits,
        int minExponent,
        int maxExponent,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        var length = prng.Between(1, digits);
        coefficient =
            prng.NextUInt128()
            % UInt128.Parse("1" + new string('0', length), CultureInfo.InvariantCulture);
        exponent =
            prng.Next(3) == 0
                ? prng.Between(minExponent, maxExponent)
                : prng.Between(Math.Max(minExponent, -12), Math.Min(maxExponent, 12));
        negative = coefficient != 0 && (prng.NextUInt64() & 1) == 1;
    }
}

internal static class DecimalValues
{
    internal static Decimal32 Decimal32(JsonElement v)
    {
        if (v.TryGetProperty("bits", out _))
        {
            return System.Numerics.Decimal32.DecodeBinary((uint)KindCodec.ParseBits(v));
        }

        Datum(v, out var negative, out var coefficient, out var exponent);
        Require(OtDecimal.TryCreateDecimal32(negative, coefficient, exponent, out var value));
        return value;
    }

    internal static Decimal64 Decimal64(JsonElement v)
    {
        if (v.TryGetProperty("bits", out _))
        {
            return System.Numerics.Decimal64.DecodeBinary((ulong)KindCodec.ParseBits(v));
        }

        Datum(v, out var negative, out var coefficient, out var exponent);
        Require(OtDecimal.TryCreateDecimal64(negative, coefficient, exponent, out var value));
        return value;
    }

    internal static Decimal128 Decimal128(JsonElement v)
    {
        if (v.TryGetProperty("bits", out _))
        {
            return System.Numerics.Decimal128.DecodeBinary(KindCodec.ParseBits(v));
        }

        Datum(v, out var negative, out var coefficient, out var exponent);
        Require(OtDecimal.TryCreateDecimal128(negative, coefficient, exponent, out var value));
        return value;
    }

    internal static void Datum(
        JsonElement v,
        out bool negative,
        out UInt128 coefficient,
        out int exponent
    )
    {
        negative = v.GetProperty("sign").GetInt32() == 1;
        coefficient = UInt128.Parse(
            v.GetProperty("coefficient").GetString()!,
            CultureInfo.InvariantCulture
        );
        exponent = v.GetProperty("exponent").GetInt32();
    }

    private static void Require(WireReason reason)
    {
        if (reason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"The vector holds a value that is no datum of its kind ({reason.ToCode()})."
            );
        }
    }
}
