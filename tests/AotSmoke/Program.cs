// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Linq;
using System.Numerics;
using OpenTransport.Serialization;

// A self-check of the codecs (numeric and non-numeric kinds) that runs as a Native AOT binary: a few vectors embedded as data, no
// reflection, no file access. It exits 0 when every check holds.
var failures = 0;

// int32: the largest value is the uint 32 format, and the int 32 format of a non-negative value is refused.
Golden(
    "int32 2147483647",
    "ce7fffffff",
    "2147483647",
    (ref MessagePackReader r) => r.ReadInt32(out var v) == WireReason.None && v == int.MaxValue,
    JsonNumbers.ParseInt32(Utf8("2147483647"), out var i32) == WireReason.None
        && i32 == int.MaxValue
);
Refusal(
    "int32 non-shortest",
    "d27fffffff",
    (ref MessagePackReader r) => r.ReadInt32(out _),
    WireReason.NonShortest
);

// int128 and uint128 use fixext 16 whatever the value.
Golden(
    "int128 minimum",
    "d81580000000000000000000000000000000",
    "-170141183460469231731687303715884105728",
    (ref MessagePackReader r) => r.ReadInt128(out var v) == WireReason.None && v == Int128.MinValue,
    JsonNumbers.ParseInt128(Utf8("-170141183460469231731687303715884105728"), out var i128)
        == WireReason.None
        && i128 == Int128.MinValue
);

// binary64: shortest text in the ECMAScript layout, never the .NET exponent layout.
Golden(
    "binary64 0.1",
    "cb3fb999999999999a",
    "0.1",
    (ref MessagePackReader r) => r.ReadBinary64(out var v) == WireReason.None && v == 0.1,
    JsonNumbers.ParseBinary64(Utf8("0.1"), out var d) == WireReason.None && d == 0.1
);
Check(
    "binary64 1E+21 refused",
    JsonNumbers.ParseBinary64(Utf8("1E+21"), out _) == WireReason.NonCanonicalText
);
Refusal(
    "binary64 NaN",
    "cb7ff8000000000000",
    (ref MessagePackReader r) => r.ReadBinary64(out _),
    WireReason.NonFinite
);

// binary128 has no runtime type: its text goes through the big-integer search.
Check(
    "binary128 largest finite",
    Binary128Text("7ffeffffffffffffffffffffffffffff") == "1.189731495357231765085759326628007e+4932"
);
Check(
    "binary128 smallest subnormal",
    Binary128Text("00000000000000000000000000000001") == "6e-4966"
);
Check(
    "binary128 text parses back",
    JsonNumbers.ParseBinary128(Utf8("0.1"), out var q) == WireReason.None
        && q.Bits
            == UInt128.Parse(
                "3ffb999999999999999999999999999a",
                System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture
            )
);

// decimal128 keeps its cohort; negative zero is refused on read.
Golden(
    "decimal128 1.50",
    "d812303c0000000000000000000000000096",
    "1.50",
    (ref MessagePackReader r) =>
        r.ReadDecimal128(out var v) == WireReason.None
        && Decimal128.EncodeBinary(v)
            == Decimal128.EncodeBinary(
                Decimal128.Parse("1.50", System.Globalization.CultureInfo.InvariantCulture)
            ),
    JsonNumbers.ParseDecimal128(Utf8("1.50"), out var dec) == WireReason.None
        && Decimal128.EncodeBinary(dec)
            == Decimal128.EncodeBinary(
                Decimal128.Parse("1.50", System.Globalization.CultureInfo.InvariantCulture)
            )
);
Refusal(
    "decimal128 negative zero",
    "d812b0400000000000000000000000000000",
    (ref MessagePackReader r) => r.ReadDecimal128(out _),
    WireReason.NegativeZero
);
Check(
    "decimal128 1E-7 text",
    JsonNumbers.ParseDecimal128(Utf8("0.0000001"), out _) == WireReason.NonCanonicalText
);

// decimal64 large form.
Golden(
    "decimal64 9999999999999999",
    "d7136c7386f26fc0ffff",
    "9999999999999999",
    (ref MessagePackReader r) =>
        r.ReadDecimal64(out var v) == WireReason.None
        && Decimal64.EncodeBinary(v) == 0x6c7386f26fc0ffffUL,
    JsonNumbers.ParseDecimal64(Utf8("9999999999999999"), out var dec64) == WireReason.None
        && Decimal64.EncodeBinary(dec64) == 0x6c7386f26fc0ffffUL
);

