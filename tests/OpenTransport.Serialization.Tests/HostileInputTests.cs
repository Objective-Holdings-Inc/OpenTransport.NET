// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers.Binary;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// A body that claims a count it does not hold must not make a reader allocate for the claim (OT-WIRE-601 bounds a claim
/// by the bytes left in the whole body, so each nested container can claim the rest of the body again).
/// </summary>
internal sealed class HostileInputTests
{
    private const int BODY = 256 * 1024;

    /// <summary>Levels of <c>91 dd u32</c>: an array of one item whose item is an array of the whole remaining body.</summary>
    private static byte[] ClaimingBody(int levels, string prefix)
    {
        var bytes = new byte[BODY];
        Array.Fill(bytes, (byte)0xc1);
        var at = 0;
        for (var level = 0; level < levels; level++)
        {
            foreach (var b in Convert.FromHexString(prefix))
            {
                bytes[at++] = b;
            }

            bytes[at++] = 0xdd;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), (uint)(BODY - at - 4));
            at += 4;
        }

        return bytes;
    }

    [Test]
    public void ANestedClaimedListCountOfAGeneratedCodecAllocatesNothingForTheClaim()
    {
        var body = ClaimingBody(32, "91");
        var allocated = Allocated(() => TreeCodec.MessagePack.Read(body, out _));
        Expect.That(
            allocated < 16L * BODY,
            $"{allocated} bytes allocated for a {BODY} byte body (a claim is not storage)"
        );
    }

    [Test]
    public void ANestedClaimedMapCountOfAGeneratedCodecAllocatesNothingForTheClaim()
    {
        // an object holding a map: 91 de <u16>... use map32 (df) claims, key and value follow
        var bytes = new byte[BODY];
        Array.Fill(bytes, (byte)0xc1);
        var at = 0;
        for (var level = 0; level < 32; level++)
        {
            bytes[at++] = 0x91;
            bytes[at++] = 0xdf;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), (uint)((BODY - at - 4) / 2));
            at += 4;
            bytes[at++] = 0xa1; // the key "k"
            bytes[at++] = (byte)'k';
        }

        var allocated = Allocated(() => BushCodec.MessagePack.Read(bytes, out _));
        Expect.That(allocated < 16L * BODY, $"{allocated} bytes allocated for a {BODY} byte body");
    }

    [Test]
    public void ANestedClaimedCountOfAJsonTreeAllocatesNothingForTheClaim()
    {
        var body = ClaimingBody(63, string.Empty);
        var allocated = Allocated(() =>
        {
            var reader = new MessagePackReader(body);
            return reader.ReadJsonValue(out _);
        });
        Expect.That(allocated < 16L * BODY, $"{allocated} bytes allocated for a {BODY} byte body");
    }

    [Test]
    public void ANestedClaimedMapCountOfAJsonTreeAllocatesNothingForTheClaim()
    {
        var bytes = new byte[BODY];
        Array.Fill(bytes, (byte)0xc1);
        var at = 0;
        for (var level = 0; level < 31; level++)
        {
            bytes[at++] = 0xdf;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), (uint)((BODY - at - 4) / 2));
            at += 4;
            bytes[at++] = 0xa1;
            bytes[at++] = (byte)'k';
        }

        var allocated = Allocated(() =>
        {
            var reader = new MessagePackReader(bytes);
            return reader.ReadJsonValue(out _);
        });
        Expect.That(allocated < 16L * BODY, $"{allocated} bytes allocated for a {BODY} byte body");
    }

    [Test]
    public void ALegitimateLargeListStillReadsAndKeepsEveryItem()
    {
        var count = 5000;
        var json = new System.Text.StringBuilder("{\"children\":[");
        for (var i = 0; i < count; i++)
        {
            json.Append(i == 0 ? "" : ",").Append("{\"children\":[]}");
        }

        json.Append("]}");
        Expect.That(
            TreeCodec.Json.Read(System.Text.Encoding.UTF8.GetBytes(json.ToString()), out var tree)
                == WireReason.None
                && tree!.Children.Count == count,
            "json"
        );
        var packed = new System.Buffers.ArrayBufferWriter<byte>();
        Expect.That(TreeCodec.MessagePack.Write(tree!, packed) == WireReason.None, "write");
        Expect.That(
            TreeCodec.MessagePack.Read(packed.WrittenSpan, out var again) == WireReason.None
                && again!.Children.Count == count,
            "messagepack"
        );
        var items = new byte[3 + count];
        items[0] = 0xdc;
        BinaryPrimitives.WriteUInt16BigEndian(items.AsSpan(1), (ushort)count);
        Array.Fill(items, (byte)0x01, 3, count);
        var reader = new MessagePackReader(items);
        var reason = reader.ReadJsonValue(out var node);
        Expect.That(
            reason == WireReason.None && node!.Items.Length == count,
            "a json array of 5000 integers: " + reason.ToCode()
        );
    }

    /// <summary>The copy of a multi-segment body that the codec rents from the shared pool does not stay in the pool (B7).</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void TheRentedCopyOfAMultiSegmentBodyIsClearedBeforeItGoesBackToThePool(bool valid)
    {
        var text = new string('A', 3000);
        var json = System.Text.Encoding.UTF8.GetBytes(
            valid
                ? "{\"first\":\"" + text + "\",\"second\":\"x\"}"
                : "{\"first\":\"" + text + "\",\"zzz\":1}"
        );
        var first = new Chunk(json.AsMemory(0, 1000));
        var last = first.Append(json.AsMemory(1000));
        var sequence = new System.Buffers.ReadOnlySequence<byte>(
            first,
            0,
            last,
            last.Memory.Length
        );
        var reason = Pair2Codec.Json.Read(sequence, out _);
        Expect.That((reason == WireReason.None) == valid, "the read: " + reason.ToCode());

        // the thread-local cache of the shared pool gives back what this thread returned last
        var probe = System.Buffers.ArrayPool<byte>.Shared.Rent(json.Length);
        try
        {
            Expect.That(
                !probe.AsSpan().Contains((byte)'A'),
                "the body of the request is still in the pooled array"
            );
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(probe, clearArray: true);
        }
    }

    /// <summary>The buffer that decodes an escaped JSON string longer than 256 bytes is cleared before it goes back to the pool.</summary>
    [Test]
    public void TheDecodeBufferOfAnEscapedStringIsClearedBeforeItGoesBackToThePool()
    {
        var text = new string('Q', 600);
        var json = System.Text.Encoding.UTF8.GetBytes("\"" + text + "\\n\"");
        var reader = new JsonReader(json);
        Expect.That(reader.ReadString(out var value) == WireReason.None, "read");
        Expect.That(value.ToString() == text + "\n", "the text");

        var probe = System.Buffers.ArrayPool<byte>.Shared.Rent(value.Utf8Length);
        try
        {
            Expect.That(
                !probe.AsSpan().Contains((byte)'Q'),
                "the decoded string is still in the pooled array"
            );
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(probe, clearArray: true);
        }
    }

    /// <summary>
    /// A multi-segment body above the 16 MiB ceiling (OT-WIRE-602) is refused before the codec rents a buffer for it;
    /// a body of exactly the ceiling is read like any other, so the limit is inclusive.
    /// </summary>
    [Test]
    [Arguments(17, true)]
    [Arguments(16, false)]
    public void ASequenceAboveTheBodyCeilingIsRefusedBeforeAnythingIsRented(
        int mebibytes,
        bool refused
    )
    {
        // Every segment is the same array, so the input costs one mebibyte however long the sequence is.
        var segment = new byte[1024 * 1024];
        Array.Fill(segment, (byte)' ');
        var first = new Chunk(segment);
        var last = first;
        for (var i = 1; i < mebibytes; i++)
        {
            last = last.Append(segment);
        }

        var sequence = new System.Buffers.ReadOnlySequence<byte>(first, 0, last, segment.Length);
        Expect.That(sequence.Length == mebibytes * 1024L * 1024, "the sequence length");
        _ = Pair2Codec.Json.Read(sequence, out _);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var reason = Pair2Codec.Json.Read(sequence, out _);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (refused)
        {
            Expect.That(reason == WireReason.Range, "the read: " + reason.ToCode());
            Expect.That(allocated < segment.Length, $"{allocated} bytes were allocated");
        }
        else
        {
            // Blanks are no document: the codec read the body, and refused it for what it holds, not for its length.
            Expect.That(reason != WireReason.None, "the read took a body of blanks");
            Expect.That(reason != WireReason.Range, "the read: " + reason.ToCode());
        }
    }

    private sealed class Chunk : System.Buffers.ReadOnlySequenceSegment<byte>
    {
        internal Chunk(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Chunk Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Chunk(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private static long Allocated(Func<WireReason> read)
    {
        _ = read();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var reason = read();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Expect.That(reason != WireReason.None, "the hostile body was accepted");
        return allocated;
    }
}
