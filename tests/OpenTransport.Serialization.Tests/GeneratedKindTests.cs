// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The generated codecs of the contracts of <c>Contracts/KindContracts.cs</c>: one member of every kind, a positional
/// record, a recursive type. The vectors prove each kind alone (S1); these tests prove that the generated code puts
/// the kinds into an object in the right order with the right call, and refuses what the runtime refuses.
/// </summary>
internal sealed class GeneratedKindTests
{
    [Test]
    public void EveryKindRoundTripsOnBothWires()
    {
        var value = Sample();
        var json = JsonBytes(value);
        var messagePack = MessagePackBytes(value);
        Expect.That(
            KindsCodec.Json.Read(json, out var fromJson) == WireReason.None,
            "json read: " + Encoding.UTF8.GetString(json)
        );
        Expect.That(
            KindsCodec.MessagePack.Read(messagePack, out var fromMessagePack) == WireReason.None,
            "messagepack read"
        );
        foreach (var read in new[] { fromJson!, fromMessagePack! })
        {
            AssertSame(value, read);
            Expect.That(JsonBytes(read).AsSpan().SequenceEqual(json), "json write after read");
            Expect.That(
                MessagePackBytes(read).AsSpan().SequenceEqual(messagePack),
                "messagepack write after read"
            );
        }
    }