// exact arithmetic with one rounding: 1 / 8 at two places, ties away from zero, is 0.13.
OtDecimal.TryCreateDecimal128(false, 1, 0, out var one);
OtDecimal.TryCreateDecimal128(false, 8, 0, out var eight);
OtDecimal.TryCreateDecimal128(false, 1, -2, out var cent);
Check(
    "decimal128 1/8",
    OtDecimal.Divide(one, eight, cent, MidpointRounding.AwayFromZero, out var eighth)
        == WireReason.None
        && OtDecimal.GetDatum(eighth, out var neg, out var coefficient, out var exponent)
            == WireReason.None
        && !neg
        && coefficient == 13
        && exponent == -2
);

// string: the canonical escapes, shortest headers, strict UTF-8 and no unpaired surrogate.
Golden(
    "string quote and backslash",
    "a56122625c63",
    "\"a\\\"b\\\\c\"",
    (ref MessagePackReader r) =>
        r.ReadString(out var v) == WireReason.None && v.ToString() == "a\"b\\c",
    JsonString("\"a\\\"b\\\\c\"") == "a\"b\\c"
);
Check("string control escape", JsonString("\"\\u001f\\u0000\"") == "\u001f\u0000");
Check("string upper-case escape refused", JsonReason("\"\\u001F\"") == WireReason.NonCanonicalText);
Check("string escaped solidus refused", JsonReason("\"a\\/b\"") == WireReason.NonCanonicalText);
Refusal(
    "string overlong utf-8",
    "a2c080",
    (ref MessagePackReader r) => r.ReadString(out _),
    WireReason.InvalidUtf8
);
Refusal(
    "string non-shortest header",
    "d90568656c6c6f",
    (ref MessagePackReader r) => r.ReadString(out _),
    WireReason.NonShortest
);
{
    var buffer = new ArrayBufferWriter<byte>();
    Check(
        "string unpaired surrogate refused",
        new MessagePackWriter(buffer).WriteString("\ud800".AsSpan()) == WireReason.UnpairedSurrogate
            && new JsonWriter(buffer).WriteString("\ud800".AsSpan()) == WireReason.UnpairedSurrogate
            && buffer.WrittenCount == 0
    );
}

// bytes: bin on MessagePack, padded base64 with zero unused bits on JSON.
Golden(
    "bytes AB",
    "c4024142",
    "\"QUI=\"",
    (ref MessagePackReader r) =>
        r.ReadBytes(out var v) == WireReason.None && v.SequenceEqual("AB"u8),
    new JsonReader(Utf8("\"QUI=\"")).ReadBytes(out var bytes) == WireReason.None
        && bytes!.AsSpan().SequenceEqual("AB"u8)
);
Check(
    "bytes unused bits refused",
    new JsonReader(Utf8("\"QR==\"")).ReadBytes(out _) == WireReason.NonCanonicalText
);

// uuid: fixext 16 with code 0x11 in RFC 9562 order; lowercase text on JSON.
Golden(
    "uuid byte order",
    "d811000102030405060708090a0b0c0d0e0f",
    "\"00010203-0405-0607-0809-0a0b0c0d0e0f\"",
    (ref MessagePackReader r) =>
        r.ReadUuid(out var v) == WireReason.None
        && v == Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"),
    new JsonReader(Utf8("\"00010203-0405-0607-0809-0a0b0c0d0e0f\"")).ReadUuid(out var uuid)
        == WireReason.None
        && uuid == Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f")
);
Check(
    "uuid uppercase refused",
    WireUuid.Parse(Utf8("123E4567-E89B-42D3-A456-426614174000"), out _)
        == WireReason.NonCanonicalText
);

// uri: a str, the text as it is (OT-WIRE-420); a relative reference and a name of the exclusion list are refused.
Golden(
    "uri is its text",
    "b768747470733a2f2f6578616d706c652e636f6d2f612f62",
    "\"https://example.com/a/b\"",
    (ref MessagePackReader r) =>
        r.ReadUri(out var v) == WireReason.None && v!.OriginalString == "https://example.com/a/b",
    new JsonReader(Utf8("\"https://example.com\"")).ReadUri(out var uri) == WireReason.None
        && uri!.OriginalString == "https://example.com"
);
Check(
    "uri relative reference refused",
    new JsonReader(Utf8("\"/a/b\"")).ReadUri(out _) == WireReason.NonCanonicalText
);
Check(
    "uri excluded scheme refused",
    new JsonReader(Utf8("\"file://h/p\"")).ReadUri(out _) == WireReason.NonCanonicalText
);

