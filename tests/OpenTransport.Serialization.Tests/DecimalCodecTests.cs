// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The decimal kinds against the spec text of section 4.1 and the runtime's own BID encoder and parser.</summary>
internal sealed class DecimalCodecTests
{
    [Test]
    public void Decimal128DataHaveTheSpecTextAndTheRuntimeBits()
    {
        var prng = new Prng(0xdec128);
        for (var i = 0; i < 30_000; i++)
        {
            OtDecimalRandom.Draw(
                prng,
                34,
                -6176,
                6111,
                out var negative,
                out var coefficient,
                out var exponent
            );
            var text = SpecOracles.DecimalText(negative, (BigInteger)coefficient, exponent);
            Expect.That(
                OtDecimal.TryCreateDecimal128(negative, coefficient, exponent, out var value)
                    == WireReason.None,
                "datum"
            );
            var runtimeBits = Decimal128.EncodeBinary(
                Decimal128.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            );
            Expect.That(
                runtimeBits == Decimal128.EncodeBinary(value),
                $"{text}: the runtime encodes {runtimeBits:x32}, the datum {Decimal128.EncodeBinary(value):x32}"
            );
            Expect.That(Written(value) == text, $"{text}: written as {Written(value)}");
            Expect.That(
                JsonNumbers.ParseDecimal128(Encoding.ASCII.GetBytes(text), out var parsed)
                    == WireReason.None
                    && Decimal128.EncodeBinary(parsed) == runtimeBits,
                $"{text}: does not read back"
            );
            Expect.That(
                OtDecimal.GetDatum(parsed, out var n, out var c, out var q) == WireReason.None
                    && n == negative
                    && c == coefficient
                    && q == exponent,
                $"{text}: the datum changed"
            );
        }
    }

    [Test]
    public void Decimal64DataHaveTheSpecTextAndTheRuntimeBits()
    {
        var prng = new Prng(0xdec64);
        Span<byte> buffer = stackalloc byte[JsonNumbers.MaxLength];
        for (var i = 0; i < 30_000; i++)
        {
            OtDecimalRandom.Draw(
                prng,
                16,
                -398,
                369,
                out var negative,
                out var coefficient,
                out var exponent
            );
            var text = SpecOracles.DecimalText(negative, (BigInteger)coefficient, exponent);
            Expect.That(
                OtDecimal.TryCreateDecimal64(negative, coefficient, exponent, out var value)
                    == WireReason.None,
                "datum"
            );
            var runtimeBits = Decimal64.EncodeBinary(
                Decimal64.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            );
            Expect.That(
                runtimeBits == Decimal64.EncodeBinary(value),
                $"{text}: the runtime encodes {runtimeBits:x16}, the datum {Decimal64.EncodeBinary(value):x16}"
            );
            Expect.That(
                JsonNumbers.FormatDecimal64(value, buffer, out var written) == WireReason.None
                    && Encoding.ASCII.GetString(buffer[..written]) == text,
                $"{text}: written differently"
            );
            Expect.That(
                JsonNumbers.ParseDecimal64(Encoding.ASCII.GetBytes(text), out var parsed)
                    == WireReason.None
                    && Decimal64.EncodeBinary(parsed) == runtimeBits,
                $"{text}: does not read back"
            );
        }
    }

    [Test]
    public void Decimal32DataHaveTheSpecTextAndTheRuntimeBits()
    {
        var prng = new Prng(0xdec32);
        Span<byte> buffer = stackalloc byte[JsonNumbers.MaxLength];
        for (var i = 0; i < 30_000; i++)
        {
            OtDecimalRandom.Draw(
                prng,
                7,
                -101,
                90,
                out var negative,
                out var coefficient,
                out var exponent
            );
            var text = SpecOracles.DecimalText(negative, (BigInteger)coefficient, exponent);
            Expect.That(
                OtDecimal.TryCreateDecimal32(negative, coefficient, exponent, out var value)
                    == WireReason.None,
                "datum"
            );
            var runtimeBits = Decimal32.EncodeBinary(
                Decimal32.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            );
            Expect.That(
                runtimeBits == Decimal32.EncodeBinary(value),
                $"{text}: the runtime encodes {runtimeBits:x8}, the datum {Decimal32.EncodeBinary(value):x8}"
            );
            Expect.That(
                JsonNumbers.FormatDecimal32(value, buffer, out var written) == WireReason.None
                    && Encoding.ASCII.GetString(buffer[..written]) == text,
                $"{text}: written differently"
            );
            Expect.That(
                JsonNumbers.ParseDecimal32(Encoding.ASCII.GetBytes(text), out var parsed)
                    == WireReason.None
                    && Decimal32.EncodeBinary(parsed) == runtimeBits,
                $"{text}: does not read back"
            );
        }
    }

