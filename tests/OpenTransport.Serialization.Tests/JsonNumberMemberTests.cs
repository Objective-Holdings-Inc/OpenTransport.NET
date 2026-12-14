// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Numerics;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The number members of <see cref="JsonWriter"/> and <see cref="JsonReader"/>: the text of the formatters, the refusals of the parsers.</summary>
internal sealed class JsonNumberMemberTests
{
    private static string Json(WriteBody body)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(output);
        Expect.That(body(ref writer) == WireReason.None, "write");
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private delegate WireReason WriteBody(ref JsonWriter writer);

    [Test]
    public void TheIntegerWritersWriteTheCanonicalText()
    {
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteInt8(sbyte.MinValue);
                    return WireReason.None;
                }
            ) == "-128",
            "int8"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteInt16(short.MaxValue);
                    return WireReason.None;
                }
            ) == "32767",
            "int16"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteInt32(-1);
                    return WireReason.None;
                }
            ) == "-1",
            "int32"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteInt64(long.MinValue);
                    return WireReason.None;
                }
            ) == "-9223372036854775808",
            "int64"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteInt128(Int128.MinValue);
                    return WireReason.None;
                }
            ) == "-170141183460469231731687303715884105728",
            "int128"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteUInt8(255);
                    return WireReason.None;
                }
            ) == "255",
            "uint8"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteUInt16(ushort.MaxValue);
                    return WireReason.None;
                }
            ) == "65535",
            "uint16"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteUInt32(uint.MaxValue);
                    return WireReason.None;
                }
            ) == "4294967295",
            "uint32"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteUInt64(ulong.MaxValue);
                    return WireReason.None;
                }
            ) == "18446744073709551615",
            "uint64"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                {
                    w.WriteUInt128(UInt128.MaxValue);
                    return WireReason.None;
                }
            ) == "340282366920938463463374607431768211455",
            "uint128"
        );
    }

    [Test]
    public void TheFloatAndDecimalWritersWriteTheCanonicalTextAndRefuseWhatTheWireRefuses()
    {
        Expect.That(Json((ref JsonWriter w) => w.WriteBinary16(Half.One)) == "1", "binary16");
        Expect.That(Json((ref JsonWriter w) => w.WriteBinary32(0.1f)) == "0.1", "binary32");
        Expect.That(Json((ref JsonWriter w) => w.WriteBinary64(1e21)) == "1e+21", "binary64");
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                    w.WriteBinary128(new Binary128(new UInt128(0x3fff000000000000UL, 0)))
            ) == "1",
            "binary128"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                    w.WriteDecimal32(
                        Decimal32.Parse("1.50", System.Globalization.CultureInfo.InvariantCulture)
                    )
            ) == "1.50",
            "decimal32"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                    w.WriteDecimal64(
                        Decimal64.Parse("-0.001", System.Globalization.CultureInfo.InvariantCulture)
                    )
            ) == "-0.001",
            "decimal64"
        );
        Expect.That(
            Json(
                (ref JsonWriter w) =>
                    w.WriteDecimal128(
                        Decimal128.Parse("1E+3", System.Globalization.CultureInfo.InvariantCulture)
                    )
            ) == "1E+3",
            "decimal128"
        );

        var output = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(output);
        Expect.That(writer.WriteBinary64(double.NaN) == WireReason.NonFinite, "NaN is non-finite");
        Expect.That(
            writer.WriteBinary16(Half.PositiveInfinity) == WireReason.NonFinite,
            "infinity is non-finite"
        );
        Expect.That(
            writer.WriteDecimal128(Decimal128.NaN) == WireReason.NonFinite,
            "decimal NaN is non-finite"
        );
        Expect.That(output.WrittenCount == 0, "a refusal writes nothing");
    }

    [Test]
    public void TheReadersParseTheTokenOfTheirKindAndRefuseTheRest()
    {
        var reader = new JsonReader("[-128,65535,\"1\",300,1.5,1e2]"u8);
        Expect.That(reader.ReadArrayStart(out _) == WireReason.None, "open");
        Expect.That(reader.ReadInt8(out var a) == WireReason.None && a == -128, "int8");
        Expect.That(reader.ReadArrayNext(out _) == WireReason.None, "next");
        Expect.That(reader.ReadUInt16(out var b) == WireReason.None && b == 65535, "uint16");
        Expect.That(reader.ReadArrayNext(out _) == WireReason.None, "next");
        Expect.That(
            reader.ReadInt32(out var c) == WireReason.WrongType && c == 0,
            "a string is wrong-type"
        );

        var tooBig = new JsonReader("300"u8);
        Expect.That(tooBig.ReadInt8(out var d) == WireReason.Range && d == 0, "300 is out of int8");
        var fraction = new JsonReader("1.5"u8);
        Expect.That(
            fraction.ReadInt64(out _) == WireReason.NonCanonicalText,
            "a fraction in an integer"
        );
        var exponent = new JsonReader("1e2"u8);
        Expect.That(
            exponent.ReadBinary64(out _) == WireReason.NonCanonicalText,
            "1e2 is not the text of 100"
        );
        var decimalText = new JsonReader("1.50"u8);
        Expect.That(
            decimalText.ReadDecimal128(out var e) == WireReason.None
                && Decimal128.EncodeBinary(e)
                    == Decimal128.EncodeBinary(
                        Decimal128.Parse("1.50", System.Globalization.CultureInfo.InvariantCulture)
                    ),
            "the cohort is kept"
        );
        var empty = new JsonReader(ReadOnlySpan<byte>.Empty);
        Expect.That(empty.ReadInt32(out _) == WireReason.UnderRead, "empty");
    }
}