// date, time and datetime: strict RFC 3339 text, six fraction digits, Z for a zero offset.
Golden(
    "datetime with offset",
    "d920323032362d31312d31355431343a33303a30302e3132333435362b30353a3330",
    "\"2026-11-15T14:30:00.123456+05:30\"",
    (ref MessagePackReader r) =>
        r.ReadDateTime(out var v) == WireReason.None
        && v.Offset == TimeSpan.FromMinutes(330)
        && v.Ticks % 10_000_000 == 1_234_560,
    new JsonReader(Utf8("\"2026-11-15T14:30:00.123456+05:30\"")).ReadDateTime(out var instant)
        == WireReason.None
        && instant.UtcTicks
            == new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero).UtcTicks + 1_234_560
);
Check(
    "datetime zero offset is Z",
    WireTimes.ParseDateTime(Utf8("2026-11-15T14:30:00.000000+00:00"), out _)
        == WireReason.NonCanonicalText
);
Check(
    "datetime instant before year 1",
    WireTimes.ParseDateTime(Utf8("0001-01-01T00:00:00.000000+01:00"), out _) == WireReason.Range
);
Check(
    "datetime sub-microsecond refused",
    WireTimes.FormatDateTime(
        new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero).AddTicks(5),
        new byte[WireTimes.DateTimeMaxLength],
        out _
    ) == WireReason.SubMicrosecond
);
Check(
    "date leap day",
    WireTimes.ParseDate(Utf8("2024-02-29"), out var leap) == WireReason.None
        && leap == new DateOnly(2024, 2, 29)
        && WireTimes.ParseDate(Utf8("2026-02-29"), out _) == WireReason.NonCanonicalText
);
Check(
    "time",
    WireTimes.ParseTime(Utf8("23:59:59.999999"), out _) == WireReason.None
        && WireTimes.ParseTime(Utf8("24:00:00.000000"), out _) == WireReason.NonCanonicalText
);

// list and map: shortest headers, depth 64, keys in UTF-8 order, no duplicate.
{
    var reader = new MessagePackReader(Convert.FromHexString("93010203"));
    var ok = reader.ReadArrayHeader(out var count) == WireReason.None && count == 3;
    for (var i = 0; ok && i < count; i++)
    {
        ok = reader.ReadInt32(out var item) == WireReason.None && item == i + 1;
    }

    reader.EndContainer();
    Check("list of int32", ok && reader.Finish() == WireReason.None);
}

Refusal(
    "list non-shortest header",
    "dc00020102",
    (ref MessagePackReader r) => r.ReadArrayHeader(out _),
    WireReason.NonShortest
);
Refusal(
    "list depth 65",
    string.Concat(Enumerable.Repeat("91", 64)) + "90",
    (ref MessagePackReader r) =>
    {
        var reason = WireReason.None;
        for (var i = 0; i < 65 && reason == WireReason.None; i++)
        {
            reason = r.ReadArrayHeader(out _);
        }

        return reason;
    },
    WireReason.Depth
);
Check("map key order", MapReason("82a16101a16102") == WireReason.DuplicateKey);
Check("map keys out of order", MapReason("82a16201a16102") == WireReason.UnsortedKey);
Check("map keys in order", MapReason("82a16101a16202") == WireReason.None);
Check(
    "map keys in UTF-8 order, not UTF-16",
    MapKeyOrder.Compare("\uff21", char.ConvertFromUtf32(0x10400)) < 0
);
{
    var reader = new JsonReader(Utf8("{\"a\":[1,2],\"b\":null}"));
    var ok = reader.ReadObjectStart(out var more) == WireReason.None && more;
    WireString none = default;
    WireString key = default;
    WireString second = default;
    ok = ok && reader.ReadMapKey(0, none, out key) == WireReason.None && key.Equals("a"u8);
    ok = ok && reader.ReadArrayStart(out var items) == WireReason.None && items;
    ok =
        ok
        && reader.ReadNumber(out var firstToken) == WireReason.None
        && firstToken.SequenceEqual("1"u8);
    ok = ok && reader.ReadArrayNext(out items) == WireReason.None && items;
    ok = ok && reader.ReadNumber(out _) == WireReason.None;
    ok = ok && reader.ReadArrayNext(out items) == WireReason.None && !items;
    ok = ok && reader.ReadObjectNext(out more) == WireReason.None && more;
    ok = ok && reader.ReadMapKey(1, key, out second) == WireReason.None && second.Equals("b"u8);
    ok = ok && reader.ReadNullable(out var isNull) == WireReason.None && isNull;
    ok = ok && reader.ReadObjectNext(out more) == WireReason.None && !more;
    Check("json object with a list and a null", ok && reader.Finish() == WireReason.None);
}

