// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>Strings and bytes on both wires: the escapes, the UTF-8 rules, the headers, the base64 text.</summary>
internal sealed class StringAndBytesTests
{
    [Test]
    public void JsonWritesTheCanonicalEscapesAndNothingElse()
    {
        // Every ASCII code point: the writer escapes the quote, the backslash and U+0000 to U+001F, and nothing else.
        for (var c = 0; c < 0x80; c++)
        {
            var written = JsonOf(((char)c).ToString());
            var expected = c switch
            {
                '"' => "\"\\\"\"",
                '\\' => "\"\\\\\"",
                '\b' => "\"\\b\"",
                '\t' => "\"\\t\"",
                '\n' => "\"\\n\"",
                '\f' => "\"\\f\"",
                '\r' => "\"\\r\"",
                < 0x20 => $"\"\\u00{c:x2}\"",
                _ => $"\"{(char)c}\"",
            };
            Expect.That(
                written == expected,
                $"U+{c:X4} was written as {written}, expected {expected}"
            );
        }
    }

    [Test]
    public void JsonReaderRefusesEveryNonCanonicalEscape()
    {
        // The writer would write the raw character, or the short escape, or lowercase hex: nothing else is read.
        for (var c = 0; c < 0x20; c++)
        {
            var named = c is 8 or 9 or 10 or 12 or 13;
            var upper = $"\"\\u00{c:X2}\"";
            var lower = $"\"\\u00{c:x2}\"";
            var lowerReason = ReadJson(lower);
            if (named)
            {
                Expect.That(lowerReason == WireReason.NonCanonicalText, $"{lower}: {lowerReason}");
            }
            else
            {
                Expect.That(lowerReason == WireReason.None, $"{lower}: {lowerReason}");
            }

            var hasLetter = c.ToString("x2", CultureInfo.InvariantCulture)[1] is >= 'a' and <= 'f';
            if (hasLetter)
            {
                Expect.That(
                    ReadJson(upper) == WireReason.NonCanonicalText,
                    $"{upper} was accepted"
                );
            }
        }

        foreach (
            var text in new[]
            {
                "\"\\u0020\"",
                "\"\\u007f\"",
                "\"\\u00e9\"",
                "\"\\u0100\"",
                "\"\\uD83D\\uDE00\"",
                "\"\\/\"",
                "\"\\u0022\"",
                "\"\\u005c\"",
            }
        )
        {
            Expect.That(ReadJson(text) == WireReason.NonCanonicalText, $"{text}: {ReadJson(text)}");
        }
    }

    [Test]
    public void JsonReaderJudgesBadEscapesAndTruncationInTextOrder()
    {
        var cases = new (string Text, WireReason Reason)[]
        {
            ("\"\\x\"", WireReason.Syntax),
            ("\"\\u12\"", WireReason.Syntax),
            ("\"\\u00zz\"", WireReason.Syntax),
            ("\"\\u00", WireReason.UnderRead),
            ("\"\\", WireReason.UnderRead),
            ("\"abc", WireReason.UnderRead),
            ("\"", WireReason.UnderRead),
            ("", WireReason.UnderRead),
            ("\"a\u0001\"", WireReason.Syntax),
            ("\"\\/\u0001\"", WireReason.NonCanonicalText),
            ("a", WireReason.Syntax),
            // A token that starts a kind of token the slot does not take is judged at its first byte (OT-WIRE-007, P24).
            ("nul", WireReason.NullNotAllowed),
            ("nulx", WireReason.NullNotAllowed),
            ("null", WireReason.NullNotAllowed),
            ("true", WireReason.WrongType),
            ("false", WireReason.WrongType),
            ("tru", WireReason.WrongType),
            ("trux", WireReason.WrongType),
            ("fals", WireReason.WrongType),
            ("[]", WireReason.WrongType),
            ("{}", WireReason.WrongType),
            ("-1", WireReason.WrongType),
            ("\"a\" ", WireReason.Syntax),
            (" \"a\"", WireReason.Syntax),
            ("\"a\"\"b\"", WireReason.Syntax),
        };
        foreach (var (text, reason) in cases)
        {
            var got = ReadJson(text);
            Expect.That(
                got == reason,
                $"{text.Replace("\u0001", "<SOH>", StringComparison.Ordinal)}: {got}, expected {reason}"
            );
        }
    }

