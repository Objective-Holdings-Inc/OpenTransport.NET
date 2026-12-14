// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Text;
using OpenTransport.Serialization.Tests.HandWritten;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The numeric paths allocate nothing: a loop of thousands of operations changes the thread's allocation count by zero.</summary>
internal sealed class AllocationTests
{
    private const int ITERATIONS = 5000;

    [Test]
    public void MessagePackNumbersAllocateNothing()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        _ = OtDecimal.TryCreateDecimal128(false, 123456789, -2, out var money);
        _ = OtDecimal.TryCreateDecimal64(false, 9999999999999999, -2, out var money64);
        _ = OtDecimal.TryCreateDecimal32(true, 1234567, 3, out var money32);
        var binary128 = new Binary128(UInt128.One << 112 | 5);
        var input = new byte[64];
        var inputs = new (byte[] Bytes, int Kind)[]
        {
            (Bytes(buffer, w => w.WriteInt32(-70000)), 0),
            (Bytes(buffer, w => w.WriteUInt64(ulong.MaxValue)), 1),
            (Bytes(buffer, w => w.WriteInt128(-5)), 2),
            (Bytes(buffer, w => w.WriteBinary64(0.1)), 3),
            (Bytes(buffer, w => w.WriteBinary32(0.1f)), 4),
            (Bytes(buffer, w => w.WriteBinary16(Half.One)), 5),
            (Bytes(buffer, w => w.WriteBinary128(binary128)), 6),
            (Bytes(buffer, w => w.WriteDecimal128(money)), 7),
            (Bytes(buffer, w => w.WriteDecimal64(money64)), 8),
            (Bytes(buffer, w => w.WriteDecimal32(money32)), 9),
        };
        _ = input;

        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ITERATIONS; i++)
            {
                buffer.ResetWrittenCount();
                var writer = new MessagePackWriter(buffer);
                writer.WriteInt32(-70000);
                writer.WriteUInt64(ulong.MaxValue);
                writer.WriteInt128(-5);
                _ = writer.WriteBinary64(0.1);
                _ = writer.WriteBinary32(0.1f);
                _ = writer.WriteBinary16(Half.One);
                _ = writer.WriteBinary128(binary128);
                _ = writer.WriteDecimal128(money);
                _ = writer.WriteDecimal64(money64);
                _ = writer.WriteDecimal32(money32);
                foreach (var (bytes, kind) in inputs)
                {
                    var reader = new MessagePackReader(bytes);
                    _ = kind switch
                    {
                        0 => reader.ReadInt32(out _),
                        1 => reader.ReadUInt64(out _),
                        2 => reader.ReadInt128(out _),
                        3 => reader.ReadBinary64(out _),
                        4 => reader.ReadBinary32(out _),
                        5 => reader.ReadBinary16(out _),
                        6 => reader.ReadBinary128(out _),
                        7 => reader.ReadDecimal128(out _),
                        8 => reader.ReadDecimal64(out _),
                        _ => reader.ReadDecimal32(out _),
                    };
                }
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
            {
                Expect.That(
                    allocated == 0,
                    $"{allocated} bytes allocated by {ITERATIONS} rounds of MessagePack numbers"
                );
            }
        }
    }

    [Test]
    public void JsonNumbersAllocateNothing()
    {
        Span<byte> destination = stackalloc byte[JsonNumbers.MaxLength];
        _ = OtDecimal.TryCreateDecimal128(true, 12345678901234567, -3, out var money);
        _ = OtDecimal.TryCreateDecimal64(false, 9999999999999999, 360, out var money64);
        _ = OtDecimal.TryCreateDecimal32(false, 1500000, 90, out var money32);
        var binary128 = new Binary128((UInt128)0x3ffb << 112 | 0x999999999999);
        var texts = new[]
        {
            "-70000"u8.ToArray(),
            "18446744073709551615"u8.ToArray(),
            "0.1"u8.ToArray(),
            "1.5e+300"u8.ToArray(),
            "-12345678901234.567"u8.ToArray(),
            "1.500000E+96"u8.ToArray(),
        };

        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ITERATIONS; i++)
            {
                _ = JsonNumbers.FormatInt32(-70000, destination);
                _ = JsonNumbers.FormatUInt64(ulong.MaxValue, destination);
                _ = JsonNumbers.FormatInt128(Int128.MinValue, destination);
                _ = JsonNumbers.FormatBinary64(0.1, destination, out _);
                _ = JsonNumbers.FormatBinary32(1e-7f, destination, out _);
                _ = JsonNumbers.FormatBinary16(Half.MaxValue, destination, out _);
                _ = JsonNumbers.FormatBinary128(binary128, destination, out _);
                _ = JsonNumbers.FormatDecimal128(money, destination, out _);
                _ = JsonNumbers.FormatDecimal64(money64, destination, out _);
                _ = JsonNumbers.FormatDecimal32(money32, destination, out _);
                _ = JsonNumbers.ParseInt32(texts[0], out _);
                _ = JsonNumbers.ParseUInt64(texts[1], out _);
                _ = JsonNumbers.ParseBinary64(texts[2], out _);
                _ = JsonNumbers.ParseBinary32(texts[2], out _);
                _ = JsonNumbers.ParseBinary16(texts[2], out _);
                _ = JsonNumbers.ParseBinary128(texts[2], out _);
                _ = JsonNumbers.ParseBinary64(texts[3], out _);
                _ = JsonNumbers.ParseDecimal128(texts[4], out _);
                _ = JsonNumbers.ParseDecimal64(texts[4], out _);
                _ = JsonNumbers.ParseDecimal32(texts[5], out _);
                _ = JsonNumbers.ParseInt64(texts[0], out _);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
            {
                Expect.That(
                    allocated == 0,
                    $"{allocated} bytes allocated by {ITERATIONS} rounds of JSON numbers"
                );
            }
        }
    }

    /// <summary>
    /// Objects and unions cost nothing to write, and nothing to read beyond the value they return: a fifteen-member
    /// object of <c>int8</c> is read into an existing instance, a union case and a nullable member without a string,
    /// and a list of such objects, with no allocation; writing a five-member object with strings and a union also
    /// allocates nothing. The shapes are built once, as generated code builds them.
    /// </summary>
    [Test]
    public void ObjectsAndUnionsAllocateNothingToWriteAndNothingToReadIntoAnInstance()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        var wide = new Wide15();
        for (var i = 0; i < 15; i++)
        {
            wide.Values[i] = (sbyte)(i * 7 - 50);
        }

        var into = new Wide15();
        var flat = new Flat5(7, "x", Half.One, 5, "g");
        var circle = new Circle("c", 5);
        var square = new Square(3);
        var wideText = Encoding.UTF8.GetBytes(WriteWide(wide));
        var squareText = "{\"$type\":\"square\",\"side\":3}"u8.ToArray();
        var shape = new ObjectShape("side");

        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ITERATIONS; i++)
            {
                buffer.ResetWrittenCount();
                var writer = new JsonWriter(buffer);
                _ = Wide15Codec.Write(ref writer, wide);
                _ = Flat5Codec.Write(ref writer, flat);
                _ = FigureCodec.Write(ref writer, circle);
                _ = FigureCodec.Write(ref writer, square);

                var reader = new JsonReader(wideText);
                if (Wide15Codec.Read(ref reader, into) != WireReason.None)
                {
                    throw new InvalidOperationException("the object is refused");
                }

                var union = new JsonReader(squareText);
                if (
                    union.ReadUnionBegin(FigureCodec.Cases, out _) != WireReason.None
                    || union.ReadMemberName(shape, 0) != WireReason.None
                    || union.ReadNumber(out _) != WireReason.None
                    || union.ReadObjectEnd(shape) != WireReason.None
                )
                {
                    throw new InvalidOperationException("the union is refused");
                }

                var refused = new JsonReader("{\"side\":3,\"zeta\":1}"u8);
                _ = refused.ReadObjectBegin();
                _ = refused.ReadMemberName(shape, 0);
                _ = refused.ReadNumber(out _);
                if (refused.ReadObjectEnd(shape) != WireReason.UnknownMember)
                {
                    throw new InvalidOperationException("the extra member is not refused");
                }
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
            {
                Expect.That(
                    allocated == 0,
                    $"{allocated} bytes allocated by {ITERATIONS} rounds of objects and unions"
                );
            }
        }
    }

    /// <summary>
    /// The MessagePack side of the same paths: writing an object, a union or a <c>json</c> tree allocates nothing,
    /// and reading into an existing instance or a union header allocates nothing either.
    /// </summary>
    [Test]
    public void ObjectsAndUnionsAllocateNothingOnMessagePackToo()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        var wide = new Wide15();
        for (var i = 0; i < 15; i++)
        {
            wide.Values[i] = (sbyte)((i * 7) - 50);
        }

        var into = new Wide15();
        var flat = new Flat5(7, "x", Half.One, 5, "g");
        var circle = new Circle("c", 5);
        var square = new Square(3);
        var tree = JsonNode.FromArray([
            JsonNode.FromInteger(1),
            JsonNode.FromNumber(0.5),
            JsonNode.FromString("a"),
            JsonNode.Null,
        ]);
        var wideBytes = MessagePackBytes(w => _ = Wide15Codec.Write(ref w, wide));
        var squareBytes = Convert.FromHexString("920103");
        var refusedBytes = Convert.FromHexString("9401030101");

        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ITERATIONS; i++)
            {
                buffer.ResetWrittenCount();
                var writer = new MessagePackWriter(buffer);
                _ = Wide15Codec.Write(ref writer, wide);
                _ = Flat5Codec.Write(ref writer, flat);
                _ = FigureCodec.Write(ref writer, circle);
                _ = FigureCodec.Write(ref writer, square);
                _ = writer.WriteJsonValue(tree);

                var reader = new MessagePackReader(wideBytes);
                if (Wide15Codec.Read(ref reader, into) != WireReason.None)
                {
                    throw new InvalidOperationException("the object is refused");
                }

                var union = new MessagePackReader(squareBytes);
                if (
                    union.ReadUnionBegin(FigureCodec.Cases, FigureCodec.CaseShapes, out _)
                        != WireReason.None
                    || union.ReadInt32(out _) != WireReason.None
                )
                {
                    throw new InvalidOperationException("the union is refused");
                }

                var refused = new MessagePackReader(refusedBytes);
                if (
                    refused.ReadUnionBegin(FigureCodec.Cases, FigureCodec.CaseShapes, out _)
                    != WireReason.UnknownMember
                )
                {
                    throw new InvalidOperationException("the extra member is not refused");
                }
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
            {
                Expect.That(
                    allocated == 0,
                    $"{allocated} bytes allocated by {ITERATIONS} rounds of objects and unions"
                );
            }
        }
    }

    private static string WriteWide(Wide15 value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new JsonWriter(buffer);
        _ = Wide15Codec.Write(ref writer, value);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Strings, uuids, dates, times, lists and maps cost nothing to read or write on either wire. The one allocation
    /// of a string read is the <c>string</c> that <see cref="WireString.ToString"/> makes, and of a JSON bytes read
    /// the array it returns; neither is on this path.
    /// </summary>
    [Test]
    public void NonNumericKindsAllocateNothing()
    {
        var packed = new ArrayBufferWriter<byte>(4096);
        var json = new ArrayBufferWriter<byte>(4096);
        var text =
            "h"
            + char.ConvertFromUtf32(0xe9)
            + "llo \"w\\orld\"\n"
            + char.ConvertFromUtf32(0x1f600);
        var uuid = Guid.Parse("123e4567-e89b-42d3-a456-426614174000");
        var date = new DateOnly(2026, 11, 15);
        var time = new TimeOnly(12, 34, 56, 789);
        var instant = new DateTimeOffset(2026, 11, 15, 9, 30, 0, TimeSpan.FromHours(-5));
        var raw = new byte[200];
        Span<byte> number = stackalloc byte[JsonNumbers.MaxLength];

        // Inputs to read, made once.
        var stringPacked = MessagePackBytes(w => w.WriteString(text));
        var stringJson = JsonBytes(w => w.WriteString(text));
        var listPacked = MessagePackBytes(w =>
        {
            _ = w.WriteArrayHeader(3);
            w.WriteInt32(1);
            w.WriteInt32(-70000);
            w.WriteInt32(5);
            w.EndContainer();
        });
        var listJson = "[1,-70000,5]"u8.ToArray();
        var mapPacked = MessagePackBytes(w =>
        {
            _ = w.WriteMapHeader(2);
            _ = w.WriteMapKey(0, "", "a");
            w.WriteInt32(1);
            _ = w.WriteMapKey(1, "a", "b");
            w.WriteInt32(2);
            w.EndContainer();
        });
        var mapJson = "{\"a\":1,\"b\":2}"u8.ToArray();
        var uuidPacked = MessagePackBytes(w => w.WriteUuid(uuid));
        var uuidJson = JsonBytes(w => w.WriteUuid(uuid));
        var datePacked = MessagePackBytes(w => w.WriteDate(date));
        var dateJson = JsonBytes(w => w.WriteDate(date));
        var timePacked = MessagePackBytes(w => _ = w.WriteTime(time));
        var timeJson = JsonBytes(w => _ = w.WriteTime(time));
        var instantPacked = MessagePackBytes(w => _ = w.WriteDateTime(instant));
        var instantJson = JsonBytes(w => _ = w.WriteDateTime(instant));
        var bytesPacked = MessagePackBytes(w => w.WriteBytes(raw));
        var nullPacked = new byte[] { 0xc0 };
        var key = "\"k\""u8.ToArray();
        Span<byte> destination = stackalloc byte[64];

        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ITERATIONS; i++)
            {
                // MessagePack writes.
                packed.ResetWrittenCount();
                var writer = new MessagePackWriter(packed);
                _ = writer.WriteString(text);
                writer.WriteBytes(raw);
                writer.WriteBoolean(true);
                writer.WriteNull();
                writer.WriteUuid(uuid);
                writer.WriteDate(date);
                _ = writer.WriteTime(time);
                _ = writer.WriteDateTime(instant);
                _ = writer.WriteArrayHeader(3);
                writer.WriteInt32(1);
                writer.WriteInt32(-70000);
                writer.WriteInt32(5);
                writer.EndContainer();
                _ = writer.WriteMapHeader(2);
                _ = writer.WriteMapKey(0, "", "a");
                writer.WriteInt32(1);
                _ = writer.WriteMapKey(1, "a", "b");
                writer.WriteInt32(2);
                writer.EndContainer();

                // JSON writes.
                json.ResetWrittenCount();
                var jsonWriter = new JsonWriter(json);
                _ = jsonWriter.WriteString(text);
                jsonWriter.WriteBytes(raw);
                jsonWriter.WriteBoolean(true);
                jsonWriter.WriteNull();
                jsonWriter.WriteUuid(uuid);
                jsonWriter.WriteDate(date);
                _ = jsonWriter.WriteTime(time);
                _ = jsonWriter.WriteDateTime(instant);
                _ = jsonWriter.WriteArrayStart();
                for (var n = 0; n < 3; n++)
                {
                    _ = jsonWriter.WriteNumber(
                        number[..JsonNumbers.FormatInt32(n * 100_000 - 1, number)]
                    );
                }

                jsonWriter.WriteArrayEnd();
                _ = jsonWriter.WriteObjectStart();
                _ = jsonWriter.WriteMapKey(0, "", "a");
                _ = jsonWriter.WriteNumber(number[..JsonNumbers.FormatInt32(1, number)]);
                _ = jsonWriter.WriteMapKey(1, "a", "b");
                _ = jsonWriter.WriteNumber(number[..JsonNumbers.FormatInt32(2, number)]);
                jsonWriter.WriteObjectEnd();

                // MessagePack reads.
                var reader = new MessagePackReader(stringPacked);
                _ = reader.ReadString(out var read);
                _ = read.Utf8Length;
                reader = new MessagePackReader(bytesPacked);
                _ = reader.ReadBytes(out _);
                reader = new MessagePackReader(uuidPacked);
                _ = reader.ReadUuid(out _);
                reader = new MessagePackReader(datePacked);
                _ = reader.ReadDate(out _);
                reader = new MessagePackReader(timePacked);
                _ = reader.ReadTime(out _);
                reader = new MessagePackReader(instantPacked);
                _ = reader.ReadDateTime(out _);
                reader = new MessagePackReader(nullPacked);
                _ = reader.ReadNullable(out _);
                reader = new MessagePackReader(listPacked);
                _ = reader.ReadArrayHeader(out var count);
                for (var n = 0; n < count; n++)
                {
                    _ = reader.ReadInt32(out _);
                }

                reader.EndContainer();
                reader = new MessagePackReader(mapPacked);
                _ = reader.ReadMapHeader(out count);
                WireString previous = default;
                WireString mapKey = default;
                for (var n = 0; n < count; n++)
                {
                    _ = reader.ReadMapKey(n, previous, out mapKey);
                    previous = mapKey;
                    _ = reader.ReadInt32(out _);
                }

                reader.EndContainer();

                // JSON reads.
                var jsonReader = new JsonReader(stringJson);
                _ = jsonReader.ReadString(out var jsonRead);
                _ = jsonRead.Utf8Length;
                _ = jsonRead.TryCopyTo(destination, out _);
                _ = jsonRead.Equals(raw);
                jsonReader = new JsonReader(uuidJson);
                _ = jsonReader.ReadUuid(out _);
                jsonReader = new JsonReader(dateJson);
                _ = jsonReader.ReadDate(out _);
                jsonReader = new JsonReader(timeJson);
                _ = jsonReader.ReadTime(out _);
                jsonReader = new JsonReader(instantJson);
                _ = jsonReader.ReadDateTime(out _);
                jsonReader = new JsonReader(listJson);
                _ = jsonReader.ReadArrayStart(out var hasItems);
                while (hasItems)
                {
                    _ = jsonReader.ReadNumber(out var token);
                    _ = JsonNumbers.ParseInt32(token, out _);
                    _ = jsonReader.ReadArrayNext(out hasItems);
                }

                jsonReader = new JsonReader(mapJson);
                _ = jsonReader.ReadObjectStart(out hasItems);
                previous = default;
                for (var n = 0; hasItems; n++)
                {
                    _ = jsonReader.ReadMapKey(n, previous, out mapKey);
                    previous = mapKey;
                    _ = jsonReader.ReadNumber(out var token);
                    _ = JsonNumbers.ParseInt32(token, out _);
                    _ = jsonReader.ReadObjectNext(out hasItems);
                }

                jsonReader = new JsonReader(key);
                _ = jsonReader.ReadString(out _);
                _ = jsonReader.Finish();
                _ = MapKeyOrder.Compare(text, "h");
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
            {
                Expect.That(
                    allocated == 0,
                    $"{allocated} bytes allocated by {ITERATIONS} rounds of strings, uuids, dates, lists and maps"
                );
            }
        }
    }

    private static byte[] MessagePackBytes(WriteAction write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        write(new MessagePackWriter(buffer));
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] JsonBytes(JsonWriteAction write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        write(new JsonWriter(buffer));
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Bytes(ArrayBufferWriter<byte> buffer, WriteAction write)
    {
        buffer.ResetWrittenCount();
        write(new MessagePackWriter(buffer));
        return buffer.WrittenSpan.ToArray();
    }

    private delegate void WriteAction(MessagePackWriter writer);

    private delegate void JsonWriteAction(JsonWriter writer);
}