// a map with uuid keys (OT-WIRE-513): fixext 16 keys and canonical text keys, ascending by the 16 bytes.
{
    const string Nil = "00000000000000000000000000000000";
    const string V4 = "123e4567e89b42d3a456426614174000";
    const string MaxSigned = "7fffffffffffffffffffffffffffffff";
    const string MinNegative = "80000000000000000000000000000000";
    Check(
        "uuid keys in order",
        UuidMapReason("83d811" + Nil + "01d811" + V4 + "02d811" + MinNegative + "03")
            == WireReason.None
    );
    Check(
        "uuid keys repeated",
        UuidMapReason("82d811" + V4 + "01d811" + V4 + "02") == WireReason.DuplicateKey
    );
    Check(
        "uuid keys out of order",
        UuidMapReason("82d811" + V4 + "01d811" + Nil + "02") == WireReason.UnsortedKey
    );
    Check(
        "uuid keys 0x80 after 0x7f",
        UuidMapReason("82d811" + MinNegative + "01d811" + MaxSigned + "02")
            == WireReason.UnsortedKey
    );
    Check(
        "uuid key as text on MessagePack",
        UuidMapReason(
            "81d924313233653435"
                + "36372d653839622d343264332d613435362d343236363134313734303030"
                + "01"
        ) == WireReason.WrongType
    );
    Check(
        "uuid key with another ext code",
        UuidMapReason("81d812" + Nil + "01") == WireReason.ExtMismatch
    );
    Check(
        "uuid keys on JSON",
        UuidJsonReason(
            "{\"00000000-0000-0000-0000-000000000000\":1,\"123e4567-e89b-42d3-a456-426614174000\":2}"
        ) == WireReason.None
    );
    Check(
        "uuid key in upper case on JSON",
        UuidJsonReason("{\"123E4567-E89B-42D3-A456-426614174000\":1}")
            == WireReason.NonCanonicalText
    );
    Check(
        "uuid keys out of order on JSON",
        UuidJsonReason(
            "{\"80000000-0000-0000-0000-000000000000\":1,\"7fffffff-ffff-ffff-ffff-ffffffffffff\":2}"
        ) == WireReason.UnsortedKey
    );
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        var first = Guid.Parse("00000000-0000-0000-0000-000000000000");
        var second = Guid.Parse("80000000-0000-0000-0000-000000000000");
        var ok = writer.WriteMapHeader(2) == WireReason.None;
        ok = ok && writer.WriteMapUuidKey(0, default, first) == WireReason.None;
        writer.WriteInt32(1);
        ok = ok && writer.WriteMapUuidKey(1, first, second) == WireReason.None;
        writer.WriteInt32(2);
        writer.EndContainer();
        Check(
            "uuid keys written",
            ok
                && Convert.ToHexStringLower(buffer.WrittenSpan)
                    == "82d811" + Nil + "01d811" + MinNegative + "02"
        );
    }
}

Check("json whitespace refused", JsonReason("[ 1]", array: true) == WireReason.Syntax);

// nullable, boolean, enums.
{
    var reader = new MessagePackReader(Convert.FromHexString("c0"));
    Check("nullable nil", reader.ReadNullable(out var isNull) == WireReason.None && isNull);
    var boolean = new MessagePackReader(Convert.FromHexString("01"));
    Check("boolean wrong type", boolean.ReadBoolean(out _) == WireReason.WrongType);
}

Check(
    "enum and flags",
    WireEnums.CheckEnum(5, [1, 2, 5]) == WireReason.None
        && WireEnums.CheckEnum(3, [1, 2, 5]) == WireReason.UndeclaredEnum
        && WireEnums.CheckFlags((byte)5, [1, 2, 4]) == WireReason.None
        && WireEnums.CheckFlags((byte)8, [1, 2, 4]) == WireReason.FlagsMask
);

// duration: int64 microseconds; a TimeSpan holds only part of the range.
Check(
    "duration range",
    WireDuration.TryToTimeSpan(long.MaxValue, out _) == WireReason.Range
        && WireDuration.TryToTimeSpan(1_000_000, out var second1) == WireReason.None
        && second1 == TimeSpan.FromSeconds(1)
);

// objects: members in position order, every member written, the first fault in the text decides (OT-WIRE-526).
{
    const string Flat5Text =
        "{\"alpha\":7,\"beta\":\"x\",\"delta\":1,\"epsilon\":5,\"gamma\":\"g\"}";
    Check("object read", ObjectProbe.Flat5(Flat5Text) == WireReason.None);
    Check("object written back", ObjectProbe.WriteFlat5(7, "x", 5, "g") == Flat5Text);
    Check(
        "object member order",
        ObjectProbe.Flat5("{\"gamma\":\"g\",\"epsilon\":5,\"delta\":1,\"beta\":\"x\",\"alpha\":7}")
            == WireReason.MemberOrder
    );
    Check(
        "object unknown member",
        ObjectProbe.Flat5(Flat5Text[..^1] + ",\"zeta\":0}") == WireReason.UnknownMember
    );
    Check(
        "object repeated member",
        ObjectProbe.Flat5("{\"alpha\":7,\"alpha\":7}") == WireReason.DuplicateKey
    );
    Check(
        "object missing member",
        ObjectProbe.Flat5("{\"alpha\":7,\"beta\":\"x\",\"delta\":1,\"epsilon\":5}")
            == WireReason.MissingMember
    );
    Check(
        "object escaped name",
        ObjectProbe.Flat5("{\"\\u0061lpha\":7}") == WireReason.EscapedName
    );
    Check(
        "object name in another case",
        ObjectProbe.Flat5("{\"Alpha\":7}") == WireReason.UnknownMember
    );
    Check(
        "object null in a member that is not nullable",
        ObjectProbe.Flat5("{\"alpha\":null}") == WireReason.NullNotAllowed
    );
    Check("object as an array", ObjectProbe.Flat5("[7]") == WireReason.WrongType);
}

