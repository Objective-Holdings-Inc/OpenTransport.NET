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

/// <summary>
/// The <c>json</c> value tree on the JSON wire (OT-WIRE-540, OT-WIRE-541, OT-WIRE-512, OT-WIRE-600, OT-WIRE-604):
/// integers are <c>int64</c> in their canonical integer text, other numbers are <c>binary64</c> in the canonical
/// float text, an integer-valued number is never a float, object keys are unique and ascending by UTF-8 bytes.
/// </summary>
internal sealed class JsonTreeTests
{
    [Test]
    public void ATreeIsWrittenAndReadInItsOneText()
    {
        foreach (
            var text in new[]
            {
                "null",
                "true",
                "false",
                "0",
                "-1",
                "9223372036854775807",
                "-9223372036854775808",
                "0.5",
                "-1.5",
                "0.000001",
                "1e-7",
                "5e-324",
                "\"\"",
                "\"a\\\"b\\\\c\\n\"",
                "\"é\"",
                "[]",
                "{}",
                "[[],{}]",
                "[1,\"a\",null,true,0.5]",
                "{\"10\":1,\"9\":2,\"a\":[false]}",
                "{\"B\":1,\"a\":{\"x\":null},\"é\":3}",
                "{\"\":0}",
            }
        )
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            var reason = reader.ReadJsonValue(out var node);
            Expect.That(reason == WireReason.None, $"{text} was refused: {reason.ToCode()}");
            Expect.That(reader.Finish() == WireReason.None, $"{text}: finish");
            Expect.That(Write(node!) == text, $"{text} is not written back as it was read");
        }
    }

    [Test]
    public void IntegersAndNumbersAreTwoKinds()
    {
        Expect.That(
            Read("1")!.Kind == JsonKind.WholeNumber && Read("1")!.AsInteger == 1,
            "1 is an integer"
        );
        Expect.That(Read("-0.5")!.Kind == JsonKind.Number, "-0.5 is a number");
        Expect.That(
            Read("1.5e-7")!.Kind == JsonKind.Number,
            "a number that is not whole and has an exponent"
        );
        Expect.That(Read("1.5e-7")!.AsNumber == 1.5e-7, "the value of 1.5e-7");
        Expect.That(Read("5e-324")!.AsNumber == double.Epsilon, "the smallest subnormal");
        Expect.That(
            Read("-9223372036854775808")!.AsInteger == long.MinValue,
            "the smallest integer"
        );
        Expect.That(Read("true")!.AsBoolean && !Read("false")!.AsBoolean, "booleans");
        Expect.That(ReferenceEquals(Read("null"), JsonNode.Null), "null is the shared node");
        Expect.That(
            ReferenceEquals(Read("true"), JsonNode.FromBoolean(true)),
            "true is the shared node"
        );
    }

    [Test]
    public void TheReaderRefusesEveryOtherNumberText()
    {
        (string Text, WireReason Reason)[] cases =
        [
            ("1.0", WireReason.NonCanonicalText),
            ("1.50", WireReason.NonCanonicalText),
            ("1e3", WireReason.NonCanonicalText),
            ("1E+3", WireReason.NonCanonicalText),
            ("1e+3", WireReason.NonCanonicalText),
            ("-0", WireReason.NonCanonicalText),
            ("-0.0", WireReason.NonCanonicalText),
            ("0.0", WireReason.NonCanonicalText),
            ("0e0", WireReason.NonCanonicalText),
            ("100000000000000000000", WireReason.TooLong),
            ("123456789012345680000", WireReason.TooLong),
            ("9223372036854775808", WireReason.Range),
            ("-9223372036854775809", WireReason.Range),
            ("18446744073709551615", WireReason.Range),
            // A whole number of 2^63 or more has no writer (OT-WIRE-542), so a text that holds one is not read back (OT-WIRE-001).
            ("1e+21", WireReason.Range),
            ("-1e+25", WireReason.Range),
            ("1.7976931348623157e+308", WireReason.Range),
            ("1e+309", WireReason.Range),
            ("1e999", WireReason.NonCanonicalText),
            ("1.7976931348623159e+308", WireReason.Range),
            ("01", WireReason.Syntax),
            ("-", WireReason.Syntax),
            ("1.", WireReason.Syntax),
            ("1.e3", WireReason.Syntax),
            (".5", WireReason.Syntax),
            ("+1", WireReason.Syntax),
            ("1e", WireReason.Syntax),
            ("1e+", WireReason.Syntax),
            ("1.5.5", WireReason.Syntax),
            ("--1", WireReason.Syntax),
            ("NaN", WireReason.Syntax),
            ("Infinity", WireReason.Syntax),
            ("-Infinity", WireReason.Syntax),
            ("0x10", WireReason.Syntax),
            ("1_000", WireReason.Syntax),
        ];
        foreach (var (text, reason) in cases)
        {
            var read = TryRead(text, out var node);
            Expect.That(read == reason, $"{text} gave {read.ToCode()}, expected {reason.ToCode()}");
            Expect.That(node is null, $"{text}: a refused read returned a value");
        }
    }

    [Test]
    public void TheReaderRefusesWhatIsNotTheCanonicalStructure()
    {
        (string Text, WireReason Reason)[] cases =
        [
            ("", WireReason.UnderRead),
            ("[", WireReason.UnderRead),
            ("[1", WireReason.UnderRead),
            ("[1,", WireReason.UnderRead),
            ("{", WireReason.UnderRead),
            ("{\"a\"", WireReason.UnderRead),
            ("{\"a\":", WireReason.UnderRead),
            ("{\"a\":1", WireReason.UnderRead),
            ("tru", WireReason.UnderRead),
            ("nul", WireReason.UnderRead),
            ("\"ab", WireReason.UnderRead),
            ("trux", WireReason.Syntax),
            ("[1,]", WireReason.Syntax),
            ("[,1]", WireReason.Syntax),
            ("[1 ]", WireReason.Syntax),
            (" 1", WireReason.Syntax),
            ("1 ", WireReason.Syntax),
            ("1,2", WireReason.Syntax),
            ("[1][2]", WireReason.Syntax),
            ("{1:2}", WireReason.Syntax),
            ("{\"a\":1,}", WireReason.Syntax),
            ("{\"a\" :1}", WireReason.Syntax),
            ("'a'", WireReason.Syntax),
            ("\"\\x\"", WireReason.Syntax),
            ("\"\\/\"", WireReason.NonCanonicalText),
            ("\"\\u0041\"", WireReason.NonCanonicalText),
            ("\"\\ud83d\\ude00\"", WireReason.NonCanonicalText),
            ("{\"a\":1,\"a\":2}", WireReason.DuplicateKey),
            ("{\"b\":1,\"a\":2}", WireReason.UnsortedKey),
            ("{\"a\":1,\"b\":2,\"a\":3}", WireReason.UnsortedKey),
            ("{\"é\":1,\"z\":2}", WireReason.UnsortedKey),
            ("{\"a\":{\"b\":1,\"b\":2}}", WireReason.DuplicateKey),
            ("[{\"b\":1,\"a\":2}]", WireReason.UnsortedKey),
            ("{\"a\":[1,\"x\\u0041\"]}", WireReason.NonCanonicalText),
        ];
        foreach (var (text, reason) in cases)
        {
            var read = TryRead(text, out var node);
            Expect.That(read == reason, $"{text} gave {read.ToCode()}, expected {reason.ToCode()}");
            Expect.That(node is null, $"{text}: a refused read returned a value");
        }
    }

    [Test]
    public void TheNestingLimitCountsEveryContainer()
    {
        foreach (var levels in new[] { 63, 64, 65, 66, 200 })
        {
            foreach (
                var (open, close, name) in new[]
                {
                    ("[", "]", "arrays"),
                    ("{\"a\":", "}", "objects"),
                }
            )
            {
                var text =
                    string.Concat(Enumerable.Repeat(open, levels))
                    + "0"
                    + string.Concat(Enumerable.Repeat(close, levels));
                var read = TryRead(text, out _);
                Expect.That(
                    levels <= 64 ? read == WireReason.None : read == WireReason.Depth,
                    $"{levels} nested {name} gave {read.ToCode()}"
                );
            }
        }

        // The 64th container may hold a number, the 65th may not be opened, even empty (OT-WIRE-600, OT-WIRE-603).
        Expect.That(
            TryRead(
                string.Concat(Enumerable.Repeat("[", 65))
                    + string.Concat(Enumerable.Repeat("]", 65)),
                out _
            ) == WireReason.Depth,
            "an empty 65th array"
        );
        Expect.That(
            TryRead(
                string.Concat(Enumerable.Repeat("[", 64))
                    + "{}"
                    + string.Concat(Enumerable.Repeat("]", 64)),
                out _
            ) == WireReason.Depth,
            "an empty 65th object"
        );
        Expect.That(
            TryRead("{\"a\":" + string.Concat(Enumerable.Repeat("[", 64)), out _)
                == WireReason.Depth,
            "the depth is judged where the 65th level opens, before anything after it is read"
        );
    }

    [Test]
    public void TheWriterRefusesWhatTheWireCannotCarry()
    {
        (double Value, WireReason Reason)[] numbers =
        [
            (double.NaN, WireReason.NonFinite),
            (double.PositiveInfinity, WireReason.NonFinite),
            (double.NegativeInfinity, WireReason.NonFinite),
            (0.0, WireReason.IntegralDouble),
            (-0.0, WireReason.IntegralDouble),
            (1.0, WireReason.IntegralDouble),
            (-1.0, WireReason.IntegralDouble),
            (1e15, WireReason.IntegralDouble),
            (9007199254740993.0, WireReason.IntegralDouble),
            (9223372036854774784.0, WireReason.IntegralDouble),
            (-9223372036854775808.0, WireReason.IntegralDouble),
            (9223372036854775808.0, WireReason.Range),
            (1e19, WireReason.Range),
            (123456789012345680000.0, WireReason.Range),
            (-1e19, WireReason.Range),
            (1e20, WireReason.Range),
            (0.5, WireReason.None),
            (-0.5, WireReason.None),
            (1e21, WireReason.Range),
            (-1e21, WireReason.Range),
            (1e300, WireReason.Range),
            (double.MaxValue, WireReason.Range),
            (double.MinValue, WireReason.Range),
            (double.Epsilon, WireReason.None),
            (0.1, WireReason.None),
        ];
        foreach (var (value, reason) in numbers)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new JsonWriter(buffer);
            var written = writer.WriteJsonValue(JsonNode.FromNumber(value));
            Expect.That(
                written == reason,
                $"{value:R} gave {written.ToCode()}, expected {reason.ToCode()}"
            );
            Expect.That(
                reason == WireReason.None || buffer.WrittenCount == 0,
                $"{value:R}: a refusal writes nothing"
            );
        }

        var unpaired = new JsonWriter(new ArrayBufferWriter<byte>());
        Expect.That(
            unpaired.WriteJsonValue(JsonNode.FromString("a\ud800")) == WireReason.UnpairedSurrogate,
            "a string"
        );
        Expect.That(
            JsonNode.TryFromObject([new("a\udc00", JsonNode.Null)], out _)
                == WireReason.UnpairedSurrogate,
            "a key"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var w = new JsonWriter(new ArrayBufferWriter<byte>());
                _ = w.WriteJsonValue(null!);
            }),
            "a C# null is not a tree"
        );
    }

    [Test]
    public void AnObjectNodeSortsItsKeysByUtf8BytesAndRefusesARepeat()
    {
        // U+FF21 (ef bc a1) sorts before U+1F600 (f0 9f 98 80) in UTF-8 although its UTF-16 code unit is higher than the high surrogate's.
        var keys = new[] { "\ud83d\ude00", "\uff21", "a", "B", "é", "10", "9", string.Empty };
        var members = keys.Select(k => new KeyValuePair<string, JsonNode>(k, JsonNode.Null))
            .ToArray();
        Expect.That(JsonNode.TryFromObject(members, out var node) == WireReason.None, "built");
        var order = node!.Members.ToArray().Select(m => m.Key).ToArray();
        Expect.That(
            order.SequenceEqual(
                new[] { string.Empty, "10", "9", "B", "a", "é", "\uff21", "\ud83d\ude00" }
            ),
            string.Join("|", order)
        );
        Expect.That(
            Write(node)
                == "{\"\":null,\"10\":null,\"9\":null,\"B\":null,\"a\":null,\"é\":null,\"Ａ\":null,\"😀\":null}",
            Write(node)
        );
        Expect.That(
            JsonNode.TryFromObject(
                [new("a", JsonNode.Null), new("b", JsonNode.Null), new("a", JsonNode.Null)],
                out var again
            ) == WireReason.DuplicateKey
                && again is null,
            "a key twice is refused, not merged"
        );
        Expect.That(
            JsonNode.TryFromObject([], out var empty) == WireReason.None
                && empty!.Members.Length == 0,
            "an empty object"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
                _ = JsonNode.TryFromObject([new("a", null!)], out _)
            ),
            "a null value"
        );
    }

    [Test]
    public void TheNodeApiHoldsItsKindAndRefusesTheWrongAccessor()
    {
        var array = JsonNode.FromArray([JsonNode.FromInteger(1), JsonNode.FromString("x")]);
        Expect.That(array.Kind == JsonKind.Array && array.Items.Length == 2, "an array");
        Expect.That(array.Items[1].AsString == "x", "its second item");
        Expect.That(JsonNode.FromArray([]).Items.IsEmpty, "an empty array");
        Expect.That(
            Throws<InvalidOperationException>(() => _ = array.AsInteger),
            "an array has no integer"
        );
        Expect.That(
            Throws<InvalidOperationException>(() => _ = JsonNode.Null.AsString),
            "null has no string"
        );
        Expect.That(
            Throws<InvalidOperationException>(() => _ = JsonNode.FromInteger(1).Members.Length),
            "an integer has no members"
        );
        Expect.That(
            Throws<ArgumentNullException>(() => _ = JsonNode.FromString(null!)),
            "a null string"
        );
        Expect.That(
            Throws<ArgumentNullException>(() => _ = JsonNode.FromArray([null!])),
            "a null item"
        );
        Expect.That(JsonNode.FromNumber(0.5).AsNumber == 0.5, "a number");
        Expect.That(
            JsonNode.FromNumber(double.NaN).Kind == JsonKind.Number,
            "the tree can hold what the writer refuses"
        );
        Expect.That(JsonNode.FromInteger(long.MinValue).AsInteger == long.MinValue, "an integer");
    }

    [Test]
    public void ATreeInsideATypedValueCountsItsLevelsWithTheValue()
    {
        // A tree of 63 nested arrays inside the object of a typed value is 64 levels; one more is not.
        var inner = JsonNode.Null;
        for (var i = 0; i < 62; i++)
        {
            inner = JsonNode.FromArray([inner]);
        }

        var shape = new ObjectShape("tree");
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(writer.WriteObjectStart() == WireReason.None, "open");
        writer.WriteMemberName(shape, 0);
        Expect.That(
            writer.WriteJsonValue(JsonNode.FromArray([inner])) == WireReason.None,
            "63 arrays and the object are 64 levels"
        );
        writer.WriteObjectEnd();

        buffer.Clear();
        writer = new JsonWriter(buffer);
        Expect.That(writer.WriteObjectStart() == WireReason.None, "open");
        writer.WriteMemberName(shape, 0);
        Expect.That(
            writer.WriteJsonValue(JsonNode.FromArray([JsonNode.FromArray([inner])]))
                == WireReason.Depth,
            "64 arrays and the object are 65 levels"
        );
    }

    [Test]
    public void TreesRoundTripAndAnyDamageIsRefusedOrCanonical()
    {
        var prng = new Prng(0x7ee5);
        var codec = KindCodecs.For("json")!;
        var accepted = 0;
        for (var i = 0; i < 4_000; i++)
        {
            var original = codec.RandomValue(prng);
            Expect.That(
                codec.WriteJson(original, out var text) == WireReason.None,
                "the random tree is refused"
            );
            Expect.That(
                codec.ReadJson(text, out var read) == WireReason.None,
                Encoding.UTF8.GetString(text)
            );
            Expect.That(
                codec.Same(original, read!),
                $"{Encoding.UTF8.GetString(text)} does not read back as written"
            );
            Expect.That(
                codec.WriteJson(read!, out var again) == WireReason.None
                    && again.AsSpan().SequenceEqual(text),
                "a second write differs from the first"
            );

            for (var damage = 0; damage < 5; damage++)
            {
                var input = StrictFuzzTests.DamageText(
                    text,
                    prng,
                    "\"\\/ubfnrtTZ:.-+,{}[]0123456789abcdefABCDEFxnul =_"
                );
                var reason = codec.ReadJson(input, out var value);
                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        codec.WriteJson(value!, out var rewritten) == WireReason.None
                            && rewritten.AsSpan().SequenceEqual(input),
                        $"{Encoding.UTF8.GetString(input)} was accepted but is written as {Encoding.UTF8.GetString(rewritten)}"
                    );
                }
                else
                {
                    Expect.That(value is null, "a refused read returned a value");
                }
            }
        }

        Expect.That(accepted > 500, $"only {accepted} damaged texts were accepted");
    }

    private static string Write(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        var reason = writer.WriteJsonValue(node);
        Expect.That(reason == WireReason.None, $"the write was refused: {reason.ToCode()}");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JsonNode? Read(string text)
    {
        var reason = TryRead(text, out var node);
        Expect.That(reason == WireReason.None, $"{text} was refused: {reason.ToCode()}");
        return node;
    }

    private static WireReason TryRead(string text, out JsonNode? node)
    {
        var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadJsonValue(out node);
        if (reason == WireReason.None)
        {
            reason = reader.Finish();
        }

        if (reason != WireReason.None)
        {
            node = null;
        }

        return reason;
    }

    private static bool Throws<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }
}
