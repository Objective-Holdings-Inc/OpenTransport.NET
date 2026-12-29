// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>Lists, maps and the structure of JSON: headers, limits, ordering, and the places a text may not have whitespace.</summary>
internal sealed class ContainerTests
{
    [Test]
    public void ListAndMapHeadersAreTheShortestAtEveryEdge()
    {
        foreach (var count in new[] { 0, 1, 15, 16, 255, 256, 65535, 65536 })
        {
            var arrayHeader =
                count < 16 ? 1
                : count < 65536 ? 3
                : 5;
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            Expect.That(writer.WriteArrayHeader(count) == WireReason.None, "array header");
            Expect.That(
                buffer.WrittenCount == arrayHeader,
                $"array {count}: {buffer.WrittenCount} header bytes"
            );
            Expect.That(
                count < 16
                    ? buffer.WrittenSpan[0] == 0x90 + count
                    : buffer.WrittenSpan[0] == (count < 65536 ? 0xdc : 0xdd),
                $"array {count}: marker"
            );

            var mapBuffer = new ArrayBufferWriter<byte>();
            var mapWriter = new MessagePackWriter(mapBuffer);
            Expect.That(mapWriter.WriteMapHeader(count) == WireReason.None, "map header");
            Expect.That(
                mapBuffer.WrittenCount == arrayHeader,
                $"map {count}: {mapBuffer.WrittenCount} header bytes"
            );
            Expect.That(
                count < 16
                    ? mapBuffer.WrittenSpan[0] == 0x80 + count
                    : mapBuffer.WrittenSpan[0] == (count < 65536 ? 0xde : 0xdf),
                $"map {count}: marker"
            );

            // The same header with one more byte is refused where a shorter one holds the count, and read where it is the shortest.
            var array = buffer
                .WrittenSpan.ToArray()
                .Concat(Enumerable.Repeat((byte)1, count))
                .ToArray();
            var reader = new MessagePackReader(array);
            Expect.That(
                reader.ReadArrayHeader(out var read) == WireReason.None && read == count,
                $"array {count}: read"
            );
        }

        var cases = new (string Hex, bool Map, WireReason Reason)[]
        {
            ("dc0000", false, WireReason.NonShortest),
            ("dc000f" + new string('0', 30), false, WireReason.NonShortest),
            ("dd00000010" + new string('0', 32), false, WireReason.NonShortest),
            ("de0000", true, WireReason.NonShortest),
            ("de000f" + new string('0', 60), true, WireReason.NonShortest),
            ("df00000010" + new string('0', 64), true, WireReason.NonShortest),
            ("dc", false, WireReason.UnderRead),
            ("dd0000", false, WireReason.UnderRead),
            ("93", false, WireReason.UnderRead),
            ("9301", false, WireReason.UnderRead),
            ("82a16101", true, WireReason.UnderRead),
            ("81a1", true, WireReason.UnderRead),
            ("ddffffffff01", false, WireReason.UnderRead),
            ("dfffffffff01", true, WireReason.UnderRead),
            ("a0", false, WireReason.WrongType),
            ("80", false, WireReason.WrongType),
            ("90", true, WireReason.WrongType),
            ("c4010000", false, WireReason.WrongType),
            ("c0", false, WireReason.NullNotAllowed),
            ("c1", true, WireReason.Syntax),
            ("", false, WireReason.UnderRead),
        };
        foreach (var (hex, map, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = map ? reader.ReadMapHeader(out var count) : reader.ReadArrayHeader(out count);
            Expect.That(
                got == reason && (got != WireReason.None || count >= 0),
                $"{hex}: {got}, expected {reason}"
            );
            Expect.That(got == WireReason.None || count == 0, $"{hex}: a refusal left a count");
        }
    }

    [Test]
    public void TheDepthLimitIs64LevelsOnEveryContainerOfBothWires()
    {
        foreach (var levels in new[] { 63, 64, 65, 66, 200 })
        {
            var legal = levels <= 64;

            // MessagePack, arrays then maps and a mix.
            foreach (var kind in new[] { "array", "map", "mixed" })
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new MessagePackWriter(buffer);
                var written = 0;
                var reason = WireReason.None;
                for (var i = 0; i < levels && reason == WireReason.None; i++)
                {
                    var asMap = kind == "map" || (kind == "mixed" && i % 2 == 1);
                    reason = asMap ? writer.WriteMapHeader(1) : writer.WriteArrayHeader(1);
                    if (reason == WireReason.None)
                    {
                        written++;
                        if (asMap)
                        {
                            Expect.That(writer.WriteMapKey(0, "", "k") == WireReason.None, "key");
                        }
                    }
                }

                Expect.That(
                    written == Math.Min(levels, 64) && (reason == WireReason.None) == legal,
                    $"{kind} {levels}: wrote {written}, {reason}"
                );
                if (!legal)
                {
                    Expect.That(reason == WireReason.Depth, $"{kind} {levels}: {reason}");
                }

                var before = buffer.WrittenCount;
                if (!legal)
                {
                    _ = writer.WriteArrayHeader(0);
                    Expect.That(buffer.WrittenCount == before, "a refused header wrote bytes");
                }
            }

            // Reading: levels arrays, the innermost empty.
            var bytes = Enumerable.Repeat((byte)0x91, levels - 1).Append((byte)0x90).ToArray();
            var reader = new MessagePackReader(bytes);
            var readReason = WireReason.None;
            var opened = 0;
            while (readReason == WireReason.None && opened < levels)
            {
                readReason = reader.ReadArrayHeader(out _);
                if (readReason == WireReason.None)
                {
                    opened++;
                }
            }

            Expect.That(
                (readReason == WireReason.None) == legal,
                $"msgpack read {levels}: {readReason}"
            );
            Expect.That(
                legal || (readReason == WireReason.Depth && opened == 64),
                $"msgpack read {levels}: {readReason} after {opened}"
            );

            // JSON, arrays and objects.
            var json = JsonNested(levels, objects: false);
            var jsonReader = new JsonReader(Encoding.ASCII.GetBytes(json));
            var jsonReason = WireReason.None;
            opened = 0;
            var hasItems = true;
            while (jsonReason == WireReason.None && hasItems)
            {
                jsonReason = jsonReader.ReadArrayStart(out hasItems);
                if (jsonReason == WireReason.None)
                {
                    opened++;
                }
            }

            Expect.That(
                (jsonReason == WireReason.None) == legal,
                $"json read {levels}: {jsonReason}"
            );
            Expect.That(
                legal || (jsonReason == WireReason.Depth && opened == 64),
                $"json read {levels}: {jsonReason} after {opened}"
            );

            var objects = new JsonReader(
                Encoding.ASCII.GetBytes(JsonNested(levels, objects: true))
            );
            var objectReason = WireReason.None;
            var key = default(WireString);
            hasItems = true;
            while (objectReason == WireReason.None && hasItems)
            {
                objectReason = objects.ReadObjectStart(out hasItems);
                if (objectReason == WireReason.None && hasItems)
                {
                    objectReason = objects.ReadMapKey(0, default, out key);
                }
            }

            Expect.That(
                (objectReason == WireReason.None) == legal,
                $"json objects {levels}: {objectReason}"
            );

            // JSON writing.
            var output = new ArrayBufferWriter<byte>();
            var jsonWriter = new JsonWriter(output);
            var depthReason = WireReason.None;
            var opens = 0;
            for (var i = 0; i < levels && depthReason == WireReason.None; i++)
            {
                depthReason = jsonWriter.WriteArrayStart();
                opens += depthReason == WireReason.None ? 1 : 0;
            }

            Expect.That(
                (depthReason == WireReason.None) == legal && opens == Math.Min(levels, 64),
                $"json write {levels}: {depthReason}"
            );
        }
    }

