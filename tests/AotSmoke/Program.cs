using System;
using System.Buffers;
using System.Numerics;
using OpenTransport.Serialization;

// A self-check of the numeric codecs that runs as a Native AOT binary: a few vectors embedded as data, no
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