// unions: $type first, then the members of the case (OT-WIRE-530, OT-WIRE-531).
{
    Check(
        "union circle",
        ObjectProbe.Figure("{\"$type\":\"circle\",\"label\":null,\"radius\":5}") == WireReason.None
    );
    Check("union written", ObjectProbe.WriteSquare(3) == "{\"$type\":\"square\",\"side\":3}");
    Check(
        "union type not first",
        ObjectProbe.Figure("{\"side\":3,\"$type\":\"square\"}") == WireReason.UnionTag
    );
    Check(
        "union undeclared case",
        ObjectProbe.Figure("{\"$type\":\"triangle\",\"side\":3}") == WireReason.UnionTag
    );
    Check("union empty object", ObjectProbe.Figure("{}") == WireReason.UnionTag);
}

// json trees: integers and binary64 numbers, keys in UTF-8 order, an integral number is never a float (OT-WIRE-540, OT-WIRE-541).
{
    const string Tree = "{\"B\":1,\"a\":{\"x\":null},\"\u00e9\":[0.5,true,\"s\\n\"]}";
    Check("json tree round trip", ObjectProbe.TreeRoundTrip(Tree) == Tree);
    Check(
        "json tree unsorted keys",
        ObjectProbe.TreeReason("{\"b\":1,\"a\":2}") == WireReason.UnsortedKey
    );
    Check(
        "json tree repeated key",
        ObjectProbe.TreeReason("{\"a\":1,\"a\":2}") == WireReason.DuplicateKey
    );
    Check("json tree 1.0", ObjectProbe.TreeReason("1.0") == WireReason.NonCanonicalText);
    Check("json tree -0", ObjectProbe.TreeReason("-0") == WireReason.NonCanonicalText);
    Check(
        "json tree int64 overflow",
        ObjectProbe.TreeReason("9223372036854775808") == WireReason.Range
    );
    Check("json tree depth 65", ObjectProbe.TreeReason(new string('[', 65)) == WireReason.Depth);
    Check(
        "json tree depth 64",
        ObjectProbe.TreeReason(new string('[', 64) + new string(']', 64)) == WireReason.None
    );
    Check("json tree integral double", ObjectProbe.WriteNumber(1.0) == WireReason.IntegralDouble);
    Check("json tree negative zero", ObjectProbe.WriteNumber(-0.0) == WireReason.IntegralDouble);
    Check("json tree NaN", ObjectProbe.WriteNumber(double.NaN) == WireReason.NonFinite);
    Check("json tree number", ObjectProbe.WriteNumber(0.1) == WireReason.None);
    Check(
        "json tree object keys sorted by UTF-8 bytes",
        ObjectProbe.SortedKeys("\uff21", char.ConvertFromUtf32(0x10400)) == "\uff21,\ud801\udc00"
    );
}

