// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// What the generated codecs allocate. A write allocates nothing; a read allocates the value it returns and what that
/// value holds (the strings, the object, the read-only wrapper of a list), nothing else. The numbers go to the
/// console and into <c>docs/design/open-points.md</c>.
/// </summary>
internal sealed class GeneratedAllocationTests
{
    private const int ROUNDS = 2000;

    // Assigning to a static field makes the object escape, so the JIT cannot put it on the stack and hide its cost.
    private static object? _sink;

    [Test]
    public void GeneratedWritesAllocateNothingOnBothWires()
    {
        var buffer = new ArrayBufferWriter<byte>(8192);
        var flat = new Flat5
        {
            Alpha = 7,
            Beta = "x",
            Delta = Half.One,
            Epsilon = 5,
            Gamma = "g",
        };
        var wide = new Wide15
        {
            M00 = 1,
            M01 = 2,
            M02 = 3,
            M03 = 4,
            M04 = 5,
            M05 = 6,
            M06 = 7,
            M07 = 8,
            M08 = 9,
            M09 = 10,
            M10 = 11,
            M11 = 12,
            M12 = 13,
            M13 = 14,
            M14 = 15,
        };
        Shape circle = new Circle { Radius = 5, Label = "c" };
        Shape square = new Square { Side = 3 };
        var holder = new Holder
        {
            Flat = flat,
            Leaf = null,
            Rows = [flat, flat],
        };
        var tree = JsonNode.FromArray([
            JsonNode.FromInteger(1),
            JsonNode.FromNumber(0.5),
            JsonNode.FromString("a"),
            JsonNode.Null,
        ]);
        var tooDeepNull = new Flat5
        {
            Alpha = 0,
            Delta = default,
            Gamma = null!,
        };

        var writes = new (
            string Name,
            Func<ArrayBufferWriter<byte>, WireReason> Json,
            Func<ArrayBufferWriter<byte>, WireReason> Packed
        )[]
        {
            (
                "Flat5",
                b => Flat5Codec.Json.Write(flat, b),
                b => Flat5Codec.MessagePack.Write(flat, b)
            ),
            (
                "Wide15",
                b => Wide15Codec.Json.Write(wide, b),
                b => Wide15Codec.MessagePack.Write(wide, b)
            ),
            (
                "circle",
                b => ShapeCodec.Json.Write(circle, b),
                b => ShapeCodec.MessagePack.Write(circle, b)
            ),
            (
                "square",
                b => ShapeCodec.Json.Write(square, b),
                b => ShapeCodec.MessagePack.Write(square, b)
            ),
            (
                "Holder",
                b => HolderCodec.Json.Write(holder, b),
                b => HolderCodec.MessagePack.Write(holder, b)
            ),
            (
                "json tree",
                b => JsonCodec.Json.Write(tree, b),
                b => JsonCodec.MessagePack.Write(tree, b)
            ),
        };
        foreach (var (name, json, packed) in writes)
        {
            foreach (var (wire, write) in new[] { ("json", json), ("messagepack", packed) })
            {
                var allocated = Measure(() =>
                {
                    buffer.ResetWrittenCount();
                    if (write(buffer) != WireReason.None)
                    {
                        throw new InvalidOperationException(name + " was refused");
                    }
                });
                Console.WriteLine(
                    $"generated write {name, -10} {wire, -12} {allocated / ROUNDS} bytes per write"
                );
                Expect.That(
                    allocated == 0,
                    $"{name} on {wire} allocated {allocated} bytes in {ROUNDS} writes"
                );
            }
        }

        // a refusal is a value too: it allocates nothing
        var refused = Measure(() =>
        {
            buffer.ResetWrittenCount();
            _ = Flat5Codec.Json.Write(tooDeepNull, buffer);
            _ = Flat5Codec.MessagePack.Write(tooDeepNull, buffer);
        });
        Expect.That(refused == 0, $"a refused write allocated {refused} bytes");
    }