    [Test]
    public void JsonReaderRefusesInvalidUtf8InEveryWay()
    {
        var inputs = new byte[][]
        {
            [0x22, 0xc0, 0x80, 0x22],
            [0x22, 0xc1, 0xbf, 0x22],
            [0x22, 0xe0, 0x80, 0x80, 0x22],
            [0x22, 0xed, 0xa0, 0x80, 0x22],
            [0x22, 0xf4, 0x90, 0x80, 0x80, 0x22],
            [0x22, 0xf8, 0x88, 0x80, 0x80, 0x80, 0x22],
            [0x22, 0x80, 0x22],
            [0x22, 0xe2, 0x82, 0x22],
            [0x22, 0xff, 0x22],
        };
        foreach (var input in inputs)
        {
            var reader = new JsonReader(input);
            var reason = reader.ReadString(out _);
            Expect.That(
                reason == WireReason.InvalidUtf8,
                $"{Convert.ToHexString(input)}: {reason}"
            );
        }

        // The text ends inside a sequence: the value is incomplete.
        var cut = new JsonReader([0x22, 0xe2, 0x82]);
        Expect.That(cut.ReadString(out _) == WireReason.UnderRead, "a cut sequence is under-read");
    }

    [Test]
    public void MessagePackStringHeadersAreTheShortestAtEveryEdge()
    {
        foreach (var length in new[] { 0, 1, 31, 32, 255, 256, 65535, 65536 })
        {
            var text = new string('x', length);
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            Expect.That(writer.WriteString(text) == WireReason.None, "write");
            var bytes = buffer.WrittenSpan.ToArray();
            var header = length switch
            {
                < 32 => 1,
                < 256 => 2,
                < 65536 => 3,
                _ => 5,
            };
            Expect.That(bytes.Length == header + length, $"{length}: {bytes.Length} bytes");
            var marker = bytes[0];
            Expect.That(
                length < 32
                    ? marker == 0xa0 + length
                    : marker
                        == (
                            length < 256 ? 0xd9
                            : length < 65536 ? 0xda
                            : 0xdb
                        ),
                $"{length}: marker {marker:x2}"
            );
            var reader = new MessagePackReader(bytes);
            Expect.That(
                reader.ReadString(out var read) == WireReason.None
                    && read.Utf8Length == length
                    && reader.Finish() == WireReason.None,
                $"{length}: read"
            );
        }
    }