    /// <summary>OT-WIRE-604: a container that would be the 65th level, empty or not, is refused where it opens, before a byte of it (a comma or a key included) is written.</summary>
    [Test]
    public void TheWriterRefusesThe65thLevelBeforeWritingAnythingOfIt()
    {
        foreach (var map in new[] { false, true })
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            for (var i = 0; i < 64; i++)
            {
                Expect.That(writer.WriteArrayHeader(2) == WireReason.None, "open");
            }

            writer.WriteBoolean(true);
            var before = buffer.WrittenCount;
            var reason = map ? writer.WriteMapHeader(0) : writer.WriteArrayHeader(0);
            Expect.That(reason == WireReason.Depth, $"msgpack 65th, map {map}: {reason}");
            Expect.That(buffer.WrittenCount == before, $"msgpack 65th, map {map}: wrote bytes");

            var text = new ArrayBufferWriter<byte>();
            var json = new JsonWriter(text);
            for (var i = 0; i < 64; i++)
            {
                Expect.That(json.WriteArrayStart() == WireReason.None, "open");
            }

            json.WriteBoolean(true);
            before = text.WrittenCount;
            reason = map ? json.WriteObjectStart() : json.WriteArrayStart();
            Expect.That(reason == WireReason.Depth, $"json 65th, map {map}: {reason}");
            Expect.That(text.WrittenCount == before, $"json 65th, map {map}: wrote bytes");
        }
    }

    [Test]
    public void ACountThatNeedsMoreBytesThanRemainRefusesBeforeAllocating()
    {
        // OT-WIRE-601: the check precedes any storage, so a 4 GiB count in a 6 byte body costs nothing.
        var reader = new MessagePackReader(Convert.FromHexString("ddffffffff01"));
        Expect.That(
            reader.ReadArrayHeader(out var count) == WireReason.UnderRead && count == 0,
            "array32"
        );
        var map = new MessagePackReader(Convert.FromHexString("dfffffffff0102"));
        Expect.That(map.ReadMapHeader(out count) == WireReason.UnderRead && count == 0, "map32");

        // An array of n items needs n bytes, a map of n entries 2n.
        Expect.That(
            new MessagePackReader(Convert.FromHexString("920102")).ReadArrayHeader(out _)
                == WireReason.None,
            "2 items, 2 bytes"
        );
        Expect.That(
            new MessagePackReader(Convert.FromHexString("9201")).ReadArrayHeader(out _)
                == WireReason.UnderRead,
            "2 items, 1 byte"
        );
        Expect.That(
            new MessagePackReader(Convert.FromHexString("82010203")).ReadMapHeader(out _)
                == WireReason.UnderRead,
            "2 entries, 3 bytes"
        );
        Expect.That(
            new MessagePackReader(Convert.FromHexString("8201020304")).ReadMapHeader(out _)
                == WireReason.None,
            "2 entries, 4 bytes"
        );
    }

    [Test]
    public void ABalancedEndIsRequiredOfTheCaller()
    {
        Expect.That(
            Throws(() =>
            {
                var reader = new MessagePackReader([0x90]);
                reader.EndContainer();
            }),
            "reader end with nothing open"
        );
        Expect.That(
            Throws(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                writer.EndContainer();
            }),
            "writer end with nothing open"
        );
        Expect.That(
            Throws(() =>
            {
                var writer = new JsonWriter(new ArrayBufferWriter<byte>());
                writer.WriteArrayEnd();
            }),
            "json end with nothing open"
        );
        Expect.That(Throws(() => _ = new JsonWriter(null!)), "a null buffer");
        Expect.That(Throws(() => _ = new MessagePackWriter(null!)), "a null buffer");

        // After EndContainer a container can be opened again, 64 deep every time.
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 64; i++)
            {
                Expect.That(writer.WriteArrayHeader(0) == WireReason.None, "open");
            }

            Expect.That(writer.WriteArrayHeader(0) == WireReason.Depth, "the 65th");
            for (var i = 0; i < 64; i++)
            {
                writer.EndContainer();
            }
        }
    }

    [Test]
    public void MapKeysAreInUtf8OrderOnBothWiresAndEveryOtherOrderIsRefused()
    {
        var keys = new[]
        {
            "",
            "A",
            "B",
            "a",
            "ab",
            "b",
            "\u00e9",
            "\u07ff",
            "\u0800",
            "\ud7ff",
            "\ue000",
            "\uff21",
            char.ConvertFromUtf32(0x10400),
            char.ConvertFromUtf32(0x10ffff),
        };
        var sorted = keys.OrderBy(
                k => k,
                Comparer<string>.Create((a, b) => MapKeyOrder.Compare(a, b))
            )
            .ToArray();
        Expect.That(sorted.SequenceEqual(keys), "the table is in UTF-8 order");
        Expect.That(
            keys.OrderBy(
                    k => Encoding.UTF8.GetBytes(k),
                    Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))
                )
                .SequenceEqual(keys),
            "and it is the byte order"
        );

        var codec = WireKindCodecs.Slot("map<int32>")!;
        var entries = keys.Select((k, i) => new KeyValuePair<string, object>(k, i)).ToArray();
        Expect.That(codec.WriteMsgPack(entries, out var bytes) == WireReason.None, "msgpack write");
        Expect.That(
            codec.ReadMsgPack(bytes, out var packed) == WireReason.None
                && codec.Same(entries, packed!),
            "msgpack read"
        );
        Expect.That(codec.WriteJson(entries, out var text) == WireReason.None, "json write");
        Expect.That(
            codec.ReadJson(text, out var parsed) == WireReason.None && codec.Same(entries, parsed!),
            "json read"
        );

        // Every pair out of order, and every equal pair, is refused on the second key, on write and on read.
        for (var i = 0; i < keys.Length; i++)
        {
            for (var j = 0; j < keys.Length; j++)
            {
                var pair = new[]
                {
                    new KeyValuePair<string, object>(keys[i], 1),
                    new KeyValuePair<string, object>(keys[j], 2),
                };
                var expected =
                    i < j ? WireReason.None
                    : i == j ? WireReason.DuplicateKey
                    : WireReason.UnsortedKey;
                Expect.That(codec.WriteMsgPack(pair, out _) == expected, $"msgpack write {i} {j}");
                Expect.That(codec.WriteJson(pair, out _) == expected, $"json write {i} {j}");
                if (i < j)
                {
                    continue;
                }

                // Read it from text and bytes written by hand, since the writer will not write it.
                var raw = new List<byte> { 0x82 };
                foreach (var pairKey in pair)
                {
                    var utf8 = Encoding.UTF8.GetBytes(pairKey.Key);
                    raw.Add((byte)(0xa0 + utf8.Length));
                    raw.AddRange(utf8);
                    raw.Add((byte)(int)pairKey.Value);
                }

                Expect.That(
                    codec.ReadMsgPack([.. raw], out _) == expected,
                    $"msgpack read {i} {j}"
                );
                var jsonText = $"{{\"{pair[0].Key}\":1,\"{pair[1].Key}\":2}}";
                Expect.That(
                    codec.ReadJson(Encoding.UTF8.GetBytes(jsonText), out _) == expected,
                    $"json read {i} {j}"
                );
            }
        }
    }

    [Test]
    public void ARepeatedKeyThatIsNotAdjacentIsAnOrderFault()
    {
        // The reader keeps no set of the keys it has seen, so a repeat that follows a larger key is out of order (open point S1b-9).
        var codec = WireKindCodecs.Slot("map<int32>")!;
        Expect.That(
            codec.ReadMsgPack(Convert.FromHexString("83a16101a16202a16103"), out _)
                == WireReason.UnsortedKey,
            "msgpack a b a"
        );
        Expect.That(
            codec.ReadJson("{\"a\":1,\"b\":2,\"a\":3}"u8.ToArray(), out _)
                == WireReason.UnsortedKey,
            "json a b a"
        );
    }

    [Test]
    public void JsonStructureAdmitsNoWhitespaceAndNoSlack()
    {
        var list = WireKindCodecs.Slot("list<int32>")!;
        var map = WireKindCodecs.Slot("map<int32>")!;
        var accepted = new[] { "[]", "[1]", "[1,2,3]", "[-1,0,2147483647]" };
        foreach (var text in accepted)
        {
            Expect.That(
                list.ReadJson(Encoding.ASCII.GetBytes(text), out _) == WireReason.None,
                text
            );
        }

        var refused = new (string Text, WireReason Reason)[]
        {
            (" []", WireReason.Syntax),
            ("[ ]", WireReason.Syntax),
            ("[] ", WireReason.Syntax),
            ("[1 ]", WireReason.Syntax),
            ("[ 1]", WireReason.Syntax),
            ("[1, 2]", WireReason.Syntax),
            ("[1 ,2]", WireReason.Syntax),
            ("[1,2,]", WireReason.Syntax),
            ("[,1]", WireReason.Syntax),
            ("[1 2]", WireReason.Syntax),
            ("[1,,2]", WireReason.Syntax),
            ("[1;2]", WireReason.Syntax),
            ("[1", WireReason.UnderRead),
            ("[1,", WireReason.UnderRead),
            ("[", WireReason.UnderRead),
            ("]", WireReason.Syntax),
            ("[]]", WireReason.Syntax),
            ("[[]]", WireReason.WrongType),
            ("[\"1\"]", WireReason.WrongType),
            ("[null]", WireReason.NullNotAllowed),
            ("[true]", WireReason.WrongType),
            ("[01]", WireReason.Syntax),
            ("[+1]", WireReason.Syntax),
            ("[1.0]", WireReason.NonCanonicalText),
            ("[1e3]", WireReason.NonCanonicalText),
            ("[2147483648]", WireReason.Range),
            ("\ufeff[]", WireReason.Syntax),
            ("[]\u0000", WireReason.Syntax),
            ("{}", WireReason.WrongType),
            ("1", WireReason.WrongType),
            ("", WireReason.UnderRead),
        };
        foreach (var (text, reason) in refused)
        {
            var got = list.ReadJson(Encoding.UTF8.GetBytes(text), out var value);
            Expect.That(got == reason && value is null, $"{text}: {got}, expected {reason}");
        }

        var maps = new (string Text, WireReason Reason)[]
        {
            ("{}", WireReason.None),
            ("{\"a\":1}", WireReason.None),
            ("{ }", WireReason.Syntax),
            ("{\"a\" :1}", WireReason.Syntax),
            ("{\"a\": 1}", WireReason.Syntax),
            ("{\"a\":1 }", WireReason.Syntax),
            ("{\"a\":1,}", WireReason.Syntax),
            ("{,\"a\":1}", WireReason.Syntax),
            ("{\"a\"}", WireReason.Syntax),
            ("{\"a\"1}", WireReason.Syntax),
            ("{\"a\":}", WireReason.Syntax),
            ("{a:1}", WireReason.Syntax),
            ("{1:1}", WireReason.Syntax),
            ("{\"a\":1\"b\":2}", WireReason.Syntax),
            ("{\"a\":1;\"b\":2}", WireReason.Syntax),
            ("{\"a", WireReason.UnderRead),
            ("{\"a\"", WireReason.UnderRead),
            ("{\"a\":", WireReason.UnderRead),
            ("{\"a\":1", WireReason.UnderRead),
            ("{\"a\":1,", WireReason.UnderRead),
            ("{\"\\u0061\":1}", WireReason.NonCanonicalText),
            ("{\"a\\/\":1}", WireReason.NonCanonicalText),
            ("[]", WireReason.WrongType),
            ("null", WireReason.NullNotAllowed),
        };
        foreach (var (text, reason) in maps)
        {
            var got = map.ReadJson(Encoding.UTF8.GetBytes(text), out var value);
            Expect.That(
                got == reason && (got == WireReason.None) == (value is not null),
                $"{text}: {got}, expected {reason}"
            );
        }
    }

    [Test]
    public void TheJsonWriterPlacesTheSeparatorsAndWritesNoWhitespace()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        _ = writer.WriteObjectStart();
        _ = writer.WriteMapKey(0, "", "a");
        _ = writer.WriteArrayStart();
        writer.WriteBoolean(true);
        writer.WriteNull();
        _ = writer.WriteArrayStart();
        writer.WriteArrayEnd();
        _ = writer.WriteObjectStart();
        writer.WriteObjectEnd();
        _ = writer.WriteString("x");
        writer.WriteArrayEnd();
        _ = writer.WriteMapKey(1, "a", "b");
        _ = writer.WriteNumber("1"u8);
        _ = writer.WriteMapKey(2, "b", "c");
        _ = writer.WriteObjectStart();
        _ = writer.WriteMapKey(0, "", "d");
        _ = writer.WriteArrayStart();
        writer.WriteArrayEnd();
        writer.WriteObjectEnd();
        writer.WriteObjectEnd();
        Expect.That(
            Encoding.ASCII.GetString(buffer.WrittenSpan)
                == "{\"a\":[true,null,[],{},\"x\"],\"b\":1,\"c\":{\"d\":[]}}",
            Encoding.ASCII.GetString(buffer.WrittenSpan)
        );

        // WriteNumber takes a number token and nothing else.
        foreach (
            var bad in new[] { "", "a", "1 ", " 1", "1,2", "\"1\"", "0x1", "NaN", "-", "+1", "1\n" }
        )
        {
            var output = new ArrayBufferWriter<byte>();
            var reason = new JsonWriter(output).WriteNumber(Encoding.ASCII.GetBytes(bad));
            // "-" and the digits-and-signs texts are tokens as far as the writer can tell; the formatters never make them.
            var isToken =
                bad.Length > 0
                && (bad[0] == '-' || char.IsAsciiDigit(bad[0]))
                && bad.All(c => char.IsAsciiDigit(c) || c is '.' or 'e' or 'E' or '+' or '-');
            Expect.That(
                (reason == WireReason.None) == isToken
                    && (reason != WireReason.None) == (output.WrittenCount == 0),
                $"'{bad}': {reason}"
            );
        }
    }

    [Test]
    public void ListsAndMapsOfEveryKindRoundTripOnBothWires()
    {
        var prng = new Prng(0x11575);
        foreach (
            var slot in new[]
            {
                "list<int32>",
                "list<string>",
                "list<boolean>",
                "list<bytes>",
                "list<uuid>",
                "list<date>",
                "list<time>",
                "list<datetime>",
                "list<list<string>>",
                "list<map<string>>",
                "map<list<string>>",
                "map<map<int32>>",
                "list<nullable<string>>",
                "nullable<list<string>>",
                "nullable<map<nullable<datetime>>>",
                "map<bytes>",
                "map<uuid>",
                "list<list<list<nullable<boolean>>>>",
            }
        )
        {
            var codec = WireKindCodecs.Slot(slot)!;
            for (var i = 0; i < 300; i++)
            {
                var value = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteMsgPack(value, out var bytes) == WireReason.None
                        && codec.ReadMsgPack(bytes, out var packed) == WireReason.None
                        && codec.Same(value, packed!),
                    $"{slot}: msgpack {Convert.ToHexString(bytes)}"
                );
                Expect.That(
                    codec.WriteJson(value, out var text) == WireReason.None
                        && codec.ReadJson(text, out var parsed) == WireReason.None
                        && codec.Same(value, parsed!),
                    $"{slot}: json {Encoding.UTF8.GetString(text)}"
                );
            }
        }
    }

    private static string JsonNested(int levels, bool objects)
    {
        var text = new StringBuilder();
        for (var i = 0; i < levels - 1; i++)
        {
            text.Append(objects ? "{\"k\":" : "[");
        }

        text.Append(objects ? "{}" : "[]");
        for (var i = 0; i < levels - 1; i++)
        {
            text.Append(objects ? '}' : ']');
        }

        return text.ToString();
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (ArgumentNullException)
        {
            return true;
        }
    }
}
