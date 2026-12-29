// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// Values made by a fixed-seed generator, built through the generated records, written on both wires and read back:
/// the read equals the original (the item-wise equality of the generated record), and the second write gives the same
/// bytes. The same inputs on every run.
/// </summary>
internal sealed class RandomRoundTripTests
{
    private const int ROUNDS = 400;

    [Test]
    public void RandomHoldersRoundTripOnBothWiresAndCompareByTheirItems()
    {
        var random = new Prng(0x5EED_0007UL);
        for (var round = 0; round < ROUNDS; round++)
        {
            var holder = RandomHolder(random);
            var json = new ArrayBufferWriter<byte>();
            var messagePack = new ArrayBufferWriter<byte>();
            Expect.That(HolderCodec.Json.Write(holder, json) == WireReason.None, "json write");
            Expect.That(
                HolderCodec.MessagePack.Write(holder, messagePack) == WireReason.None,
                "messagepack write"
            );
            Expect.That(
                HolderCodec.Json.Read(json.WrittenSpan, out var fromJson) == WireReason.None,
                "json read"
            );
            Expect.That(
                HolderCodec.MessagePack.Read(messagePack.WrittenSpan, out var fromMessagePack)
                    == WireReason.None,
                "messagepack read"
            );
            Expect.That(
                holder.Equals(fromJson),
                $"round {round}: the JSON read is not equal to the value"
            );
            Expect.That(
                holder.Equals(fromMessagePack),
                $"round {round}: the MessagePack read is not equal to the value"
            );
            Expect.That(
                fromJson!.GetHashCode() == holder.GetHashCode()
                    && fromMessagePack!.GetHashCode() == holder.GetHashCode(),
                "equal values have equal hash codes"
            );
            var again = new ArrayBufferWriter<byte>();
            _ = HolderCodec.Json.Write(fromMessagePack!, again);
            Expect.That(
                again.WrittenSpan.SequenceEqual(json.WrittenSpan),
                "the second write gives the same JSON"
            );
        }
    }

    [Test]
    public void RandomRegistriesWithUuidKeysRoundTripAndCompareWithoutRegardToOrder()
    {
        var random = new Prng(0xABCD_1234UL);
        for (var round = 0; round < ROUNDS; round++)
        {
            var entries = Enumerable
                .Range(0, random.Between(0, 8))
                .Select(_ => (Key: RandomGuid(random), Value: "v" + random.Next(1000)))
                .DistinctBy(e => e.Key)
                .ToList();
            var registry = new Registry
            {
                Size = entries.Count,
                ById = entries.ToDictionary(e => e.Key, e => e.Value),
            };
            var reversed = new Registry
            {
                Size = entries.Count,
                ById = entries.AsEnumerable().Reverse().ToDictionary(e => e.Key, e => e.Value),
            };
            Expect.That(
                registry.Equals(reversed) && registry.GetHashCode() == reversed.GetHashCode(),
                "a map is equal without regard to the order of its entries"
            );
            var bytes = new ArrayBufferWriter<byte>();
            Expect.That(
                RegistryCodec.MessagePack.Write(registry, bytes) == WireReason.None,
                "write"
            );
            Expect.That(
                RegistryCodec.MessagePack.Read(bytes.WrittenSpan, out var read) == WireReason.None,
                "read"
            );
            Expect.That(registry.Equals(read), $"round {round}: the read registry differs");
        }
    }

    private static Holder RandomHolder(Prng random) =>
        new()
        {
            Flat = RandomFlat(random),
            Leaf = random.Next(3) == 0 ? null : RandomLeaf(random),
            Rows = [.. Enumerable.Range(0, random.Between(0, 6)).Select(_ => RandomFlat(random))],
        };

    private static Flat5 RandomFlat(Prng random) =>
        new()
        {
            Alpha = (int)random.NextUInt64(),
            Beta = random.Next(2) == 0 ? null : "b" + random.Next(100),
            Delta = (Half)(random.Next(2000) - 1000),
            Epsilon = random.Next(2) == 0 ? null : random.Next(1000),
            Gamma = "g" + random.Next(100),
        };

    private static Leaf RandomLeaf(Prng random) =>
        new()
        {
            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(random.Next(1_000_000_000)),
            Id = RandomGuid(random),
            Kind = "k" + random.Next(10),
            Note = random.Next(2) == 0 ? null : "n",
            Title = "t" + random.Next(10),
            Zoom = random.Next(2) == 0 ? null : random.Next(10),
        };

    private static Guid RandomGuid(Prng random)
    {
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), random.NextUInt64());
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), random.NextUInt64());
        return new Guid(bytes, bigEndian: true);
    }
}
