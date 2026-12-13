// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The strictness property of OT-WIRE-001, checked by mutation: whatever a reader accepts, the writer
/// writes back byte for byte, and no input makes a reader throw. The inputs are canonical encodings that are
/// then damaged, so the damage lands on every kind of boundary (shortest forms, ext codes, texts).
/// </summary>
internal sealed class StrictFuzzTests
{
    private static readonly string[] KINDS =
    [
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
        "binary16",
        "binary32",
        "binary64",
        "binary128",
        "decimal32",
        "decimal64",
        "decimal128",
        "duration",
    ];

    private const string TEXT_ALPHABET = "0123456789+-.eE ";

    [Test]
    public void WhatTheMessagePackReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0xf0221);
        foreach (var kind in KINDS)
        {
            var codec = KindCodecs.For(kind)!;
            var accepted = 0;
            for (var i = 0; i < 20_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteMsgPack(original, out var bytes) == WireReason.None,
                    $"{kind}: the random value is refused"
                );
                var input = Damage(bytes, prng);
                var reason = codec.ReadMsgPack(input, out var value);
                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        codec.WriteMsgPack(value!, out var again) == WireReason.None
                            && again.AsSpan().SequenceEqual(input),
                        $"{kind}: {Convert.ToHexString(input)} was accepted but is written as {Convert.ToHexString(again)}"
                    );
                }
                else
                {
                    Expect.That(value is null, $"{kind}: a refused read returned a value");
                }
            }

            Expect.That(
                accepted > 100,
                $"{kind}: only {accepted} damaged inputs were accepted, the property is not exercised"
            );
        }
    }

    [Test]
    public void WhatTheJsonReadersAcceptIsWhatTheWritersWrite()
    {
        var prng = new Prng(0xf0222);
        foreach (var kind in KINDS)
        {
            var codec = KindCodecs.For(kind)!;
            var accepted = 0;
            for (var i = 0; i < 20_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteJson(original, out var text) == WireReason.None,
                    $"{kind}: the random value is refused"
                );
                var input = DamageText(text, prng);
                var reason = codec.ReadJson(input, out var value);
                if (reason == WireReason.None)
                {
                    accepted++;
                    Expect.That(
                        codec.WriteJson(value!, out var again) == WireReason.None
                            && again.AsSpan().SequenceEqual(input),
                        $"{kind}: {Encoding.ASCII.GetString(input)} was accepted but is written as {Encoding.ASCII.GetString(again)}"
                    );
                }
                else
                {
                    Expect.That(value is null, $"{kind}: a refused read returned a value");
                }
            }

            Expect.That(
                accepted > 100,
                $"{kind}: only {accepted} damaged texts were accepted, the property is not exercised"
            );
        }
    }

    [Test]
    public void EveryRandomValueRoundTripsOnBothWires()
    {
        var prng = new Prng(0xf0223);
        foreach (var kind in KINDS)
        {
            var codec = KindCodecs.For(kind)!;
            for (var i = 0; i < 20_000; i++)
            {
                var original = codec.RandomValue(prng);
                Expect.That(
                    codec.WriteMsgPack(original, out var bytes) == WireReason.None
                        && codec.ReadMsgPack(bytes, out var fromBytes) == WireReason.None
                        && codec.Same(original, fromBytes!),
                    $"{kind}: msgpack round trip of {Convert.ToHexString(bytes)}"
                );
                Expect.That(
                    codec.WriteJson(original, out var text) == WireReason.None
                        && codec.ReadJson(text, out var fromText) == WireReason.None
                        && codec.Same(original, fromText!),
                    $"{kind}: json round trip of {Encoding.ASCII.GetString(text)}"
                );
            }
        }
    }

    [Test]
    public void ArbitraryBytesNeverMakeAReaderThrow()
    {
        var prng = new Prng(0xf0224);
        var buffer = new byte[24];
        foreach (var kind in KINDS)
        {
            var codec = KindCodecs.For(kind)!;
            for (var i = 0; i < 20_000; i++)
            {
                var length = prng.Next(buffer.Length + 1);
                for (var b = 0; b < length; b++)
                {
                    buffer[b] =
                        prng.Next(3) == 0
                            ? (byte)(0xc0 + prng.Next(0x40))
                            : (byte)prng.NextUInt64();
                }

                _ = codec.ReadMsgPack(buffer[..length], out _);
                for (var b = 0; b < length; b++)
                {
                    buffer[b] = (byte)TEXT_ALPHABET[prng.Next(TEXT_ALPHABET.Length)];
                }

                _ = codec.ReadJson(buffer[..length], out _);
            }
        }
    }

    internal static byte[] Damage(byte[] bytes, Prng prng)
    {
        var copy = (byte[])bytes.Clone();
        switch (prng.Next(8))
        {
            case 0:
            case 1:
                return copy;
            case 2:
                return copy[..prng.Next(copy.Length)];
            case 3:
                return [.. copy, (byte)prng.NextUInt64()];
            case 4:
                copy[prng.Next(copy.Length)] ^= (byte)(1 << prng.Next(8));
                return copy;
            case 5:
                copy[0] = (byte)prng.NextUInt64();
                return copy;
            case 6:
                if (copy.Length > 1)
                {
                    copy[1] = (byte)(0x10 + prng.Next(12));
                }

                return copy;
            default:
                copy[prng.Next(copy.Length)] = (byte)prng.NextUInt64();
                return copy;
        }
    }

    internal static byte[] DamageText(byte[] text, Prng prng, string alphabet = TEXT_ALPHABET)
    {
        var characters = new List<byte>(text);
        switch (prng.Next(7))
        {
            case 0:
                break;
            case 1:
                characters.RemoveAt(prng.Next(characters.Count));
                break;
            case 2:
                characters.Insert(
                    prng.Next(characters.Count + 1),
                    (byte)alphabet[prng.Next(alphabet.Length)]
                );
                break;
            case 3:
                characters[prng.Next(characters.Count)] = (byte)
                    alphabet[prng.Next(alphabet.Length)];
                break;
            case 4:
                var at = prng.Next(characters.Count);
                characters[at] = (byte)(characters[at] ^ 0x20);
                break;
            case 5:
                characters.Insert(prng.Next(characters.Count + 1), (byte)'0');
                break;
            default:
                var duplicate = prng.Next(characters.Count);
                characters.Insert(duplicate, characters[duplicate]);
                break;
        }

        return [.. characters];
    }
}