    [Test]
    public void AGeneratedReadAllocatesWhatItReturnsAndTheHandWrittenShapeAllocatesTheSame()
    {
        var jsonBytes =
            "{\"alpha\":7,\"beta\":\"x\",\"delta\":1,\"epsilon\":5,\"gamma\":\"g\"}"u8.ToArray();
        var packedBytes = Convert.FromHexString("9507a178d5183c0005a167");
        var generatedJson = Measure(() => Flat5Codec.Json.Read(jsonBytes, out _));
        var generatedPacked = Measure(() => Flat5Codec.MessagePack.Read(packedBytes, out _));
        var handJson = Measure(() =>
        {
            var reader = new JsonReader(jsonBytes);
            _ = HandWritten.Flat5Codec.Read(ref reader, out _);
        });
        var handPacked = Measure(() =>
        {
            var reader = new MessagePackReader(packedBytes);
            _ = HandWritten.Flat5Codec.Read(ref reader, out _);
        });
        Console.WriteLine(
            $"Flat5 read, json: generated {generatedJson / ROUNDS} bytes, hand-written {handJson / ROUNDS}"
        );
        Console.WriteLine(
            $"Flat5 read, messagepack: generated {generatedPacked / ROUNDS} bytes, hand-written {handPacked / ROUNDS}"
        );
        Expect.That(
            generatedJson == handJson,
            $"json: {generatedJson / ROUNDS} against {handJson / ROUNDS} bytes"
        );
        Expect.That(
            generatedPacked == handPacked,
            $"messagepack: {generatedPacked / ROUNDS} against {handPacked / ROUNDS} bytes"
        );

        // the object (48), the two strings (24 each)
        Expect.That(
            generatedJson / ROUNDS == 96 && generatedPacked / ROUNDS == 96,
            "96 bytes: one object and two strings"
        );

        var wideBytes = Convert.FromHexString(
            "9f"
                + string.Concat(
                    Enumerable
                        .Range(1, 15)
                        .Select(i =>
                            i.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)
                        )
                )
        );
        var wide = Measure(() => Wide15Codec.MessagePack.Read(wideBytes, out _));
        Console.WriteLine($"Wide15 read, messagepack: {wide / ROUNDS} bytes (the object only)");
        Expect.That(wide / ROUNDS == 32, "the object is the only allocation: " + wide / ROUNDS);
    }

    [Test]
    public void TheReadOnlyBackingOfACollectionCostsOneWrapper()
    {
        var holder = new Holder
        {
            Flat = new Flat5
            {
                Alpha = 1,
                Delta = Half.One,
                Gamma = "g",
            },
            Leaf = null,
            Rows =
            [
                new Flat5
                {
                    Alpha = 2,
                    Delta = Half.One,
                    Gamma = "g",
                },
                new Flat5
                {
                    Alpha = 3,
                    Delta = Half.One,
                    Gamma = "g",
                },
            ],
        };
        var json = new ArrayBufferWriter<byte>();
        var packed = new ArrayBufferWriter<byte>();
        _ = HolderCodec.Json.Write(holder, json);
        _ = HolderCodec.MessagePack.Write(holder, packed);
        var jsonBytes = json.WrittenSpan.ToArray();
        var packedBytes = packed.WrittenSpan.ToArray();
        var readJson = Measure(() => HolderCodec.Json.Read(jsonBytes, out _)) / ROUNDS;
        var readPacked = Measure(() => HolderCodec.MessagePack.Read(packedBytes, out _)) / ROUNDS;
        Console.WriteLine(
            $"Holder (three Flat5 objects, one in a list of two) read: json {readJson} bytes, messagepack {readPacked} bytes"
        );

        // the two items of the list, and what each way of holding them costs on top of the items themselves
        var items = new Flat5[2];
        var array = Measure(() => _sink = new Flat5[2]) / ROUNDS;
        var readOnly = Measure(() => _sink = new ReadOnlyCollection<Flat5>(items)) / ROUNDS;
        var boxedImmutable =
            Measure(() =>
                _sink = (IReadOnlyList<Flat5>)ImmutableCollectionsMarshal.AsImmutableArray(items)
            ) / ROUNDS;
        var list = Measure(() => _sink = new List<Flat5>(items)) / ROUNDS;
        var map = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
        var readOnlyMap = Measure(() => _sink = new ReadOnlyDictionary<string, int>(map)) / ROUNDS;
        var frozen = Measure(() => _sink = map.ToFrozenDictionary()) / ROUNDS;
        Console.WriteLine(
            $"two-item list: array {array} bytes; ReadOnlyCollection over it +{readOnly}; boxed ImmutableArray +{boxedImmutable}; List<T> copy +{list}"
        );
        Console.WriteLine(
            $"two-entry map: Dictionary then ReadOnlyDictionary +{readOnlyMap}; FrozenDictionary copy {frozen}"
        );
        Expect.That(readOnly <= 32, "the wrapper of a list is one small object: " + readOnly);
        Expect.That(readOnlyMap <= 40, "the wrapper of a map is one small object: " + readOnlyMap);
        Expect.That(
            frozen >= readOnlyMap * 3,
            "a frozen copy costs several times the wrapper: " + frozen + " against " + readOnlyMap
        );
    }

    private static long Measure(Action action)
    {
        for (var warm = 0; warm < ROUNDS; warm++)
        {
            action();
        }

        // The least of several attempts: a stray one-off allocation (a tiered-JIT step, a runtime
        // thread-static) can only add bytes to an attempt, never remove them, so the least is the cost of
        // the code itself and an equality between two such costs does not flake under load.
        var allocated = long.MaxValue;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < ROUNDS; i++)
            {
                action();
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return allocated;
    }

    private static long Measure(Func<WireReason> read) =>
        Measure(() =>
        {
            if (read() != WireReason.None)
            {
                throw new InvalidOperationException("the read was refused");
            }
        });
}
