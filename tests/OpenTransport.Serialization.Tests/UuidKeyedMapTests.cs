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

/// <summary>OT-WIRE-513: a map whose keys are uuids. MessagePack keys are <c>fixext 16</c> code <c>0x11</c>, JSON keys the canonical lowercase text, and the entries ascend by the 16 bytes (which is the order of the texts).</summary>
internal sealed class UuidKeyedMapTests
{
    private static readonly Guid Nil = Guid.Empty;
    private static readonly Guid One = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid V4 = Guid.Parse("123e4567-e89b-42d3-a456-426614174000");
    private static readonly Guid MaxSigned = Guid.Parse("7fffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly Guid MinNegative = Guid.Parse("80000000-0000-0000-0000-000000000000");

    private static string Key(Guid uuid) => "d811" + uuid.ToString("N");

    private static WireReason ReadMsgPack(string hex)
    {
        var reader = new MessagePackReader(Convert.FromHexString(hex));
        var reason = reader.ReadMapHeader(out var count);
        var previous = Guid.Empty;
        for (var i = 0; reason == WireReason.None && i < count; i++)
        {
            reason = reader.ReadMapUuidKey(i, previous, out var key);
            previous = key;
            if (reason == WireReason.None)
            {
                reason = reader.ReadInt32(out _);
            }
        }

        if (reason == WireReason.None)
        {
            reader.EndContainer();
            reason = reader.Finish();
        }

        return reason;
    }

    private static WireReason ReadJson(string text)
    {
        var reader = new JsonReader(Encoding.UTF8.GetBytes(text));
        var reason = reader.ReadObjectStart(out var hasEntries);
        var previous = Guid.Empty;
        for (var i = 0; reason == WireReason.None && hasEntries; i++)
        {
            reason = reader.ReadMapUuidKey(i, previous, out var key);
            previous = key;
            if (reason == WireReason.None)
            {
                reason = reader.ReadNumber(out _);
            }

            if (reason == WireReason.None)
            {
                reason = reader.ReadObjectNext(out hasEntries);
            }
        }

        return reason == WireReason.None ? reader.Finish() : reason;
    }

    [Test]
    public void AByteAbove0x7fSortsAfterAByteBelowIt()
    {
        Expect.That(WireUuid.Compare(MinNegative, MaxSigned) > 0, "0x80 sorts after 0x7f");
        Expect.That(WireUuid.Compare(MaxSigned, MinNegative) < 0, "0x7f sorts before 0x80");
        Expect.That(WireUuid.Compare(Nil, One) < 0 && WireUuid.Compare(One, One) == 0, "nil, one");
    }

    [Test]
    public void TheOrderOfTheBytesIsTheOrderOfTheCanonicalTexts()
    {
        var prng = new Prng(0x5a17);
        var bytesSeen = new byte[] { 0x00, 0x7f, 0x80, 0xff };
        Guid Random()
        {
            Span<byte> bytes = stackalloc byte[16];
            for (var i = 0; i < 16; i++)
            {
                bytes[i] = prng.Next(3) == 0 ? (byte)prng.Next(256) : bytesSeen[prng.Next(4)];
            }

            return new Guid(bytes, bigEndian: true);
        }

        for (var i = 0; i < 50_000; i++)
        {
            var a = Random();
            var b = Random();
            var byBytes = Math.Sign(WireUuid.Compare(a, b));
            var byText = Math.Sign(string.CompareOrdinal(a.ToString("D"), b.ToString("D")));
            Expect.That(byBytes == byText, $"{a} and {b}: {byBytes} by bytes, {byText} by text");
        }
    }

    [Test]
    public void TheWritersRefuseARepeatAndAnUnsortedKeyAndWriteNothingForIt()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        Expect.That(writer.WriteMapHeader(3) == WireReason.None, "header");
        Expect.That(writer.WriteMapUuidKey(0, default, Nil) == WireReason.None, "first");
        writer.WriteInt32(1);
        Expect.That(writer.WriteMapUuidKey(1, Nil, V4) == WireReason.None, "second");
        writer.WriteInt32(2);
        var before = buffer.WrittenCount;
        Expect.That(
            writer.WriteMapUuidKey(2, V4, V4) == WireReason.DuplicateKey,
            "a key equal to the one before it"
        );
        Expect.That(writer.WriteMapUuidKey(2, V4, One) == WireReason.UnsortedKey, "a lower key");
        Expect.That(buffer.WrittenCount == before, "nothing is written for a refusal");
        Expect.That(
            writer.WriteMapUuidKey(2, V4, MinNegative) == WireReason.None,
            "a byte above 0x7f sorts after one below it"
        );
        Expect.That(
            writer.WriteMapUuidKey(3, MinNegative, MaxSigned) == WireReason.UnsortedKey,
            "and not before"
        );

        var json = new ArrayBufferWriter<byte>();
        var jsonWriter = new JsonWriter(json);
        Expect.That(jsonWriter.WriteObjectStart() == WireReason.None, "json start");
        Expect.That(jsonWriter.WriteMapUuidKey(0, default, V4) == WireReason.None, "json first");
        _ = jsonWriter.WriteNumber("1"u8);
        var jsonBefore = json.WrittenCount;
        Expect.That(
            jsonWriter.WriteMapUuidKey(1, V4, V4) == WireReason.DuplicateKey,
            "json repeat"
        );
        Expect.That(jsonWriter.WriteMapUuidKey(1, V4, Nil) == WireReason.UnsortedKey, "json lower");
        Expect.That(json.WrittenCount == jsonBefore, "json writes nothing for a refusal");
        Expect.That(jsonWriter.WriteMapUuidKey(1, V4, MinNegative) == WireReason.None, "json next");
        _ = jsonWriter.WriteNumber("2"u8);
        jsonWriter.WriteObjectEnd();
        Expect.That(
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"123e4567-e89b-42d3-a456-426614174000\":1,\"80000000-0000-0000-0000-000000000000\":2}",
            "the JSON text"
        );
    }