    [Test]
    public void TheCohortIsKeptOnBothWires()
    {
        foreach (
            var (coefficient, exponent, text) in new[]
            {
                (150, -2, "1.50"),
                (15, -1, "1.5"),
                (1500, -3, "1.500"),
                (0, -2, "0.00"),
                (0, 3, "0E+3"),
                (10, 2, "1.0E+3"),
            }
        )
        {
            Expect.That(
                OtDecimal.TryCreateDecimal128(false, (UInt128)coefficient, exponent, out var value)
                    == WireReason.None,
                text
            );
            Expect.That(Written(value) == text, $"{text}: written as {Written(value)}");
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            Expect.That(
                new MessagePackWriter(buffer).WriteDecimal128(value) == WireReason.None,
                text
            );
            var reader = new MessagePackReader(buffer.WrittenSpan);
            Expect.That(
                reader.ReadDecimal128(out var read) == WireReason.None
                    && OtDecimal.GetDatum(read, out _, out var c, out var q) == WireReason.None
                    && c == (UInt128)coefficient
                    && q == exponent,
                $"{text}: the cohort changed"
            );
        }
    }

    [Test]
    public void EveryLargeFormOfDecimal32And64IsReadAndNoneOfDecimal128()
    {
        // The writer uses the large form from 2^23 and 2^53 up; the reader accepts it up to 10^p - 1.
        Expect.That(
            Bid.Compose32(false, 8388607, 0) >> 29 != 3
                && Bid.Compose32(false, 8388608, 0) >> 29 == 3,
            "decimal32 large form starts at 2^23"
        );
        Expect.That(
            Bid.Compose64(false, 9007199254740991, 0) >> 61 != 3
                && Bid.Compose64(false, 9007199254740992, 0) >> 61 == 3,
            "decimal64 large form starts at 2^53"
        );
        for (uint c = 8388600; c < 8388620; c++)
        {
            var bits = Bid.Compose32(false, c, 5);
            Expect.That(
                Bid.Decode32(bits, out var negative, out var coefficient, out var exponent)
                    == WireReason.None
                    && !negative
                    && coefficient == c
                    && exponent == 5,
                $"decimal32 {c}"
            );
        }

        for (ulong c = 9007199254740985; c < 9007199254740999; c++)
        {
            var bits = Bid.Compose64(true, c, -7);
            Expect.That(
                Bid.Decode64(bits, out var negative, out var coefficient, out var exponent)
                    == WireReason.None
                    && negative
                    && coefficient == c
                    && exponent == -7,
                $"decimal64 {c}"
            );
        }

        // A pattern with the large-form prefix and any decimal128 payload is refused as non-canonical.
        var prng = new Prng(0x1f);
        for (var i = 0; i < 2000; i++)
        {
            var bits = (prng.NextUInt128() & ~((UInt128)0x7 << 125)) | ((UInt128)0x3 << 125);
            if (((bits >> 122) & 0x1f) >= 30)
            {
                continue;
            }

            Expect.That(
                Bid.Decode128(bits, out _, out _, out _) == WireReason.NonCanonical,
                $"decimal128 large form {bits:x32}"
            );
        }
    }

    [Test]
    public void EveryNonFiniteBidPatternIsRefusedOnRead()
    {
        var prng = new Prng(0x2f);
        for (var i = 0; i < 5000; i++)
        {
            var infinity =
                (UInt128)(0x1e + (i % 2)) << 122
                | (prng.NextUInt128() & ((UInt128.One << 122) - 1))
                | (i % 3 == 0 ? UInt128.One << 127 : UInt128.Zero);
            Expect.That(
                Bid.Decode128(infinity, out _, out _, out _) == WireReason.NonFinite,
                $"decimal128 {infinity:x32}"
            );
            Expect.That(
                Bid.Decode64((ulong)(infinity >> 64), out _, out _, out _) == WireReason.NonFinite,
                $"decimal64 {(ulong)(infinity >> 64):x16}"
            );
            Expect.That(
                Bid.Decode32((uint)(infinity >> 96), out _, out _, out _) == WireReason.NonFinite,
                $"decimal32 {(uint)(infinity >> 96):x8}"
            );
        }
    }

    private static string Written(Decimal128 value)
    {
        Span<byte> buffer = stackalloc byte[JsonNumbers.MaxLength];
        return JsonNumbers.FormatDecimal128(value, buffer, out var written) == WireReason.None
            ? Encoding.ASCII.GetString(buffer[..written])
            : "refused";
    }
}