    [Test]
    public void MessagePackStringRefusalsComeInTheOrderOfTheHeader()
    {
        var cases = new (string Hex, WireReason Reason)[]
        {
            ("", WireReason.UnderRead),
            ("d9", WireReason.UnderRead),
            ("da00", WireReason.UnderRead),
            ("db000000", WireReason.UnderRead),
            ("d900", WireReason.NonShortest),
            ("da0001", WireReason.NonShortest),
            ("db00000001", WireReason.NonShortest),
            ("c0", WireReason.NullNotAllowed),
            ("c1", WireReason.Syntax),
            ("c40161", WireReason.WrongType),
            ("90", WireReason.WrongType),
            ("80", WireReason.WrongType),
            ("d6ff00000000", WireReason.WrongType),
            ("c3", WireReason.WrongType),
            ("a1ff", WireReason.InvalidUtf8),
            ("dbffffffff00", WireReason.UnderRead),
        };
        foreach (var (hex, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = reader.ReadString(out _);
            Expect.That(got == reason, $"{hex}: {got}, expected {reason}");
        }
    }

    [Test]
    public void AnUnpairedSurrogateIsRefusedEverywhereAndNothingIsWritten()
    {
        foreach (
            var text in new[]
            {
                Lone(0xd800),
                Lone(0xdc00),
                "a" + Lone(0xd800),
                Lone(0xd800) + "a",
                Lone(0xdc00) + Lone(0xd800),
                "ok" + Lone(0xd83d),
            }
        )
        {
            var buffer = new ArrayBufferWriter<byte>();
            Expect.That(
                new MessagePackWriter(buffer).WriteString(text) == WireReason.UnpairedSurrogate,
                text
            );
            Expect.That(
                new JsonWriter(buffer).WriteString(text) == WireReason.UnpairedSurrogate,
                text
            );
            Expect.That(
                new MessagePackWriter(buffer).WriteMapKey(0, "", text)
                    == WireReason.UnpairedSurrogate,
                text
            );
            Expect.That(
                new JsonWriter(buffer).WriteMapKey(0, "", text) == WireReason.UnpairedSurrogate,
                text
            );
            Expect.That(buffer.WrittenCount == 0, "a refusal wrote bytes");
        }
    }

    [Test]
    public void LongStringsCrossTheChunkBoundariesOfTheJsonWriter()
    {
        // Every length around the writer's chunk size, with a surrogate pair straddling the boundary.
        for (var length = 250; length < 270; length++)
        {
            foreach (var pairAt in new[] { length - 2, length - 1, 255, 256 })
            {
                if (pairAt < 0 || pairAt + 1 >= length)
                {
                    continue;
                }

                var chars = Enumerable.Repeat('a', length).ToArray();
                chars[pairAt] = '\ud83d';
                chars[pairAt + 1] = '\ude00';
                var text = new string(chars);
                var json = JsonOf(text);
                var reader = new JsonReader(Encoding.UTF8.GetBytes(json));
                Expect.That(
                    reader.ReadString(out var read) == WireReason.None && read.ToString() == text,
                    $"length {length}, pair at {pairAt}"
                );
            }
        }

        var big = string.Concat(
            Enumerable.Repeat("a\"\\" + Cp(0xe9) + Cp(0x2028) + Cp(0x1f600) + "\n", 5000)
        );
        var back = new JsonReader(Encoding.UTF8.GetBytes(JsonOf(big)));
        Expect.That(
            back.ReadString(out var bigRead) == WireReason.None && bigRead.ToString() == big,
            "a long string"
        );
        var packed = new MessagePackReader(MessagePackOf(big));
        Expect.That(
            packed.ReadString(out var packedRead) == WireReason.None
                && packedRead.ToString() == big,
            "a long str"
        );
    }

    [Test]
    public void WireStringComparesByUtf8BytesWhateverTheEscapes()
    {
        var prng = new Prng(0x51b01);
        for (var i = 0; i < 5000; i++)
        {
            var left = (string)WireKindCodecs.Scalar("string")!.RandomValue(prng);
            var right =
                prng.Next(4) == 0
                    ? left
                    : (string)WireKindCodecs.Scalar("string")!.RandomValue(prng);
            var expected = Math.Sign(
                Encoding
                    .UTF8.GetBytes(left)
                    .AsSpan()
                    .SequenceCompareTo(Encoding.UTF8.GetBytes(right))
            );
            Expect.That(
                Math.Sign(MapKeyOrder.Compare(left, right)) == expected,
                $"MapKeyOrder: {left} {right}"
            );
            var a = new JsonReader(Encoding.UTF8.GetBytes(JsonOf(left)));
            var b = new JsonReader(Encoding.UTF8.GetBytes(JsonOf(right)));
            _ = a.ReadString(out var wa);
            _ = b.ReadString(out var wb);
            Expect.That(Math.Sign(wa.CompareTo(wb)) == expected, $"WireString: {left} {right}");
            Expect.That(wa.Equals(Encoding.UTF8.GetBytes(left)), "Equals");
            Expect.That(wa.Utf8Length == Encoding.UTF8.GetByteCount(left), "Utf8Length");
            Span<byte> copy = new byte[wa.Utf8Length];
            Expect.That(
                wa.TryCopyTo(copy, out var written)
                    && copy[..written].SequenceEqual(Encoding.UTF8.GetBytes(left)),
                "TryCopyTo"
            );
            Expect.That(
                wa.Utf8Length == 0 || !wa.TryCopyTo(copy[..^1], out _),
                "a short destination is refused"
            );
        }

        // The case that UTF-16 order gets wrong: U+FF21 sorts before U+10400 in UTF-8, after it in UTF-16.
        Expect.That(MapKeyOrder.Compare("\uff21", "\ud801\udc00") < 0, "U+FF21 before U+10400");
        Expect.That(
            string.CompareOrdinal("\uff21", "\ud801\udc00") > 0,
            "the premise: UTF-16 order differs"
        );
    }

    [Test]
    public void BytesRoundTripAtEveryLengthAndTheJsonTextIsRfc4648()
    {
        var prng = new Prng(0xba5e64);
        for (var length = 0; length < 300; length++)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
            {
                bytes[i] = (byte)prng.NextUInt64();
            }

            var buffer = new ArrayBufferWriter<byte>();
            new JsonWriter(buffer).WriteBytes(bytes);
            var json = Encoding.ASCII.GetString(buffer.WrittenSpan);
            Expect.That(json == $"\"{Convert.ToBase64String(bytes)}\"", $"{length}: {json}");
            var reader = new JsonReader(buffer.WrittenSpan);
            Expect.That(
                reader.ReadBytes(out var read) == WireReason.None
                    && read!.AsSpan().SequenceEqual(bytes),
                $"{length}: read back"
            );

            var packed = new ArrayBufferWriter<byte>();
            new MessagePackWriter(packed).WriteBytes(bytes);
            var packedReader = new MessagePackReader(packed.WrittenSpan);
            Expect.That(
                packedReader.ReadBytes(out var span) == WireReason.None
                    && span.SequenceEqual(bytes)
                    && packedReader.Finish() == WireReason.None,
                $"{length}: msgpack"
            );
        }

        // A large payload crosses the base64 chunks of the writer.
        var large = new byte[10_000];
        new Prng(7).NextUInt64();
        for (var i = 0; i < large.Length; i++)
        {
            large[i] = (byte)(i * 31);
        }

        var all = new ArrayBufferWriter<byte>();
        new JsonWriter(all).WriteBytes(large);
        Expect.That(
            Encoding.ASCII.GetString(all.WrittenSpan) == $"\"{Convert.ToBase64String(large)}\"",
            "large"
        );
    }