// objects, unions and json trees on MessagePack: positional arrays, the tag is the rank of the case id (design lock D19).
{
    const string Flat5Bytes = "9507a178d5183c0005a167";
    Check("msgpack object read", ObjectProbe.PackedFlat5(Flat5Bytes) == WireReason.None);
    Check(
        "msgpack object written back",
        ObjectProbe.WritePackedFlat5(7, "x", 5, "g") == Flat5Bytes
    );
    Check("msgpack object as a map", ObjectProbe.PackedFlat5("81a16101") == WireReason.WrongType);
    Check(
        "msgpack object short by one",
        ObjectProbe.PackedFlat5("9401c0d5183c00c0") == WireReason.MissingMember
    );
    Check(
        "msgpack object long by one",
        ObjectProbe.PackedFlat5("9601c0d5183c00c0a16700") == WireReason.UnknownMember
    );
    Check(
        "msgpack object nil in a member that is not nullable",
        ObjectProbe.PackedFlat5("95c0c0d5183c00c0a167") == WireReason.NullNotAllowed
    );
    Check("msgpack union circle", ObjectProbe.PackedFigure("9300a16305") == WireReason.None);
    Check("msgpack union written", ObjectProbe.WritePackedSquare(3) == "920103");
    Check("msgpack union empty array", ObjectProbe.PackedFigure("90") == WireReason.UnionTag);
    Check(
        "msgpack union string tag",
        ObjectProbe.PackedFigure("92a6636972636c6501") == WireReason.UnionTag
    );
    Check(
        "msgpack union undeclared tag",
        ObjectProbe.PackedFigure("920201") == WireReason.UnionTag
    );
    Check(
        "msgpack union case array short",
        ObjectProbe.PackedFigure("9200c0") == WireReason.MissingMember
    );
    Check(
        "msgpack union case array long",
        ObjectProbe.PackedFigure("9401030101") == WireReason.UnknownMember
    );
    const string PackedTree = "83a14201a16181a178c0a2c3a903";
    Check(
        "msgpack json tree round trip",
        ObjectProbe.PackedTreeRoundTrip(PackedTree) == PackedTree
    );
    Check(
        "msgpack json tree unsorted keys",
        ObjectProbe.PackedTreeReason("82a16201a16102") == WireReason.UnsortedKey
    );
    Check(
        "msgpack json tree repeated key",
        ObjectProbe.PackedTreeReason("82a16101a16102") == WireReason.DuplicateKey
    );
    Check(
        "msgpack json tree integral double",
        ObjectProbe.PackedTreeReason("cb3ff0000000000000") == WireReason.IntegralDouble
    );
    Check(
        "msgpack json tree int64 overflow",
        ObjectProbe.PackedTreeReason("cf8000000000000000") == WireReason.Range
    );
    Check("msgpack json tree bin", ObjectProbe.PackedTreeReason("c40100") == WireReason.WrongType);
    Check(
        "msgpack json tree depth 65",
        ObjectProbe.PackedTreeReason(string.Concat(Enumerable.Repeat("91", 64)) + "90")
            == WireReason.Depth
    );
    Check(
        "msgpack json tree integral write",
        ObjectProbe.WritePackedNumber(1.0) == WireReason.IntegralDouble
    );
    Check(
        "msgpack json tree 2^63 write",
        ObjectProbe.WritePackedNumber(9223372036854775808.0) == WireReason.Range
    );
    Check("msgpack json tree number write", ObjectProbe.WritePackedNumber(0.1) == WireReason.None);
}

// the codecs the generator wrote for AotContracts.cs, through their typed entry points.
OpenTransport.AotSmoke.GeneratedProbe.Run(Check);
OpenTransport.AotSmoke.GeneratedDtoProbe.Run(Check);

// the catalog the generator wrote for every contract type of this assembly, as a constant of the published binary.
OpenTransport.AotSmoke.CatalogProbe.Run(Check);

// the OpenAPI 3.2 emitter, published with the rest of the smoke binary.
OpenTransport.AotSmoke.OpenApiProbe.Run(Check);

// the session frame codec of OpenTransport.Session, published with the rest of the smoke binary.
OpenTransport.AotSmoke.SessionProbe.Run(Check);

// the reason codes are the vector codes.
Check("reason code", WireReason.NonCanonicalText.ToCode() == "non-canonical-text");

Console.WriteLine(
    failures == 0 ? "AotSmoke: all checks passed" : $"AotSmoke: {failures} checks failed"
);
return failures == 0 ? 0 : 1;

void Check(string name, bool ok)
{
    if (!ok)
    {
        failures++;
        Console.WriteLine($"FAILED {name}");
    }
}

void Golden(string name, string hex, string json, ReadRef read, bool jsonOk)
{
    var bytes = Convert.FromHexString(hex);
    var reader = new MessagePackReader(bytes);
    Check(name + " msgpack", read(ref reader) && reader.Finish() == WireReason.None);
    Check(name + " json", jsonOk);
}

void Refusal(string name, string hex, ReadReason read, WireReason expected)
{
    var reader = new MessagePackReader(Convert.FromHexString(hex));
    Check(name, read(ref reader) == expected);
}

static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text);

static string JsonString(string text) =>
    new JsonReader(Utf8(text)).ReadString(out var value) == WireReason.None
        ? value.ToString()
        : "<refused>";

static WireReason JsonReason(string text, bool array = false)
{
    var reader = new JsonReader(Utf8(text));
    if (array)
    {
        var reason = reader.ReadArrayStart(out _);
        return reason != WireReason.None ? reason : reader.ReadNumber(out _);
    }

    return reader.ReadString(out _);
}