    [Test]
    public void TheJsonKeysAreInWireOrderAndTheNumbersAreNumbers()
    {
        var json = JsonBytes(Sample());
        using var document = JsonDocument.Parse(json);
        var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        var expected = typeof(Kinds)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(p =>
                p.GetCustomAttribute<System.Runtime.Serialization.DataMemberAttribute>() is not null
            )
            .Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..])
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        Expect.That(
            names.SequenceEqual(expected),
            "keys: " + string.Join(",", names) + " expected " + string.Join(",", expected)
        );
        var root = document.RootElement;
        Expect.That(
            root.GetProperty("int128").ValueKind == JsonValueKind.Number,
            "int128 is a number"
        );
        Expect.That(
            root.GetProperty("int128").GetRawText()
                == Int128.MinValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "int128 text"
        );
        Expect.That(
            root.GetProperty("uInt128").GetRawText()
                == UInt128.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "uint128 text"
        );
        Expect.That(
            root.GetProperty("decimal128").ValueKind == JsonValueKind.Number,
            "decimal128 is a number"
        );
        Expect.That(
            root.GetProperty("duration").GetRawText() == "90000000",
            "duration is whole microseconds"
        );
        Expect.That(root.GetProperty("color").GetRawText() == "5", "an enum is its integer");
        Expect.That(root.GetProperty("permission").GetRawText() == "6", "flags are their bits");
        Expect.That(root.GetProperty("level").GetRawText() == "-1", "a nullable enum");
        Expect.That(
            root.GetProperty("shape").GetRawText() == "{\"$type\":\"square\",\"side\":4}",
            "a union"
        );
        Expect.That(root.GetProperty("bytes").GetString() == "AQID", "bytes are padded base64");
        Expect.That(
            root.GetProperty("uuid").GetString() == "01020304-0506-0708-090a-0b0c0d0e0f10",
            "a uuid is lowercase text"
        );
        Expect.That(
            root.GetProperty("uri").GetString() == "HTTP://EXAMPLE.com/a%7e?q=%7E#f",
            "a uri is its text, never a normalized form"
        );
        Expect.That(
            root.GetProperty("dateTime").GetString() == "2026-12-01T09:30:15.123456-05:00",
            "a datetime"
        );
        Expect.That(
            root.GetProperty("map").GetRawText() == "{\"a\":[\"x\",null],\"b\":[]}",
            "a map is sorted"
        );
    }

    [Test]
    public void TheMessagePackIsOneArrayOfTheMembers()
    {
        var bytes = MessagePackBytes(Sample());
        var count = typeof(Kinds)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Count(p =>
                p.GetCustomAttribute<System.Runtime.Serialization.DataMemberAttribute>() is not null
            );
        Expect.That(
            bytes[0] == 0xdc && bytes[1] == 0 && bytes[2] == count,
            $"array 16 of {count}: {Convert.ToHexString(bytes.AsSpan(0, 3))}"
        );
    }

    [Test]
    public void TheWriterRefusesWhatTheRuntimeRefuses()
    {
        var sample = Sample();
        AssertWriteRefused(
            sample with
            {
                DateTime = sample.DateTime.AddTicks(1),
            },
            WireReason.SubMicrosecond,
            "sub-microsecond datetime"
        );
        AssertWriteRefused(
            sample with
            {
                Duration = TimeSpan.FromTicks(1),
            },
            WireReason.SubMicrosecond,
            "sub-microsecond duration"
        );
        AssertWriteRefused(
            sample with
            {
                Text = "\ud800",
            },
            WireReason.UnpairedSurrogate,
            "unpaired surrogate"
        );
        AssertWriteRefused(
            sample with
            {
                Binary16 = Half.NaN,
            },
            WireReason.NonFinite,
            "NaN in binary16"
        );
        AssertWriteRefused(
            sample with
            {
                Binary64 = double.PositiveInfinity,
            },
            WireReason.NonFinite,
            "infinity in binary64"
        );
        AssertWriteRefused(
            sample with
            {
                Decimal128 = Decimal128.NaN,
            },
            WireReason.NonFinite,
            "NaN in decimal128"
        );
        AssertWriteRefused(
            sample with
            {
                Color = (Color)3,
            },
            WireReason.UndeclaredEnum,
            "undeclared enum"
        );
        AssertWriteRefused(
            sample with
            {
                Permission = (Permission)8,
            },
            WireReason.FlagsMask,
            "flags bit"
        );
        AssertWriteRefused(
            sample with
            {
                Uri = new Uri("/a/b", UriKind.Relative),
            },
            WireReason.NonCanonicalText,
            "a relative uri"
        );
        AssertWriteRefused(
            sample with
            {
                Uri = new Uri("https://example.com/a b", UriKind.Absolute),
            },
            WireReason.NonCanonicalText,
            "a uri with a space"
        );
        AssertWriteRefused(sample with { Uri = null! }, WireReason.NullNotAllowed, "null uri");
        AssertWriteRefused(sample with { Text = null! }, WireReason.NullNotAllowed, "null string");
        AssertWriteRefused(sample with { Bytes = null! }, WireReason.NullNotAllowed, "null bytes");
        AssertWriteRefused(sample with { Nested = null! }, WireReason.NullNotAllowed, "null list");
        AssertWriteRefused(
            sample with
            {
                Nested = [null!],
            },
            WireReason.NullNotAllowed,
            "null inner list"
        );
        AssertWriteRefused(
            sample with
            {
                Shape = new Triangle { Side = 1 },
            },
            WireReason.UnionTag,
            "a type of no case"
        );
        AssertWriteRefused(
            sample with
            {
                Tree = JsonNode.FromNumber(double.NaN),
            },
            WireReason.NonFinite,
            "NaN in a json tree"
        );
        Expect.That(
            sample with { Shape = null, Level = null } != sample,
            "a null nullable is a value of its own"
        );
        var none = sample with { Shape = null, Level = null };
        AssertSame(none, ReadBack(none));
    }

    [Test]
    public void TheReaderRefusesWhatTheRuntimeRefuses()
    {
        // a duration the TimeSpan cannot hold is range (point P21); the same count is a plain int64 on the wire
        var json = Encoding.UTF8.GetBytes("{\"span\":9223372036854775807}");
        Expect.That(
            OneSpanCodec.Json.Read(json, out var none) == WireReason.Range && none is null,
            "json range"
        );
        Expect.That(
            OneSpanCodec.MessagePack.Read(Convert.FromHexString("91cf7fffffffffffffff"), out _)
                == WireReason.Range,
            "messagepack range"
        );
        Expect.That(
            OneSpanCodec.Json.Read("{\"span\":1.0}"u8, out _) == WireReason.NonCanonicalText,
            "a fraction"
        );
        Expect.That(
            OneSpanCodec.Json.Read("{\"span\":\"PT1S\"}"u8, out _) == WireReason.WrongType,
            "text"
        );
        Expect.That(
            OneSpanCodec.Json.Read("{\"span\":1} "u8, out _) == WireReason.Syntax,
            "trailing text"
        );
        Expect.That(
            OneSpanCodec.MessagePack.Read(Convert.FromHexString("9101c0"), out _)
                == WireReason.TrailingBytes,
            "trailing bytes"
        );
        Expect.That(
            OneSpanCodec.Json.Read("null"u8, out _) == WireReason.NullNotAllowed,
            "null for an object"
        );
        Expect.That(
            OneSpanCodec.MessagePack.Read(Convert.FromHexString("c0"), out _)
                == WireReason.NullNotAllowed,
            "nil for an object"
        );
        Expect.That(
            OneSpanCodec.Json.Read(ReadOnlySpan<byte>.Empty, out _) == WireReason.UnderRead,
            "empty"
        );
    }

    /// <summary>OT-WIRE-420 to OT-WIRE-422: the generated codec reads a uri as the text it was, and refuses the texts the grammar refuses.</summary>
    [Test]
    public void AUriIsReadAsWrittenAndRefusedOutsideTheGrammar()
    {
        foreach (var text in new[] { "https://example.com", "HTTP://Example.COM:0080/%7e" })
        {
            var json = Encoding.UTF8.GetBytes($"{{\"link\":\"{text}\",\"mirror\":\"{text}/\"}}");
            Expect.That(OneUriCodec.Json.Read(json, out var read) == WireReason.None, text);
            Expect.That(
                read!.Link.OriginalString == text && read.Mirror!.OriginalString == text + "/",
                "json keeps " + text
            );
            var written = new ArrayBufferWriter<byte>();
            Expect.That(OneUriCodec.Json.Write(read, written) == WireReason.None, "json write");
            Expect.That(written.WrittenSpan.SequenceEqual(json), "json writes " + text);

            var packed = new byte[] { 0x92, (byte)(0xa0 + text.Length) }
                .Concat(Encoding.ASCII.GetBytes(text))
                .Concat([(byte)(0xa0 + text.Length + 1)])
                .Concat(Encoding.ASCII.GetBytes(text + "/"))
                .ToArray();
            Expect.That(
                OneUriCodec.MessagePack.Read(packed, out var back) == WireReason.None,
                text
            );
            Expect.That(back!.Link.OriginalString == text, "messagepack keeps " + text);
            var again = new ArrayBufferWriter<byte>();
            _ = OneUriCodec.MessagePack.Write(back, again);
            Expect.That(again.WrittenSpan.SequenceEqual(packed), "messagepack writes " + text);
        }

        var nullMirror = Encoding.UTF8.GetBytes("{\"link\":\"ab://b\",\"mirror\":null}");
        Expect.That(
            OneUriCodec.Json.Read(nullMirror, out var none) == WireReason.None
                && none!.Mirror is null,
            "a nullable uri is null or a text"
        );
        foreach (
            var (input, reason) in new[]
            {
                ("{\"link\":\"/a/b\",\"mirror\":null}", WireReason.NonCanonicalText),
                ("{\"link\":\"\",\"mirror\":null}", WireReason.NonCanonicalText),
                ("{\"link\":\"mailto:a@b\",\"mirror\":null}", WireReason.NonCanonicalText),
                (
                    "{\"link\":\"https://u@example.com/\",\"mirror\":null}",
                    WireReason.NonCanonicalText
                ),
                (
                    "{\"link\":\"ab://b\",\"mirror\":\"https://example.com/a b\"}",
                    WireReason.NonCanonicalText
                ),
                (
                    "{\"link\":\"https:\\/\\/example.com\",\"mirror\":null}",
                    WireReason.NonCanonicalText
                ),
                ("{\"link\":7,\"mirror\":null}", WireReason.WrongType),
                ("{\"link\":null,\"mirror\":null}", WireReason.NullNotAllowed),
            }
        )
        {
            var found = OneUriCodec.Json.Read(Encoding.UTF8.GetBytes(input), out var value);
            Expect.That(found == reason && value is null, $"{input} gave {found.ToCode()}");
        }

        Expect.That(
            OneUriCodec.MessagePack.Read(Convert.FromHexString("92a42f612f62c0"), out var relative)
                == WireReason.NonCanonicalText
                && relative is null,
            "a relative reference on messagepack"
        );
    }

    [Test]
    public void APositionalRecordIsBuiltThroughItsConstructor()
    {
        var value = new Positional(2, ["a", "b"]) { Note = "n" };
        var json = new ArrayBufferWriter<byte>();
        Expect.That(PositionalCodec.Json.Write(value, json) == WireReason.None, "write");
        Expect.That(
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"count\":2,\"names\":[\"a\",\"b\"],\"note\":\"n\"}",
            Encoding.UTF8.GetString(json.WrittenSpan)
        );
        Expect.That(
            PositionalCodec.Json.Read(json.WrittenSpan, out var read) == WireReason.None,
            "read"
        );
        Expect.That(
            read!.Count == 2 && read.Names.SequenceEqual(["a", "b"]) && read.Note == "n",
            "the values"
        );
        var packed = new ArrayBufferWriter<byte>();
        _ = PositionalCodec.MessagePack.Write(value, packed);
        Expect.That(
            Convert.ToHexString(packed.WrittenSpan)
                == "9302" + "92A161A162".ToUpperInvariant() + "A16E",
            Convert.ToHexString(packed.WrittenSpan)
        );
    }

    [Test]
    public void ARecursiveTypeRoundTripsAndTheDepthLimitHolds()
    {
        var tree = Chain(32);
        var json = new ArrayBufferWriter<byte>();
        Expect.That(NodeCodec.Json.Write(tree, json) == WireReason.None, "32 nodes are 64 levels");
        Expect.That(
            NodeCodec.Json.Read(json.WrittenSpan, out var again) == WireReason.None,
            "json read"
        );
        var packed = new ArrayBufferWriter<byte>();
        Expect.That(
            NodeCodec.MessagePack.Write(tree, packed) == WireReason.None,
            "messagepack write"
        );
        Expect.That(
            NodeCodec.MessagePack.Read(packed.WrittenSpan, out var packedAgain) == WireReason.None,
            "messagepack read"
        );
        Expect.That(
            Depth(again!) == 32 && Depth(packedAgain!) == 32,
            "the depth of the value read"
        );
        var tooDeep = Chain(33);
        Expect.That(
            NodeCodec.Json.Write(tooDeep, new ArrayBufferWriter<byte>()) == WireReason.Depth,
            "json depth 66"
        );
        Expect.That(
            NodeCodec.MessagePack.Write(tooDeep, new ArrayBufferWriter<byte>()) == WireReason.Depth,
            "messagepack depth 66"
        );
        var text = new ArrayBufferWriter<byte>();
        Expect.That(NodeCodec.Json.Write(Chain(31), text) == WireReason.None, "31 nodes");
        Expect.That(
            NodeCodec.Json.Read(text.WrittenSpan, out _) == WireReason.None,
            "31 nodes read"
        );
    }

    /// <summary>A map keyed by uuid is written ascending by the 16 bytes (OT-WIRE-513), the order of the canonical texts.</summary>
    [Test]
    public void AUuidKeyedMapIsSortedByTheSixteenBytes()
    {
        var keys = new[]
        {
            new Guid("80000000-0000-0000-0000-000000000000"),
            new Guid("7fffffff-ffff-ffff-ffff-ffffffffffff"),
            new Guid("00000001-0000-0000-0000-000000000000"),
            new Guid("ff000000-0000-0000-0000-000000000001"),
            Guid.Empty,
        };
        var map = new Dictionary<Guid, string>();
        for (var i = 0; i < keys.Length; i++)
        {
            map[keys[i]] = "v" + i;
        }

        var value = new Registry { Size = keys.Length, ById = map };
        var json = new ArrayBufferWriter<byte>();
        Expect.That(RegistryCodec.Json.Write(value, json) == WireReason.None, "json write");
        var text = Encoding.UTF8.GetString(json.WrittenSpan);
        var order = text.Split('"').Where(p => p.Length == 36 && p[8] == '-').ToList();
        Expect.That(
            order.SequenceEqual(order.OrderBy(k => k, StringComparer.Ordinal)) && order.Count == 5,
            "the keys are in the order of their texts: " + text
        );
        Expect.That(
            order[0] == Guid.Empty.ToString() && order[4] == "ff000000-0000-0000-0000-000000000001",
            "from 00 to ff: " + text
        );

        var packed = new ArrayBufferWriter<byte>();
        Expect.That(
            RegistryCodec.MessagePack.Write(value, packed) == WireReason.None,
            "messagepack write"
        );
        // the first key is ext 0x11 of 16 zero bytes, a fixext 16 (d8 11)
        Expect.That(
            Convert.ToHexStringLower(packed.WrittenSpan[..4]) == "9285d811"
                && packed.WrittenSpan[4..20].ToArray().All(b => b == 0),
            Convert.ToHexStringLower(packed.WrittenSpan)
        );
        foreach (var wire in new[] { json, packed })
        {
            var reason =
                wire == json
                    ? RegistryCodec.Json.Read(wire.WrittenSpan, out var read)
                    : RegistryCodec.MessagePack.Read(wire.WrittenSpan, out read);
            Expect.That(
                reason == WireReason.None && read!.ById.Count == 5,
                "read " + reason.ToCode()
            );
            Expect.That(keys.All(k => read!.ById[k] == map[k]), "every key keeps its value");
            Expect.Throws<NotSupportedException>(() =>
                ((IDictionary<Guid, string>)read!.ById).Add(Guid.NewGuid(), "x")
            );
        }
    }

    private static Node Chain(int nodes)
    {
        var node = new Node { Name = "n0", Children = [] };
        for (var i = 1; i < nodes; i++)
        {
            node = new Node { Name = "n" + i, Children = [node] };
        }

        return node;
    }

    private static int Depth(Node node) =>
        1 + (node.Children.Count == 0 ? 0 : Depth(node.Children[0]));

    private static Kinds Sample() =>
        new()
        {
            Bool = true,
            Int8 = sbyte.MinValue,
            Int16 = short.MaxValue,
            Int32 = int.MinValue,
            Int64 = long.MaxValue,
            Int128 = Int128.MinValue,
            UInt8 = byte.MaxValue,
            UInt16 = 12345,
            UInt32 = uint.MaxValue,
            UInt64 = ulong.MaxValue,
            UInt128 = UInt128.MaxValue,
            Binary16 = (Half)1.5,
            Binary32 = -0.1f,
            Binary64 = Math.PI,
            Binary128 = new Binary128(new UInt128(0x3fff000000000000UL, 0)),
            Decimal32 = Decimal32.Parse("1.25", System.Globalization.CultureInfo.InvariantCulture),
            Decimal64 = Decimal64.Parse(
                "-0.001",
                System.Globalization.CultureInfo.InvariantCulture
            ),
            Decimal128 = Decimal128.Parse(
                "1250.50",
                System.Globalization.CultureInfo.InvariantCulture
            ),
            Text = "text \"quoted\" é 😀",
            Bytes = [1, 2, 3],
            Uuid = new Guid("01020304-0506-0708-090a-0b0c0d0e0f10"),
            Uri = new Uri("HTTP://EXAMPLE.com/a%7e?q=%7E#f", UriKind.Absolute),
            DateTime = new DateTimeOffset(2026, 12, 1, 9, 30, 15, TimeSpan.FromHours(-5)).AddTicks(
                1234560
            ),
            Date = new DateOnly(2026, 12, 1),
            Time = new TimeOnly(9, 30, 15, 500),
            Duration = TimeSpan.FromSeconds(90),
            Tree = JsonNode.FromArray([
                JsonNode.FromInteger(1),
                JsonNode.FromNumber(1.5),
                JsonNode.Null,
            ]),
            Color = Color.Blue,
            Permission = Permission.Write | Permission.Execute,
            Level = Level.Low,
            Nested =
            [
                [1, 2],
                [],
                [3],
            ],
            Map = new Dictionary<string, IReadOnlyList<string?>>
            {
                ["b"] = [],
                ["a"] = ["x", null],
            },
            Collection = [1L, 2L],
            Shape = new Square { Side = 4 },
        };

    private static void AssertSame(Kinds expected, Kinds actual)
    {
        Expect.That(
            expected.Bool == actual.Bool
                && expected.Int8 == actual.Int8
                && expected.Int16 == actual.Int16,
            "small ints"
        );
        Expect.That(
            expected.Int32 == actual.Int32
                && expected.Int64 == actual.Int64
                && expected.Int128 == actual.Int128,
            "ints"
        );
        Expect.That(
            expected.UInt8 == actual.UInt8
                && expected.UInt16 == actual.UInt16
                && expected.UInt32 == actual.UInt32,
            "small uints"
        );
        Expect.That(
            expected.UInt64 == actual.UInt64 && expected.UInt128 == actual.UInt128,
            "uints"
        );
        Expect.That(
            BitConverter.HalfToUInt16Bits(expected.Binary16)
                == BitConverter.HalfToUInt16Bits(actual.Binary16),
            "binary16"
        );
        Expect.That(
            BitConverter.SingleToUInt32Bits(expected.Binary32)
                == BitConverter.SingleToUInt32Bits(actual.Binary32),
            "binary32"
        );
        Expect.That(
            BitConverter.DoubleToUInt64Bits(expected.Binary64)
                == BitConverter.DoubleToUInt64Bits(actual.Binary64),
            "binary64"
        );
        Expect.That(expected.Binary128.Equals(actual.Binary128), "binary128");
        Expect.That(
            Decimal32.EncodeBinary(expected.Decimal32) == Decimal32.EncodeBinary(actual.Decimal32)
                && Decimal64.EncodeBinary(expected.Decimal64)
                    == Decimal64.EncodeBinary(actual.Decimal64)
                && Decimal128.EncodeBinary(expected.Decimal128)
                    == Decimal128.EncodeBinary(actual.Decimal128),
            "decimals keep their cohort"
        );
        Expect.That(
            expected.Text == actual.Text && expected.Bytes.AsSpan().SequenceEqual(actual.Bytes),
            "text and bytes"
        );
        Expect.That(
            expected.Uuid == actual.Uuid && expected.DateTime == actual.DateTime,
            "uuid and datetime"
        );
        Expect.That(
            string.Equals(
                expected.Uri.OriginalString,
                actual.Uri.OriginalString,
                StringComparison.Ordinal
            ),
            "a uri keeps the text it was read from"
        );
        Expect.That(expected.DateTime.Offset == actual.DateTime.Offset, "the offset is kept");
        Expect.That(
            expected.Date == actual.Date
                && expected.Time == actual.Time
                && expected.Duration == actual.Duration,
            "date, time, duration"
        );
        Expect.That(JsonTreeElement.Equal(expected.Tree, actual.Tree), "tree");
        Expect.That(
            expected.Color == actual.Color
                && expected.Permission == actual.Permission
                && expected.Level == actual.Level,
            "enums"
        );
        Expect.That(
            expected.Nested.Count == actual.Nested.Count
                && expected.Nested.Zip(actual.Nested).All(p => p.First.SequenceEqual(p.Second)),
            "nested lists"
        );
        Expect.That(
            expected
                .Map.Keys.OrderBy(k => k, StringComparer.Ordinal)
                .SequenceEqual(actual.Map.Keys.OrderBy(k => k, StringComparer.Ordinal))
                && expected.Map.All(p => p.Value.SequenceEqual(actual.Map[p.Key])),
            "map"
        );
        Expect.That(expected.Collection.SequenceEqual(actual.Collection), "collection");
        Expect.That(expected.Shape?.GetType() == actual.Shape?.GetType(), "union case");
        Expect.That(
            expected.Shape is not Square square || square.Side == ((Square)actual.Shape!).Side,
            "union members"
        );
    }

    private static Kinds ReadBack(Kinds value)
    {
        Expect.That(
            KindsCodec.Json.Read(JsonBytes(value), out var read) == WireReason.None,
            "json read back"
        );
        return read!;
    }

    private static void AssertWriteRefused(Kinds value, WireReason expected, string name)
    {
        var json = KindsCodec.Json.Write(value, new ArrayBufferWriter<byte>());
        var packed = KindsCodec.MessagePack.Write(value, new ArrayBufferWriter<byte>());
        Expect.That(
            json == expected,
            $"{name}: json gave {json.ToCode()}, expected {expected.ToCode()}"
        );
        Expect.That(
            packed == expected,
            $"{name}: messagepack gave {packed.ToCode()}, expected {expected.ToCode()}"
        );
    }

    private static byte[] JsonBytes(Kinds value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(KindsCodec.Json.Write(value, buffer) == WireReason.None, "json write");
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] MessagePackBytes(Kinds value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(
            KindsCodec.MessagePack.Write(value, buffer) == WireReason.None,
            "messagepack write"
        );
        return buffer.WrittenSpan.ToArray();
    }
}
