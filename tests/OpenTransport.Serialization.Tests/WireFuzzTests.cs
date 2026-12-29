// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The strictness property of OT-WIRE-001 for the non-numeric kinds, checked by mutation: whatever a reader
/// accepts, the writer writes back byte for byte, a refused read returns no value, and no input makes a reader
/// throw. The inputs are canonical encodings that are then damaged, so the damage lands on every boundary.
/// </summary>
internal sealed class WireFuzzTests
{
    private static readonly string[] SLOTS =
    [
        "boolean",
        "string",
        "bytes",
        "uuid",
        "date",
        "time",
        "datetime",
        "list<int32>",
        "list<string>",
        "map<int32>",
        "map<string>",
        "map<uuid,int32>",
        "map<uuid,string>",
        "nullable<string>",
        "nullable<datetime>",
        "list<nullable<uuid>>",
        "map<list<boolean>>",
        "list<list<bytes>>",
        "uri",
        "list<uri>",
        "nullable<uri>",
    ];

    private const string TEXT_ALPHABET = "\"\\/ubfnrtTZ:.-+,{}[]0123456789abcdefABCDEFxn lue=_";

    [Test]
    public void WhatTheMessagePackReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0xf1a21);
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot)!;
            var accepted = 0;
            for (var i = 0; i < 20_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteMsgPack(original, out var bytes) == WireReason.None,
                    $"{slot}: the random value is refused"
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
    public void WhatTheJsonReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0xf1a22);
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot)!;
            var accepted = 0;
            for (var i = 0; i < 20_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteJson(original, out var text) == WireReason.None,
                    $"{slot}: the random value is refused"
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
                accepted > 100,
                $"{slot}: only {accepted} damaged texts were accepted, the property is not exercised"
            );
        }
    }

    [Test]
    public void ArbitraryBytesNeverMakeAReaderThrow()
    {
        var prng = new Prng(0xf1a24);
        var buffer = new byte[40];
        foreach (var slot in SLOTS)
        {
            var codec = KindCodecs.For(slot, slot)!;
            for (var i = 0; i < 20_000; i++)
            {
                var length = prng.Next(buffer.Length + 1);
                for (var b = 0; b < length; b++)
                {
                    buffer[b] =
                        prng.Next(3) == 0
                            ? (byte)(0x80 + prng.Next(0x80))
                            : (byte)prng.NextUInt64();
                }

                _ = codec.ReadMsgPack(buffer[..length], out _);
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