static WireReason MapReason(string hex)
{
    var reader = new MessagePackReader(Convert.FromHexString(hex));
    var reason = reader.ReadMapHeader(out var count);
    WireString previous = default;
    WireString key = default;
    for (var i = 0; i < count && reason == WireReason.None; i++)
    {
        reason = reader.ReadMapKey(i, previous, out key);
        previous = key;
        if (reason == WireReason.None)
        {
            reason = reader.ReadInt32(out _);
        }
    }

    return reason;
}

static WireReason UuidMapReason(string hex)
{
    var reader = new MessagePackReader(Convert.FromHexString(hex));
    var reason = reader.ReadMapHeader(out var count);
    var previous = Guid.Empty;
    for (var i = 0; i < count && reason == WireReason.None; i++)
    {
        reason = reader.ReadMapUuidKey(i, previous, out var key);
        previous = key;
        if (reason == WireReason.None)
        {
            reason = reader.ReadInt32(out _);
        }
    }

    return reason;
}

static WireReason UuidJsonReason(string text)
{
    var reader = new JsonReader(Utf8(text));
    var reason = reader.ReadObjectStart(out var more);
    var previous = Guid.Empty;
    for (var i = 0; reason == WireReason.None && more; i++)
    {
        reason = reader.ReadMapUuidKey(i, previous, out var key);
        previous = key;
        if (reason == WireReason.None)
        {
            reason = reader.ReadNumber(out _);
        }

        if (reason == WireReason.None)
        {
            reason = reader.ReadObjectNext(out more);
        }
    }

    return reason;
}

static string Binary128Text(string hex)
{
    var value = new Binary128(
        UInt128.Parse(
            hex,
            System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture
        )
    );
    return value.ToString();
}

internal delegate bool ReadRef(ref MessagePackReader reader);

internal delegate WireReason ReadReason(ref MessagePackReader reader);

/// <summary>What generated code does with the object, union and json tree primitives, written out by hand and without reflection.</summary>
internal static class ObjectProbe
{
    private static readonly ObjectShape _flat5 = new("alpha", "beta", "delta", "epsilon", "gamma");
    private static readonly UnionShape _figure = new("circle", "square");
    private static readonly ObjectShape _circle = new("label", "radius");
    private static readonly ObjectShape _square = new("side");

    internal static WireReason Flat5(string text)
    {
        var reader = new JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadObjectBegin();
        for (var i = 0; i < 5 && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(_flat5, i);
            if (reason != WireReason.None)
            {
                break;
            }

            reason = i switch
            {
                0 or 3 => Number(ref reader, nullable: i == 3),
                1 => Nullable(ref reader),
                2 => reader.ReadNumber(out _),
                _ => reader.ReadString(out _),
            };
        }

        reason = reason == WireReason.None ? reader.ReadObjectEnd(_flat5) : reason;
        return reason == WireReason.None ? reader.Finish() : reason;
    }