    [Test]
    public void AMapOfRandomUuidKeysRoundTripsOnBothWires()
    {
        var prng = new Prng(0x5a18);
        var codec = KindCodecs.For("map<uuid,int32>", "map<uuid,int32>")!;
        for (var round = 0; round < 500; round++)
        {
            var original = codec.RandomValue(prng);
            Expect.That(
                codec.WriteMsgPack(original, out var packed) == WireReason.None
                    && codec.ReadMsgPack(packed, out var fromPacked) == WireReason.None
                    && codec.Same(original, fromPacked!),
                "MessagePack round trip"
            );
            Expect.That(
                codec.WriteJson(original, out var text) == WireReason.None
                    && codec.ReadJson(text, out var fromText) == WireReason.None
                    && codec.Same(original, fromText!),
                "JSON round trip"
            );
        }
    }

    [Test]
    public void AMessagePackKeyIsJudgedAsAUuidIsThenByItsOrder()
    {
        var zeros = new string('0', 32);
        var cases = new (string Hex, WireReason Reason)[]
        {
            ("81" + Key(V4) + "01", WireReason.None),
            ("82" + Key(Nil) + "01" + Key(V4) + "02", WireReason.None),
            ("83" + Key(Nil) + "01" + Key(V4) + "02" + Key(MinNegative) + "03", WireReason.None),
            ("82" + Key(V4) + "01" + Key(V4) + "02", WireReason.DuplicateKey),
            ("82" + Key(V4) + "01" + Key(Nil) + "02", WireReason.UnsortedKey),
            ("83" + Key(Nil) + "01" + Key(V4) + "02" + Key(Nil) + "03", WireReason.UnsortedKey),
            ("82" + Key(MinNegative) + "01" + Key(MaxSigned) + "02", WireReason.UnsortedKey),
            (
                "81d924" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(V4.ToString())) + "01",
                WireReason.WrongType
            ),
            ("810101", WireReason.WrongType),
            ("81c410" + zeros + "01", WireReason.WrongType),
            ("81c001", WireReason.NullNotAllowed),
            ("81c101", WireReason.Syntax),
            ("81d812" + zeros + "01", WireReason.ExtMismatch),
            ("81d810" + zeros + "01", WireReason.ExtMismatch),
            ("81d6ff0000000001", WireReason.ExtMismatch),
            ("81c71011" + zeros + "01", WireReason.ExtMismatch),
            ("81d711" + new string('0', 16) + "01", WireReason.Length),
            ("81d811" + zeros[2..], WireReason.UnderRead),
            ("de0001" + Key(V4) + "01", WireReason.NonShortest),
        };
        foreach (var (hex, reason) in cases)
        {
            Expect.That(
                ReadMsgPack(hex) == reason,
                $"{hex}: expected {reason}, got {ReadMsgPack(hex)}"
            );
        }
    }

    [Test]
    public void AJsonKeyIsJudgedAsAUuidIsThenByItsOrder()
    {
        static string Quoted(Guid uuid) => $"\"{uuid}\"";
        var plain = new (string Text, WireReason Reason)[]
        {
            ("{" + Quoted(V4) + ":1}", WireReason.None),
            ("{" + Quoted(Nil) + ":1," + Quoted(V4) + ":2}", WireReason.None),
            (
                "{" + Quoted(Nil) + ":1," + Quoted(V4) + ":2," + Quoted(MinNegative) + ":3}",
                WireReason.None
            ),
            ("{" + Quoted(V4) + ":1," + Quoted(V4) + ":2}", WireReason.DuplicateKey),
            ("{" + Quoted(V4) + ":1," + Quoted(Nil) + ":2}", WireReason.UnsortedKey),
            (
                "{" + Quoted(Nil) + ":1," + Quoted(V4) + ":2," + Quoted(Nil) + ":3}",
                WireReason.UnsortedKey
            ),
            ("{" + Quoted(MinNegative) + ":1," + Quoted(MaxSigned) + ":2}", WireReason.UnsortedKey),
            ("{1:2}", WireReason.Syntax),
            ("{null:1}", WireReason.Syntax),
            ("{" + Quoted(V4) + "}", WireReason.Syntax),
            ("{" + Quoted(V4), WireReason.UnderRead),
            ("[]", WireReason.WrongType),
            // The key is judged by itself before its order.
            (
                "{" + Quoted(MinNegative) + ":1,\"00000000-0000-0000-0000-00000000000A\":2}",
                WireReason.NonCanonicalText
            ),
            // A fault belongs to the key it is in (OT-WIRE-007, OT-WIRE-512): the key is judged by itself and then against the key
            // before it, and only then is the colon read, so a key that is out of order, repeated or not canonical is judged
            // before the missing colon that follows it, which would be `syntax`.
            ("{" + Quoted(V4) + ":1," + Quoted(Nil) + "}", WireReason.UnsortedKey),
            ("{" + Quoted(V4) + ":1," + Quoted(V4) + "}", WireReason.DuplicateKey),
            ("{\"00000000-0000-0000-0000-00000000000A\"}", WireReason.NonCanonicalText),
        };
        foreach (var (text, reason) in plain)
        {
            Expect.That(
                ReadJson(text) == reason,
                $"{text}: expected {reason}, got {ReadJson(text)}"
            );
        }

        foreach (
            var spelling in new[]
            {
                V4.ToString().ToUpperInvariant(),
                "{" + V4 + "}",
                V4.ToString("N"),
                "urn:uuid:" + V4,
                "123e45-67e89b-42d3-a456-426614174000",
                "123e4567-e89b-42d3-a456-42661417400g",
                "123e4567-e89b-42d3-a456-42661417400",
                "123e4567-e89b-42d3-a456-4266141740000",
                string.Empty,
                "123e4567-e89b-42d3-a456-42661417400\\u0030",
            }
        )
        {
            var text = "{\"" + spelling + "\":1}";
            Expect.That(
                ReadJson(text) == WireReason.NonCanonicalText,
                $"{text}: expected non-canonical-text, got {ReadJson(text)}"
            );
        }
    }
}
