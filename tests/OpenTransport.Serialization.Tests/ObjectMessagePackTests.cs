// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.Serialization.Tests.HandWritten;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The MessagePack object, union and <c>json</c> tree primitives (design lock D19, OT-WIRE-007, 512, 520, 521, 530,
/// 531, 540, 541, 542, 600, 603, 604) on the branches that <c>objects.json</c> does not reach: the order of faults when
/// a header has several, the tokens a tag may be, a union whose ids are not given in tag order, the writers' refusals,
/// and the programmer errors.
/// </summary>
internal sealed class ObjectMessagePackTests
{
    private static readonly ObjectShape _two = new("alpha", "beta");
    private static readonly UnionShape _shapes = new("square", "circle");
    private static readonly ObjectShape[] _shapeMembers = [new("side"), new("label", "radius")];

    [Test]
    public void ABodyThatIsNotAnArrayIsRefusedBeforeItsLength()
    {
        (string Hex, WireReason Reason)[] cases =
        [
            ("", WireReason.UnderRead),
            ("c0", WireReason.NullNotAllowed),
            ("c1", WireReason.Syntax),
            ("a0", WireReason.WrongType),
            ("01", WireReason.WrongType),
            ("80", WireReason.WrongType),
            ("c2", WireReason.WrongType),
            ("d5183c00", WireReason.WrongType),
            ("dc", WireReason.UnderRead),
            ("dc00", WireReason.UnderRead),
            ("dc0002", WireReason.NonShortest),
            ("dd00000002", WireReason.NonShortest),
            ("9201", WireReason.UnderRead),
            ("93010203", WireReason.UnknownMember),
            ("90", WireReason.MissingMember),
            ("91c0", WireReason.MissingMember),
        ];
        foreach (var (hex, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = reader.ReadObjectBegin(_two);
            Expect.That(got == reason, $"{hex} gave {got.ToCode()}, expected {reason.ToCode()}");
        }

        var exact = new MessagePackReader(Convert.FromHexString("920102"));
        Expect.That(exact.ReadObjectBegin(_two) == WireReason.None, "an array of exactly N items");
    }

    [Test]
    public void TheDepthOfAnObjectIsJudgedBeforeItsLength()
    {
        // 64 open arrays, then an object whose array is the 65th level and also too short: the depth is the reason.
        var reader = new MessagePackReader(Convert.FromHexString(Levels(64) + "90"));
        for (var i = 0; i < 64; i++)
        {
            Expect.That(reader.ReadArrayHeader(out _) == WireReason.None, "an open level");
        }

        Expect.That(
            reader.ReadObjectBegin(_two) == WireReason.Depth,
            "the 65th level is depth, not missing-member"
        );

        var union = new MessagePackReader(Convert.FromHexString(Levels(64) + "90"));
        for (var i = 0; i < 64; i++)
        {
            _ = union.ReadArrayHeader(out _);
        }

        Expect.That(
            union.ReadUnionBegin(_shapes, _shapeMembers, out _) == WireReason.Depth,
            "an empty union array at the 65th level is depth, not union-tag"
        );
    }

    [Test]
    public void ATagIsAnIntegerThatNamesACaseAndEveryOtherTokenIsAUnionTag()
    {
        (string Hex, WireReason Reason)[] cases =
        [
            ("90", WireReason.UnionTag),
            ("91c0", WireReason.UnionTag),
            ("91c2", WireReason.UnionTag),
            ("91ff", WireReason.UnionTag),
            ("91e0", WireReason.UnionTag),
            ("91a1" + "78", WireReason.UnionTag),
            ("91cb3ff0000000000000", WireReason.UnionTag),
            ("91ca3f800000", WireReason.UnionTag),
            ("91d5183c00", WireReason.UnionTag),
            ("91c40100", WireReason.UnionTag),
            ("9190", WireReason.UnionTag),
            ("9180", WireReason.UnionTag),
            ("9102", WireReason.UnionTag),
            ("917f", WireReason.UnionTag),
            ("91cc80", WireReason.UnionTag),
            ("91cfffffffffffffffff", WireReason.UnionTag),
            ("91d38000000000000000", WireReason.UnionTag),
            ("91c1", WireReason.Syntax),
            ("91cc", WireReason.UnderRead),
            ("91cd00", WireReason.UnderRead),
            ("91cc00", WireReason.NonShortest),
            ("91cd0001", WireReason.NonShortest),
            ("91d000", WireReason.NonShortest),
            ("93050000", WireReason.UnionTag),
        ];
        foreach (var (hex, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = reader.ReadUnionBegin(_shapes, _shapeMembers, out var index);
            Expect.That(got == reason, $"{hex} gave {got.ToCode()}, expected {reason.ToCode()}");
            Expect.That(index == 0, $"{hex}: a refused read left an index");
        }
    }

    [Test]
    public void TheTagIsTheRankOfTheIdWhateverOrderTheIdsAreGivenIn()
    {
        // "square" is given first and is case 0, but "circle" < "square" by bytes, so circle has tag 0 and square tag 1.
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        Expect.That(
            writer.WriteUnionBegin(_shapes, 0, _shapeMembers[0]) == WireReason.None,
            "square is written"
        );
        writer.WriteInt32(3);
        writer.EndContainer();
        Expect.That(Convert.ToHexString(buffer.WrittenSpan) == "920103", "square has the tag 1");

        buffer.ResetWrittenCount();
        writer = new MessagePackWriter(buffer);
        Expect.That(
            writer.WriteUnionBegin(_shapes, 1, _shapeMembers[1]) == WireReason.None,
            "circle is written"
        );
        writer.WriteNull();
        writer.WriteInt32(5);
        writer.EndContainer();
        Expect.That(Convert.ToHexString(buffer.WrittenSpan) == "9300C005", "circle has the tag 0");

        var reader = new MessagePackReader(Convert.FromHexString("920103"));
        Expect.That(
            reader.ReadUnionBegin(_shapes, _shapeMembers, out var index) == WireReason.None
                && index == 0,
            "the tag 1 is the case given first"
        );
        reader = new MessagePackReader(Convert.FromHexString("9300c005"));
        Expect.That(
            reader.ReadUnionBegin(_shapes, _shapeMembers, out index) == WireReason.None
                && index == 1,
            "the tag 0 is the case given second"
        );
    }

    [Test]
    public void ATagBeyondTheFixintIsWrittenAndReadInItsShortestForm()
    {
        // 130 cases c000 .. c129 given in reverse: the tags run 0 to 129 and 128 and 129 need the uint 8 format.
        var ids = Enumerable.Range(0, 130).Select(i => $"c{i:D3}").Reverse().ToArray();
        var cases = new UnionShape(ids);
        var members = Enumerable.Range(0, 130).Select(_ => new ObjectShape()).ToArray();
        var first = Array.IndexOf(ids, "c128");
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        Expect.That(
            writer.WriteUnionBegin(cases, first, members[first]) == WireReason.None,
            "the 129th case is written"
        );
        Expect.That(
            Convert.ToHexString(buffer.WrittenSpan) == "91CC80",
            "the tag 128 is a uint 8, never a longer form"
        );
        var reader = new MessagePackReader(buffer.WrittenSpan);
        Expect.That(
            reader.ReadUnionBegin(cases, members, out var index) == WireReason.None
                && index == first,
            "and reads back to the same case"
        );
        var wrong = new MessagePackReader(Convert.FromHexString("91cc82"));
        Expect.That(
            wrong.ReadUnionBegin(cases, members, out _) == WireReason.UnionTag,
            "the tag 130 names no case of 130"
        );
    }

    [Test]
    public void AnObjectWriterRefusesTheSixtyFifthLevelWithNothingWritten()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        for (var i = 0; i < 64; i++)
        {
            Expect.That(writer.WriteObjectBegin(_two) == WireReason.None, "an open level");
        }

        var before = buffer.WrittenCount;
        Expect.That(writer.WriteObjectBegin(new ObjectShape()) == WireReason.Depth, "object");
        Expect.That(
            writer.WriteUnionBegin(_shapes, 0, _shapeMembers[0]) == WireReason.Depth,
            "union"
        );
        Expect.That(buffer.WrittenCount == before, "a refused level writes nothing");
    }

    [Test]
    public void ProgrammerErrorsThrowAndInputErrorsDoNot()
    {
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var reader = new MessagePackReader("90"u8);
                _ = reader.ReadObjectBegin(null!);
            }),
            "a null shape on read"
        );
        Expect.That(
            Throws<ArgumentException>(() =>
            {
                var reader = new MessagePackReader("9100"u8);
                _ = reader.ReadUnionBegin(_shapes, _shapeMembers.AsSpan(0, 1), out _);
            }),
            "one shape short of the cases"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var reader = new MessagePackReader("9100"u8);
                _ = reader.ReadUnionBegin(null!, _shapeMembers, out _);
            }),
            "a null union shape on read"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                _ = writer.WriteObjectBegin(null!);
            }),
            "a null shape on write"
        );
        Expect.That(
            Throws<ArgumentOutOfRangeException>(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                _ = writer.WriteUnionBegin(_shapes, 2, _shapeMembers[0]);
            }),
            "a case past the union"
        );
        Expect.That(
            Throws<ArgumentOutOfRangeException>(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                _ = writer.WriteUnionBegin(_shapes, -1, _shapeMembers[0]);
            }),
            "a negative case"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                _ = writer.WriteUnionBegin(_shapes, 0, null!);
            }),
            "a null case shape"
        );
        Expect.That(
            Throws<ArgumentNullException>(() =>
            {
                var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
                _ = writer.WriteJsonValue(null!);
            }),
            "a null tree"
        );
    }

    [Test]
    public void TheMessagePackReaderRefusesWhatIsNotATree()
    {
        (string Hex, WireReason Reason)[] cases =
        [
            ("", WireReason.UnderRead),
            ("c1", WireReason.Syntax),
            ("ca3f800000", WireReason.WrongType),
            ("c40100", WireReason.WrongType),
            ("c7010000", WireReason.WrongType),
            ("d4000000", WireReason.WrongType),
            ("d5183c00", WireReason.WrongType),
            ("d811123e4567e89b42d3a456426614174000", WireReason.WrongType),
            ("d6ff00000000", WireReason.WrongType),
            ("cb7ff0000000000000", WireReason.NonFinite),
            ("cbfff0000000000000", WireReason.NonFinite),
            ("cb0000000000000000", WireReason.IntegralDouble),
            ("cb8000000000000000", WireReason.IntegralDouble),
            ("cbc3e0000000000000", WireReason.IntegralDouble),
            ("cb43dfffffffffffff", WireReason.IntegralDouble),
            ("cb43e0000000000000", WireReason.Range),
            ("cbc3e0000000000001", WireReason.Range),
            ("cb7fefffffffffffff", WireReason.Range),
            ("cb", WireReason.UnderRead),
            ("cb3fe00000", WireReason.UnderRead),
            ("cc05", WireReason.NonShortest),
            ("cd0005", WireReason.NonShortest),
            ("d0ff", WireReason.NonShortest),
            ("cf8000000000000000", WireReason.Range),
            ("d38000000000000000", WireReason.None),
            ("a1", WireReason.UnderRead),
            ("d90161", WireReason.NonShortest),
            ("a1ff", WireReason.InvalidUtf8),
            ("92", WireReason.UnderRead),
            ("dc0000", WireReason.NonShortest),
            ("9201", WireReason.UnderRead),
            ("91c1", WireReason.Syntax),
            ("81a161", WireReason.UnderRead),
            ("8101a1", WireReason.WrongType),
            ("81c001", WireReason.NullNotAllowed),
            ("82a16101a16102", WireReason.DuplicateKey),
            ("82a16201a16102", WireReason.UnsortedKey),
            ("83a16101a16201a16102", WireReason.UnsortedKey),
            ("82a1610ca16202", WireReason.None),
            ("81a16103", WireReason.None),
        ];
        foreach (var (hex, reason) in cases)
        {
            var reader = new MessagePackReader(Convert.FromHexString(hex));
            var got = reader.ReadJsonValue(out var tree);
            Expect.That(got == reason, $"{hex} gave {got.ToCode()}, expected {reason.ToCode()}");
            Expect.That(
                (got == WireReason.None) == (tree is not null),
                $"{hex}: the value and the reason disagree"
            );
        }
    }

    [Test]
    public void ATreeKeepsItsNestingLevelsWithTheSlotThatHoldsIt()
    {
        // A tree of 63 nested arrays inside an object is 64 levels; one more is refused where it opens.
        var inside = new MessagePackReader(Convert.FromHexString(Levels(64) + "00"));
        Expect.That(inside.ReadArrayHeader(out _) == WireReason.None, "the object's own level");
        Expect.That(inside.ReadJsonValue(out var tree) == WireReason.None, "63 more levels");
        Expect.That(tree is not null, "a tree");

        var tooDeep = new MessagePackReader(Convert.FromHexString(Levels(65) + "00"));
        Expect.That(tooDeep.ReadArrayHeader(out _) == WireReason.None, "the object's own level");
        Expect.That(
            tooDeep.ReadJsonValue(out _) == WireReason.Depth,
            "64 levels in a tree inside a container is 65"
        );
    }

    [Test]
    public void TheMessagePackWriterRefusesWhatTheWireCannotCarryInATree()
    {
        var lone = JsonNode.FromString("\ud800");
        var surrogateKey = JsonNode.TryFromObject(
            [new KeyValuePair<string, JsonNode>("\udc00", JsonNode.Null)],
            out var keyed
        );
        Expect.That(surrogateKey == WireReason.UnpairedSurrogate, "a key is checked when built");
        Expect.That(keyed is null, "and the tree is not made");
        (JsonNode Tree, WireReason Reason)[] cases =
        [
            (lone, WireReason.UnpairedSurrogate),
            (JsonNode.FromArray([lone]), WireReason.UnpairedSurrogate),
            (JsonNode.FromNumber(double.NaN), WireReason.NonFinite),
            (JsonNode.FromNumber(double.NegativeInfinity), WireReason.NonFinite),
            (JsonNode.FromNumber(-0.0), WireReason.IntegralDouble),
            (JsonNode.FromNumber(9007199254740992.0), WireReason.IntegralDouble),
            (JsonNode.FromNumber(9223372036854775808.0), WireReason.Range),
            (JsonNode.FromNumber(-9223372036854777856.0), WireReason.Range),
            (JsonNode.FromNumber(double.MaxValue), WireReason.Range),
            (JsonNode.FromArray([JsonNode.FromNumber(1e21)]), WireReason.Range),
        ];
        foreach (var (tree, reason) in cases)
        {
            var writer = new MessagePackWriter(new ArrayBufferWriter<byte>());
            var got = writer.WriteJsonValue(tree);
            Expect.That(
                got == reason,
                $"{tree.Kind} gave {got.ToCode()}, expected {reason.ToCode()}"
            );
        }
    }

    [Test]
    public void TheWholeNumbersThatNoWriterWritesAreRefusedByBothReadersToo()
    {
        // OT-WIRE-001: whatever a reader accepts, the writer writes back; the writers refuse every whole number of 2^63 or more.
        var msgpack = new MessagePackReader(Convert.FromHexString("cb44b52d02c7e14af6"));
        Expect.That(msgpack.ReadJsonValue(out _) == WireReason.Range, "1e22 on MessagePack");
        var json = new JsonReader("1e+22"u8);
        Expect.That(json.ReadJsonValue(out _) == WireReason.Range, "1e+22 on JSON");
        var fraction = new MessagePackReader(Convert.FromHexString("cb3fe0000000000000"));
        Expect.That(
            fraction.ReadJsonValue(out var half) == WireReason.None && half!.AsNumber == 0.5,
            "a number that is not whole is read"
        );
    }

    [Test]
    public void BothWiresCarryTheSameValueOfEveryFixtureObject()
    {
        // The k-th key of the JSON object and the k-th item of the MessagePack array are the same member (D19), so a
        // value written on one wire and read back on the other layout of the same catalog is the same value.
        foreach (
            var slot in new[] { "Flat5", "Ordered", "Leaf", "Holder", "Wide15", "Page<Flat5>" }
        )
        {
            var codec = KindCodecs.For(slot, slot)!;
            var value = codec.RandomValue(new Prng(0x5c1));
            Expect.That(codec.WriteJson(value, out var text) == WireReason.None, $"{slot}: json");
            Expect.That(
                codec.WriteMsgPack(value, out var bytes) == WireReason.None,
                $"{slot}: msgpack"
            );
            var fromText = codec.ReadJson(text, out var readJson);
            var fromBytes = codec.ReadMsgPack(bytes, out var readMsgPack);
            Expect.That(
                fromText == WireReason.None
                    && fromBytes == WireReason.None
                    && codec.Same(readJson!, readMsgPack!),
                $"{slot}: the two wires do not carry the same value"
            );
        }
    }

    /// <summary>The hex of <paramref name="count"/> arrays of one item each (<c>91</c>), the innermost one still to be given its item.</summary>
    private static string Levels(int count) => string.Concat(Enumerable.Repeat("91", count));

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