    internal static string WriteFlat5(int alpha, string beta, int epsilon, string gamma)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        _ = writer.WriteObjectStart();
        writer.WriteMemberName(_flat5, 0);
        Write(ref writer, alpha);
        writer.WriteMemberName(_flat5, 1);
        _ = writer.WriteString(beta);
        writer.WriteMemberName(_flat5, 2);
        _ = writer.WriteNumber("1"u8);
        writer.WriteMemberName(_flat5, 3);
        Write(ref writer, epsilon);
        writer.WriteMemberName(_flat5, 4);
        _ = writer.WriteString(gamma);
        writer.WriteObjectEnd();
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static WireReason Figure(string text)
    {
        var reader = new JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadUnionBegin(_figure, out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        var shape = index == 0 ? _circle : _square;
        for (var i = 0; i < shape.Count && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(shape, i);
            if (reason == WireReason.None)
            {
                reason =
                    index == 0 && i == 0
                        ? Nullable(ref reader)
                        : Number(ref reader, nullable: false);
            }
        }

        reason = reason == WireReason.None ? reader.ReadObjectEnd(shape) : reason;
        return reason == WireReason.None ? reader.Finish() : reason;
    }

    internal static string WriteSquare(int side)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        _ = writer.WriteUnionBegin(_figure, 1);
        writer.WriteMemberName(_square, 0);
        Write(ref writer, side);
        writer.WriteObjectEnd();
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static WireReason TreeReason(string text)
    {
        var reader = new JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadJsonValue(out _);
        return reason == WireReason.None ? reader.Finish() : reason;
    }

    internal static string TreeRoundTrip(string text)
    {
        var reader = new JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
        if (
            reader.ReadJsonValue(out var tree) != WireReason.None
            || reader.Finish() != WireReason.None
        )
        {
            return "<refused>";
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        return writer.WriteJsonValue(tree!) == WireReason.None
            ? System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan)
            : "<refused write>";
    }

    internal static WireReason WriteNumber(double value)
    {
        var writer = new JsonWriter(new ArrayBufferWriter<byte>());
        return writer.WriteJsonValue(JsonNode.FromNumber(value));
    }

    internal static string SortedKeys(string first, string second)
    {
        var reason = JsonNode.TryFromObject(
            [new(second, JsonNode.Null), new(first, JsonNode.Null)],
            out var node
        );
        return reason == WireReason.None
            ? string.Join(",", node!.Members.ToArray().Select(m => m.Key))
            : "<refused>";
    }

    internal static WireReason PackedFlat5(string hex)
    {
        var reader = new MessagePackReader(Convert.FromHexString(hex));
        var reason = reader.ReadObjectBegin(_flat5);
        for (var i = 0; i < 5 && reason == WireReason.None; i++)
        {
            reason = i switch
            {
                0 => reader.ReadInt32(out _),
                1 => PackedNullableString(ref reader),
                2 => reader.ReadBinary16(out _),
                3 => PackedNullableInt32(ref reader),
                _ => reader.ReadString(out _),
            };
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reader.EndContainer();
        return reader.Finish();
    }

    internal static string WritePackedFlat5(int alpha, string beta, int epsilon, string gamma)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        _ = writer.WriteObjectBegin(_flat5);
        writer.WriteInt32(alpha);
        _ = writer.WriteString(beta);
        _ = writer.WriteBinary16(Half.One);
        writer.WriteInt32(epsilon);
        _ = writer.WriteString(gamma);
        writer.EndContainer();
        return Convert.ToHexStringLower(buffer.WrittenSpan);
    }

    internal static WireReason PackedFigure(string hex)
    {
        var reader = new MessagePackReader(Convert.FromHexString(hex));
        var reason = reader.ReadUnionBegin(_figure, [_circle, _square], out var index);
        if (reason != WireReason.None)
        {
            return reason;
        }

        reason = index == 0 ? PackedNullableString(ref reader) : reader.ReadInt32(out _);
        if (reason == WireReason.None && index == 0)
        {
            reason = reader.ReadInt32(out _);
        }

        if (reason != WireReason.None)
        {
            return reason;
        }

        reader.EndContainer();
        return reader.Finish();
    }

    internal static string WritePackedSquare(int side)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        _ = writer.WriteUnionBegin(_figure, 1, _square);
        writer.WriteInt32(side);
        writer.EndContainer();
        return Convert.ToHexStringLower(buffer.WrittenSpan);
    }

    internal static WireReason PackedTreeReason(string hex)
    {
        var reader = new MessagePackReader(Convert.FromHexString(hex));
        var reason = reader.ReadJsonValue(out _);
        return reason == WireReason.None ? reader.Finish() : reason;
    }

    internal static string PackedTreeRoundTrip(string hex)
    {
        var reader = new MessagePackReader(Convert.FromHexString(hex));
        if (
            reader.ReadJsonValue(out var tree) != WireReason.None
            || reader.Finish() != WireReason.None
        )
        {
            return "<refused>";
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        return writer.WriteJsonValue(tree!) == WireReason.None
            ? Convert.ToHexStringLower(buffer.WrittenSpan)
            : "<refused write>";
    }

    internal static WireReason WritePackedNumber(double value)
    {
        var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
        return writer.WriteJsonValue(JsonNode.FromNumber(value));
    }

    private static WireReason PackedNullableString(ref MessagePackReader reader)
    {
        var reason = reader.ReadNullable(out var isNull);
        return reason != WireReason.None || isNull ? reason : reader.ReadString(out _);
    }

    private static WireReason PackedNullableInt32(ref MessagePackReader reader)
    {
        var reason = reader.ReadNullable(out var isNull);
        return reason != WireReason.None || isNull ? reason : reader.ReadInt32(out _);
    }

    private static WireReason Number(ref JsonReader reader, bool nullable)
    {
        if (nullable)
        {
            var reason = reader.ReadNullable(out var isNull);
            if (reason != WireReason.None || isNull)
            {
                return reason;
            }
        }

        var read = reader.ReadNumber(out var token);
        return read == WireReason.None ? JsonNumbers.ParseInt32(token, out _) : read;
    }

    private static WireReason Nullable(ref JsonReader reader)
    {
        var reason = reader.ReadNullable(out var isNull);
        return reason != WireReason.None || isNull ? reason : reader.ReadString(out _);
    }

    private static void Write(ref JsonWriter writer, int value)
    {
        Span<byte> text = stackalloc byte[JsonNumbers.MaxLength];
        _ = writer.WriteNumber(text[..JsonNumbers.FormatInt32(value, text)]);
    }
}
