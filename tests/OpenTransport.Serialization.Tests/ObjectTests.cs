// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Tests.HandWritten;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The JSON object and union primitives (OT-WIRE-023, 523, 525, 526, 530, 531, 551, 600, 604) used the way generated
/// code uses them: the types of <c>GeneratedShapes.cs</c> are written out by hand, as the generator of a later slice
/// will write them. The texts are the spec's own: members in position order, every member written, a null member as
/// <c>null</c>, no whitespace.
/// </summary>
internal sealed class ObjectTests
{
    private const string FLAT5_TEXT =
        """{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}""";

    private static readonly Flat5 _flat5 = new(7, "x", Half.One, 5, "g");

    [Test]
    public void AnObjectIsWrittenWithEveryMemberInPositionOrder()
    {
        Expect.That(WriteFlat5(_flat5) == FLAT5_TEXT, "the text of the all-set object");
        Expect.That(
            WriteFlat5(new Flat5(0, null, Half.Zero, null, string.Empty))
                == """{"alpha":0,"beta":null,"delta":0,"epsilon":null,"gamma":""}""",
            "null members are written as null, an empty string as an empty string, a zero as a zero (OT-WIRE-551, 552)"
        );
    }

    [Test]
    public void AnObjectReadsBackAndWritesTheSameText()
    {
        foreach (
            var text in new[]
            {
                FLAT5_TEXT,
                """{"alpha":-2147483648,"beta":null,"delta":65500,"epsilon":null,"gamma":"a\nb\"c\\"}""",
                """{"alpha":0,"beta":"","delta":-0,"epsilon":0,"gamma":""}""",
            }
        )
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            Expect.That(Flat5Codec.Read(ref reader, out var value) == WireReason.None, text);
            Expect.That(reader.Finish() == WireReason.None, "the text ends with the object");
            Expect.That(WriteFlat5(value!) == text, $"{text} is not written back");
        }
    }

    [Test]
    public void AnObjectWithoutMembersIsBraces()
    {
        var empty = new ObjectShape();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(writer.WriteObjectStart() == WireReason.None, "open");
        writer.WriteObjectEnd();
        Expect.That(Encoding.UTF8.GetString(buffer.WrittenSpan) == "{}", "the empty object is {}");
        var reader = new JsonReader("{}"u8);
        Expect.That(reader.ReadObjectBegin() == WireReason.None, "begin");
        Expect.That(reader.ReadObjectEnd(empty) == WireReason.None, "end");
        Expect.That(reader.Finish() == WireReason.None, "finish");
        Expect.That(
            Refusal(empty, """{"a":1}"""u8) == WireReason.UnknownMember,
            "a member of an empty type"
        );
        Expect.That(
            Refusal(empty, "{,}"u8) == WireReason.Syntax,
            "a separator with nothing before it"
        );
    }

    [Test]
    public void ObjectsNestAndKeepTheirNullableAndListMembers()
    {
        var holder = new Holder(_flat5, null, [_flat5, new Flat5(1, null, Half.Zero, null, "")]);
        var text = WriteHolder(holder);
        Expect.That(
            text
                == $$"""{"flat":{{FLAT5_TEXT}},"leaf":null,"rows":[{{FLAT5_TEXT}},{"alpha":1,"beta":null,"delta":0,"epsilon":null,"gamma":""}]}""",
            text
        );
        var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
        Expect.That(HolderCodec.Read(ref reader, out var read) == WireReason.None, "read");
        Expect.That(reader.Finish() == WireReason.None, "finish");
        Expect.That(read!.Leaf is null && read.Rows.Count == 2, "leaf null, two rows");
        Expect.That(WriteHolder(read) == text, "written back");
        var present = new Holder(_flat5, _flat5, []);
        Expect.That(
            WriteHolder(present) == $$"""{"flat":{{FLAT5_TEXT}},"leaf":{{FLAT5_TEXT}},"rows":[]}""",
            "a present nullable object and an empty list"
        );
    }

    [Test]
    public void TheFirstFaultInTheTextDecidesWhichRuleIsBroken()
    {
        (string Text, WireReason Reason)[] cases =
        [
            // OT-WIRE-526, entry by entry: undeclared, then repeated, then out of order, then missing.
            (
                """{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g","zeta":0}""",
                WireReason.UnknownMember
            ),
            (
                """{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g","alpha":0}""",
                WireReason.DuplicateKey
            ),
            (
                """{"alpha":7,"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}""",
                WireReason.DuplicateKey
            ),
            (
                """{"gamma":"g","epsilon":5,"delta":1,"beta":"x","alpha":7}""",
                WireReason.MemberOrder
            ),
            ("""{"alpha":7,"gamma":"g"}""", WireReason.MemberOrder),
            ("""{"alpha":7,"beta":"x","delta":1,"epsilon":5}""", WireReason.MissingMember),
            ("""{"alpha":7}""", WireReason.MissingMember),
            ("{}", WireReason.MissingMember),
            (
                """{"Alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}""",
                WireReason.UnknownMember
            ),
            ("""{"alphas":7}""", WireReason.UnknownMember),
            ("""{"alph":7}""", WireReason.UnknownMember),
            ("""{"":7}""", WireReason.UnknownMember),
            ("""{"é":7}""", WireReason.UnknownMember),
            ("""{"zeta":1,"alpha":7}""", WireReason.UnknownMember),
            ("""{"alpha":7,"zeta":1,"beta":"x"}""", WireReason.UnknownMember),
            // The fault of an earlier token comes before the fault of a later one.
            ("""{"alpha":"x","zeta":1}""", WireReason.WrongType),
            ("""{"zeta":1,"alpha":"x"}""", WireReason.UnknownMember),
            ("""{"alpha":x,"beta":"y"}""", WireReason.Syntax),
            // A token that starts another kind of token is wrong-type at its first byte, cut or not (OT-WIRE-007, P24).
            ("""{"alpha":tru""", WireReason.WrongType),
            ("""{"alpha":trux}""", WireReason.WrongType),
            ("""{"alpha":nul""", WireReason.NullNotAllowed),
            ("""{"alpha":"x","beta""", WireReason.WrongType),
            // OT-WIRE-023: any escape in a member name, whatever it decodes to and whatever follows.
            ("""{"\u0061lpha":7}""", WireReason.EscapedName),
            ("""{"a\u006cpha":7}""", WireReason.EscapedName),
            ("""{"alp\/ha":7}""", WireReason.EscapedName),
            ("""{"alpha\n":7}""", WireReason.EscapedName),
            ("""{"\ud800":7}""", WireReason.EscapedName),
            ("{\"a\\n\u0001\":7}", WireReason.EscapedName),
            ("{\"\\n\":7,\"alpha\":7}", WireReason.EscapedName),
            ("""{"\x":7}""", WireReason.Syntax),
            ("""{"alpha\u12""", WireReason.UnderRead),
            ("""{"alpha\""", WireReason.UnderRead),
            ("{\"alp\u0001ha\":7}", WireReason.Syntax),
            // Names are strings.
            ("{1:2}", WireReason.Syntax),
            ("{null:1}", WireReason.Syntax),
            ("{alpha:1}", WireReason.Syntax),
            ("""{"alpha":1,}""", WireReason.Syntax),
            ("""{"alpha"1}""", WireReason.Syntax),
            ("""{"alpha" :1}""", WireReason.Syntax),
            ("""{"alpha":1 }""", WireReason.Syntax),
            // A cut text is under-read at the byte where it stops.
            ("{", WireReason.UnderRead),
            ("""{"alpha""", WireReason.UnderRead),
            ("{\"alpha\"", WireReason.UnderRead),
            ("""{"alpha":""", WireReason.UnderRead),
            ("""{"alpha":7""", WireReason.UnderRead),
            ("""{"alpha":7,""", WireReason.UnderRead),
            // The token is not an object.
            ("", WireReason.UnderRead),
            ("[]", WireReason.WrongType),
            ("""[7,"x",1,5,"g"]""", WireReason.WrongType),
            ("\"x\"", WireReason.WrongType),
            ("7", WireReason.WrongType),
            ("-7", WireReason.WrongType),
            ("true", WireReason.WrongType),
            ("false", WireReason.WrongType),
            ("null", WireReason.NullNotAllowed),
            ("x", WireReason.Syntax),
            // A member's own value is judged by its kind.
            (
                """{"alpha":null,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}""",
                WireReason.NullNotAllowed
            ),
            (
                """{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":null}""",
                WireReason.NullNotAllowed
            ),
            (
                """{"alpha":"7","beta":"x","delta":1,"epsilon":5,"gamma":"g"}""",
                WireReason.WrongType
            ),
            (
                """{"alpha":7.0,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}""",
                WireReason.NonCanonicalText
            ),
            ("""{"alpha":7,"beta":7,"delta":1,"epsilon":5,"gamma":"g"}""", WireReason.WrongType),
            ("""{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g"} """, WireReason.Syntax),
            ("""{"alpha":7,"beta":"x","delta":1,"epsilon":5,"gamma":"g"}{}""", WireReason.Syntax),
        ];
        foreach (var (text, reason) in cases)
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            var read = Flat5Codec.Read(ref reader, out var value);
            if (read == WireReason.None)
            {
                read = reader.Finish();
            }

            Expect.That(read == reason, $"{text} gave {read.ToCode()}, expected {reason.ToCode()}");
            Expect.That(read != WireReason.None || value is not null, text);
        }

        byte[] notUtf8 =
        [
            (byte)'{',
            (byte)'"',
            (byte)'a',
            0xff,
            (byte)'"',
            (byte)':',
            (byte)'1',
            (byte)'}',
        ];
        var invalid = new JsonReader(notUtf8);
        Expect.That(
            Flat5Codec.Read(ref invalid, out _) == WireReason.InvalidUtf8,
            "a name that is not UTF-8"
        );
    }

    [Test]
    public void ARefusedReadReturnsNoValue()
    {
        var reader = new JsonReader("""{"alpha":7,"beta":"x"}"""u8);
        Expect.That(
            Flat5Codec.Read(ref reader, out var value) == WireReason.MissingMember,
            "missing"
        );
        Expect.That(value is null, "a refused read leaves the value at its default");
    }

    [Test]
    public void TheMembersOfTheBaseTypesComeFirst()
    {
        // The three levels of the spec's worked example: root id and kind, mid createdAt, leaf zoom, note, title.
        var shape = new ObjectShape("id", "kind", "createdAt", "zoom", "note", "title");
        Expect.That(shape.Count == 6, "six members");
        Expect.That(
            Refusal(shape, """{"zoom":3,"note":"n","title":"t","id":"x"}"""u8)
                == WireReason.MemberOrder,
            "the members of the base types come first"
        );
        Expect.That(
            Refusal(shape, """{"id":"x","kind":"d","createdAt":"c","note":"n","zoom":3}"""u8)
                == WireReason.MemberOrder,
            "note (position 4) before zoom (position 3)"
        );
        Expect.That(
            Refusal(
                shape,
                """{"id":"x","kind":"d","createdAt":"c","zoom":"3","note":"n","title":"t"}"""u8
            ) == WireReason.None,
            "the order of the members of all three levels"
        );
    }

    [Test]
    public void ShapesRefuseWhatIsNotAWireName()
    {
        foreach (var bad in new[] { "", "Alpha", "a_b", "a-b", "1a", "é", "a b", "a.b", "$type" })
        {
            Expect.That(!ObjectShape.IsWireName(bad), $"'{bad}' is not a wire name");
            Expect.That(
                Throws<ArgumentException>(() => _ = new ObjectShape("ok", bad)),
                $"'{bad}' is refused by the constructor"
            );
        }

        foreach (var good in new[] { "a", "aB", "alpha", "a1", "zoom9X", "m00" })
        {
            Expect.That(ObjectShape.IsWireName(good), $"'{good}' is a wire name");
        }

        Expect.That(
            Throws<ArgumentException>(() => _ = new ObjectShape("a", "b", "a")),
            "a name twice"
        );
        Expect.That(new ObjectShape().Count == 0, "an empty shape is legal");
        Expect.That(Throws<ArgumentException>(() => _ = new UnionShape()), "a union without cases");
        Expect.That(Throws<ArgumentException>(() => _ = new UnionShape("a", "a")), "a case twice");
        Expect.That(Throws<ArgumentException>(() => _ = new UnionShape("")), "an empty case id");
        foreach (var id in new[] { "Square", "\u00e9lan", "a_b", "1a", "a\ud800" })
        {
            Expect.That(
                Throws<ArgumentException>(() => _ = new UnionShape(id)),
                $"the case id '{id}' is no wire name (OT-WIRE-527)"
            );
        }

        Expect.That(new UnionShape("a", "b").Count == 2, "two cases");
    }

    [Test]
    public void ProgrammerErrorsThrowAndInputErrorsDoNot()
    {
        Expect.That(
            Throws<ArgumentOutOfRangeException>(() =>
            {
                var reader = new JsonReader("{}"u8);
                _ = reader.ReadObjectBegin();
                _ = reader.ReadMemberName(Flat5Codec.Shape, 5);
            }),
            "a position past the shape"
        );
        Expect.That(
            Throws<ArgumentOutOfRangeException>(() =>
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new JsonWriter(buffer);
                _ = writer.WriteObjectStart();
                writer.WriteMemberName(Flat5Codec.Shape, -1);
            }),
            "a negative position"
        );
        Expect.That(
            Throws<InvalidOperationException>(() =>
            {
                var reader = new JsonReader("""{"alpha":1}"""u8);
                _ = reader.ReadMemberName(Flat5Codec.Shape, 0);
            }),
            "a member name read with no object open"
        );
        Expect.That(
            Throws<ArgumentOutOfRangeException>(() =>
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new JsonWriter(buffer);
                _ = writer.WriteUnionBegin(FigureCodec.Cases, 2);
            }),
            "a case past the union"
        );
    }

    [Test]
    public void ObjectsAreRefusedBeyondSixtyFourLevelsWhereTheyOpen()
    {
        var one = new ObjectShape("a");
        for (var levels = 62; levels <= 66; levels++)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new JsonWriter(buffer);
            var written = 0;
            var reason = WireReason.None;
            while (written < levels && reason == WireReason.None)
            {
                reason = writer.WriteObjectStart();
                if (reason == WireReason.None)
                {
                    writer.WriteMemberName(one, 0);
                    written++;
                }
            }

            Expect.That(
                (levels <= 64) == (reason == WireReason.None),
                $"{levels} nested objects: writer gave {reason.ToCode()}"
            );
            Expect.That(
                reason != WireReason.Depth || written == 64,
                "the 65th object is refused where it opens"
            );
            Expect.That(
                reason != WireReason.Depth
                    || Encoding
                        .UTF8.GetString(buffer.WrittenSpan)
                        .EndsWith("\"a\":", StringComparison.Ordinal),
                "nothing of the refused level is written"
            );

            var text = new StringBuilder();
            for (var i = 0; i < levels; i++)
            {
                text.Append("{\"a\":");
            }

            var reader = new JsonReader(Encoding.UTF8.GetBytes(text.ToString()));
            var read = WireReason.None;
            var opened = 0;
            while (read == WireReason.None && opened < levels)
            {
                read = reader.ReadObjectBegin();
                if (read == WireReason.None)
                {
                    read = reader.ReadMemberName(one, 0);
                    opened++;
                }
            }

            Expect.That(
                (levels <= 64) == (read == WireReason.None),
                $"{levels} nested objects: reader gave {read.ToCode()}"
            );
        }

        // An empty object at the 65th level is refused like one that holds a member (OT-WIRE-603).
        var deep = new JsonReader(
            Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"a\":", 64)) + "{}")
        );
        var deepReason = WireReason.None;
        for (var i = 0; i < 64 && deepReason == WireReason.None; i++)
        {
            deepReason = deep.ReadObjectBegin();
            if (deepReason == WireReason.None)
            {
                deepReason = deep.ReadMemberName(one, 0);
            }
        }

        Expect.That(deepReason == WireReason.None, "64 levels open");
        Expect.That(deep.ReadObjectBegin() == WireReason.Depth, "the empty 65th object is depth");
    }

    [Test]
    public void AUnionIsWrittenWithItsTypeFirstAndReadsBack()
    {
        Expect.That(
            WriteFigure(new Circle("c", 5)) == """{"$type":"circle","label":"c","radius":5}""",
            "a circle"
        );
        Expect.That(
            WriteFigure(new Circle(null, 1)) == """{"$type":"circle","label":null,"radius":1}""",
            "a circle with a null label"
        );
        Expect.That(WriteFigure(new Square(3)) == """{"$type":"square","side":3}""", "a square");
        foreach (
            var text in new[]
            {
                """{"$type":"circle","label":"c","radius":5}""",
                """{"$type":"square","side":3}""",
            }
        )
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            Expect.That(FigureCodec.Read(ref reader, out var value) == WireReason.None, text);
            Expect.That(reader.Finish() == WireReason.None, "finish");
            Expect.That(WriteFigure(value!) == text, $"{text} is not written back");
        }
    }

    [Test]
    public void AUnionIsRefusedByItsTagBeforeItsMembers()
    {
        (string Text, WireReason Reason)[] cases =
        [
            ("{}", WireReason.UnionTag),
            ("""{"side":3}""", WireReason.UnionTag),
            ("""{"side":3,"$type":"square"}""", WireReason.UnionTag),
            ("""{"$typ":"square"}""", WireReason.UnionTag),
            ("""{"$Type":"square"}""", WireReason.UnionTag),
            ("""{"$type":"triangle","side":3}""", WireReason.UnionTag),
            ("""{"$type":"Square","side":3}""", WireReason.UnionTag),
            ("""{"$type":"","side":3}""", WireReason.UnionTag),
            ("""{"$type":1,"side":3}""", WireReason.WrongType),
            ("""{"$type":["square"],"side":3}""", WireReason.WrongType),
            ("""{"$type":null,"side":3}""", WireReason.NullNotAllowed),
            ("""{"\u0024type":"square","side":3}""", WireReason.EscapedName),
            ("""{"$type":"squ\u0061re","side":3}""", WireReason.NonCanonicalText),
            ("""{"$type":"square"}""", WireReason.MissingMember),
            ("""{"$type":"square","sid":3}""", WireReason.UnknownMember),
            ("""{"$type":"square","side":3,"side":3}""", WireReason.DuplicateKey),
            ("""{"$type":"square","side":3,"$type":"square"}""", WireReason.UnknownMember),
            ("""{"$type":"circle","radius":1,"label":null}""", WireReason.MemberOrder),
            ("""{"$type":"circle","label":null}""", WireReason.MissingMember),
            ("""{"$type":"square","label":null}""", WireReason.UnknownMember),
            ("""{"$type":"square","side":3""", WireReason.UnderRead),
            ("""{"$type":"square",""", WireReason.UnderRead),
            ("{\"$type\":\"square\"", WireReason.UnderRead),
            ("""{"$type":""", WireReason.UnderRead),
            ("""{"$type""", WireReason.UnderRead),
            ("[]", WireReason.WrongType),
            ("\"square\"", WireReason.WrongType),
            ("null", WireReason.NullNotAllowed),
            ("""{"$type":"square","side":3} """, WireReason.Syntax),
        ];
        foreach (var (text, reason) in cases)
        {
            var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
            var read = FigureCodec.Read(ref reader, out var value);
            if (read == WireReason.None)
            {
                read = reader.Finish();
            }

            Expect.That(read == reason, $"{text} gave {read.ToCode()}, expected {reason.ToCode()}");
            Expect.That(read != WireReason.None || value is not null, text);
        }
    }

    [Test]
    public void ARefusedWriteOfAnObjectNamesTheRule()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(
            Flat5Codec.Write(ref writer, new Flat5(1, null, Half.NaN, null, "g"))
                == WireReason.NonFinite,
            "a NaN binary16 member"
        );
        buffer.Clear();
        writer = new JsonWriter(buffer);
        Expect.That(
            Flat5Codec.Write(ref writer, new Flat5(1, "\ud800", Half.One, null, "g"))
                == WireReason.UnpairedSurrogate,
            "an unpaired surrogate in a string member"
        );
        buffer.Clear();
        writer = new JsonWriter(buffer);
        Expect.That(
            Flat5Codec.Write(ref writer, new Flat5(1, null, Half.One, null, null!))
                == WireReason.NullNotAllowed,
            "null in a member that is not nullable"
        );
        Expect.That(buffer.WrittenCount == 0, "the generated code checks before it writes");
    }

    [Test]
    public void ObjectsAreCanonicalOnAnyMutation()
    {
        // Whatever the object reader accepts, the writer writes back byte for byte (OT-WIRE-001).
        var prng = new Prng(0x0b1ec7);
        var accepted = 0;
        var holders = new[]
        {
            _flat5,
            new Flat5(-1, null, Half.Zero, null, "é\u0001\"\\\ud83d\ude00"),
            new Flat5(int.MaxValue, "", BitConverter.UInt16BitsToHalf(0x0001), int.MinValue, "z"),
        };
        foreach (var flat in holders)
        {
            var original = Encoding.UTF8.GetBytes(WriteFlat5(flat));
            for (var i = 0; i < 20_000; i++)
            {
                var input = StrictFuzzTests.DamageText(
                    original,
                    prng,
                    "\"\\/ubfnrtTZ:.-+,{}[]0123456789abcdefABCDEFxnul =_$"
                );
                var reader = new JsonReader(input);
                var reason = Flat5Codec.Read(ref reader, out var value);
                if (reason == WireReason.None)
                {
                    reason = reader.Finish();
                }

                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        WriteFlat5(value!) == Encoding.UTF8.GetString(input),
                        $"{Encoding.UTF8.GetString(input)} was accepted but is written as {WriteFlat5(value!)}"
                    );
                }
                else
                {
                    Expect.That(reason != WireReason.None, "a refusal names a reason");
                }
            }
        }

        Expect.That(accepted > 100, $"only {accepted} damaged texts were accepted");
    }

    private static WireReason Refusal(ObjectShape shape, ReadOnlySpan<byte> text)
    {
        var reader = new JsonReader(text);
        var reason = reader.ReadObjectBegin();
        for (var i = 0; i < shape.Count && reason == WireReason.None; i++)
        {
            reason = reader.ReadMemberName(shape, i);
            if (reason == WireReason.None)
            {
                reason = reader.ReadString(out _);
            }
        }

        return reason == WireReason.None ? reader.ReadObjectEnd(shape) : reason;
    }

    private static string WriteFlat5(Flat5 value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(Flat5Codec.Write(ref writer, value) == WireReason.None, "write Flat5");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string WriteHolder(Holder value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(HolderCodec.Write(ref writer, value) == WireReason.None, "write Holder");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string WriteFigure(Figure value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        Expect.That(FigureCodec.Write(ref writer, value) == WireReason.None, "write Figure");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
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