    [Test]
    public void Base64RefusesEverythingButThePaddedStandardText()
    {
        var accepted = new[]
        {
            "\"\"",
            "\"QQ==\"",
            "\"QUI=\"",
            "\"QUJD\"",
            "\"QUJDRA==\"",
            "\"+/+/\"",
        };
        foreach (var text in accepted)
        {
            Expect.That(ReadBytesJson(text) == WireReason.None, $"{text}: {ReadBytesJson(text)}");
        }

        var refused = new[]
        {
            "\"QQ\"",
            "\"QQ=\"",
            "\"QQ===\"",
            "\"Q===\"",
            "\"====\"",
            "\"=QQQ\"",
            "\"QQ=A\"",
            "\"QR==\"",
            "\"QUJ=\"",
            "\"QUK=\"",
            "\"QUJD =\"",
            "\"QQ ==\"",
            "\" QQ==\"",
            "\"QQ==\\n\"",
            "\"-_8=\"",
            "\"QQ==QQ==\"",
            "\"QQ==\\u0041\"",
            "\"\\u0051Q==\"",
            "\"QUJD" + Cp(0xe9) + "\"",
            "\"QUJD\n\"",
        };
        foreach (var text in refused)
        {
            var reason = ReadBytesJson(text);
            Expect.That(
                reason is WireReason.NonCanonicalText or WireReason.Syntax,
                $"{text}: {reason}"
            );
        }

        // The unused bits: every last character whose low bits are not zero is refused, for both paddings.
        const string ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        for (var i = 0; i < ALPHABET.Length; i++)
        {
            var two = ReadBytesJson($"\"Q{ALPHABET[i]}==\"");
            var three = ReadBytesJson($"\"QU{ALPHABET[i]}=\"");
            Expect.That((two == WireReason.None) == (i % 16 == 0), $"Q{ALPHABET[i]}==: {two}");
            Expect.That((three == WireReason.None) == (i % 4 == 0), $"QU{ALPHABET[i]}=: {three}");
        }
    }

    [Test]
    public void BytesHeadersAreTheShortestAndTheKindsDoNotMix()
    {
        foreach (
            var (length, header) in new[] { (0, 2), (255, 2), (256, 3), (65535, 3), (65536, 5) }
        )
        {
            var bytes = new byte[length];
            var buffer = new ArrayBufferWriter<byte>();
            new MessagePackWriter(buffer).WriteBytes(bytes);
            Expect.That(buffer.WrittenCount == header + length, $"{length}: {buffer.WrittenCount}");
        }

        var cases = new (string Hex, WireReason Reason)[]
        {
            ("c500ff" + new string('0', 510), WireReason.NonShortest),
            ("c600000100", WireReason.NonShortest),
            ("c4", WireReason.UnderRead),
            ("c5ffff", WireReason.UnderRead),
            ("a0", WireReason.WrongType),
            ("90", WireReason.WrongType),
            ("c0", WireReason.NullNotAllowed),
            ("d811", WireReason.WrongType),
        };
        foreach (var (hex, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = reader.ReadBytes(out _);
            Expect.That(got == reason, $"{hex}: {got}, expected {reason}");
        }
    }

    /// <summary>A code point as a string; by number, so that no editor or formatter can rewrite it.</summary>
    private static string Cp(int codePoint) => char.ConvertFromUtf32(codePoint);

    /// <summary>A single UTF-16 code unit, which may be a lone surrogate.</summary>
    private static string Lone(int codeUnit) => ((char)codeUnit).ToString();

    private static string JsonOf(string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(new JsonWriter(buffer).WriteString(text) == WireReason.None, "write");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static byte[] MessagePackOf(string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(new MessagePackWriter(buffer).WriteString(text) == WireReason.None, "write");
        return buffer.WrittenSpan.ToArray();
    }

    private static WireReason ReadJson(string text)
    {
        var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadString(out _);
        return reason == WireReason.None ? reader.Finish() : reason;
    }

    private static WireReason ReadBytesJson(string text)
    {
        var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadBytes(out var value);
        Expect.That(
            (reason == WireReason.None) == (value is not null),
            "a refused read returned bytes"
        );
        return reason == WireReason.None ? reader.Finish() : reason;
    }
}
