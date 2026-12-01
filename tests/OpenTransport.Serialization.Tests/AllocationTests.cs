using System;
using System.Buffers;
using System.Text;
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

    private static byte[] Bytes(ArrayBufferWriter<byte> buffer, WriteAction write)
    {
        buffer.ResetWrittenCount();
        write(new MessagePackWriter(buffer));
        return buffer.WrittenSpan.ToArray();
    }

    private delegate void WriteAction(MessagePackWriter writer);
}
