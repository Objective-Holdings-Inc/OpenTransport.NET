// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;
using OpenTransport.Serialization.Tests.HandWritten;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The strictness property of OT-WIRE-001 for the objects, unions and json trees of the fixture, on both wires, read
/// through the interpreter and by mutation: whatever the reader accepts, the writer writes back byte for byte, a refused read
/// returns no value, and no input makes a reader throw.
/// </summary>
internal sealed class ObjectFuzzTests
{
    private static readonly string[] SLOTS =
    [
        "Flat5",
        "Ordered",
        "Leaf",
        "Holder",
        "Pair2",
        "Wide15",
        "Empty",
        "Page<int32>",
        "Page<Flat5>",
        "Shape",
        "list<Shape>",
        "map<Shape>",
        "nullable<Leaf>",
        "nullable<Shape>",
        "json",
    ];

    /// <summary>The markers that start a container, a null, a boolean, a float, a string, an ext or a small integer: bytes that make a reader go deeper.</summary>
    private static readonly byte[] MESSAGEPACK_MARKERS =
    [
        0x00,
        0x01,
        0x02,
        0x7f,
        0x80,
        0x81,
        0x82,
        0x90,
        0x91,
        0x92,
        0x93,
        0x95,
        0x9f,
        0xa0,
        0xa1,
        0xa2,
        0xbf,
        0xc0,
        0xc1,
        0xc2,
        0xc3,
        0xc4,
        0xcb,
        0xcc,
        0xcd,
        0xd0,
        0xd5,
        0xd6,
        0xd8,
        0xd9,
        0xdc,
        0xdd,
        0xde,
        0xdf,
        0xe0,
        0xff,
    ];

    private const string TEXT_ALPHABET = "\"\\/ubfnrtTZ:.-+,{}[]0123456789abcdefABCDEFxnul =_$";

    [Test]
    public void WhatTheObjectReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0x0b1ec8);
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot == "json" ? null : slot)!;
            var accepted = 0;
            for (var i = 0; i < 6_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteJson(original, out var text) == WireReason.None,
                    $"{slot}: the random value is refused"
                );
                Expect.That(
                    codec.ReadJson(text, out var read) == WireReason.None
                        && codec.Same(original, read!),
                    $"{slot}: {Encoding.UTF8.GetString(text)} does not read back as written"
                );
                var input = StrictFuzzTests.DamageText(text, prng, TEXT_ALPHABET);
                var reason = codec.ReadJson(input, out var value);
                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        codec.WriteJson(value!, out var again) == WireReason.None
                            && again.AsSpan().SequenceEqual(input),
                        $"{slot}: {Encoding.UTF8.GetString(input)} was accepted but is written as {Encoding.UTF8.GetString(again)}"
                    );
                }
                else
                {
                    Expect.That(value is null, $"{slot}: a refused read returned a value");
                }
            }

            Expect.That(
                accepted > 30,
                $"{slot}: only {accepted} damaged texts were accepted, the property is not exercised"
            );
        }
    }

    [Test]
    public void WhatTheObjectMessagePackReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0x0b1eca);
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot == "json" ? null : slot)!;
            var accepted = 0;
            for (var i = 0; i < 6_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteMsgPack(original, out var bytes) == WireReason.None,
                    $"{slot}: the random value is refused"
                );
                Expect.That(
                    codec.ReadMsgPack(bytes, out var read) == WireReason.None
                        && codec.Same(original, read!),
                    $"{slot}: {Convert.ToHexString(bytes)} does not read back as written"
                );
                var input = StrictFuzzTests.Damage(bytes, prng);
                var reason = codec.ReadMsgPack(input, out var value);
                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        codec.WriteMsgPack(value!, out var again) == WireReason.None
                            && again.AsSpan().SequenceEqual(input),
                        $"{slot}: {Convert.ToHexString(input)} was accepted but is written as {Convert.ToHexString(again)}"
                    );
                }
                else
                {
                    Expect.That(value is null, $"{slot}: a refused read returned a value");
                }
            }

            Expect.That(
                accepted > 100,
                $"{slot}: only {accepted} damaged inputs were accepted, the property is not exercised"
            );
        }
    }

    [Test]
    public void ArbitraryBytesNeverMakeAnObjectMessagePackReaderThrow()
    {
        var prng = new Prng(0x0b1ecb);
        var buffer = new byte[60];
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot == "json" ? null : slot)!;
            for (var i = 0; i < 20_000; i++)
            {
                var length = prng.Next(buffer.Length + 1);
                for (var b = 0; b < length; b++)
                {
                    buffer[b] =
                        prng.Next(3) == 0
                            ? (byte)prng.NextUInt64()
                            : MESSAGEPACK_MARKERS[prng.Next(MESSAGEPACK_MARKERS.Length)];
                }

                _ = codec.ReadMsgPack(buffer[..length], out _);
            }
        }
    }

    [Test]
    public void ArbitraryBytesNeverMakeAnObjectReaderThrow()
    {
        var prng = new Prng(0x0b1ec9);
        var buffer = new byte[60];
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot == "json" ? null : slot)!;
            for (var i = 0; i < 20_000; i++)
            {
                var length = prng.Next(buffer.Length + 1);
                for (var b = 0; b < length; b++)
                {
                    buffer[b] =
                        prng.Next(8) == 0
                            ? (byte)prng.NextUInt64()
                            : (byte)TEXT_ALPHABET[prng.Next(TEXT_ALPHABET.Length)];
                }

                _ = codec.ReadJson(buffer[..length], out _);
            }
        }
    }
}
