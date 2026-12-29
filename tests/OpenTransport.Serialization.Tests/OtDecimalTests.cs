// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Numerics;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The exact decimal128 helpers against the definitions of rounding and against the runtime's operators.</summary>
internal sealed class OtDecimalTests
{
    private static readonly MidpointRounding[] MODES =
    [
        MidpointRounding.ToEven,
        MidpointRounding.AwayFromZero,
        MidpointRounding.ToZero,
        MidpointRounding.ToPositiveInfinity,
        MidpointRounding.ToNegativeInfinity,
    ];

    [Test]
    public void AdditionSubtractionAndMultiplicationAreExactAndAgreeWithTheRuntime()
    {
        var prng = new Prng(0xa11);
        for (var i = 0; i < 20_000; i++)
        {
            var a = Small(prng);
            var b = Small(prng);
            var (da, db) = (Datum(a), Datum(b));
            var exponent = Math.Min(da.Exponent, db.Exponent);
            var (alignedA, alignedB) = (
                da.Value * BigInteger.Pow(10, da.Exponent - exponent),
                db.Value * BigInteger.Pow(10, db.Exponent - exponent)
            );
            var product = Datum(
                Check(OtDecimal.MultiplyExact(a, b, out var multiplied), multiplied)
            );
            Expect.That(
                product.Value == da.Value * db.Value
                    && product.Exponent == da.Exponent + db.Exponent,
                $"{Show(da)} x {Show(db)} = {Show(product)}"
            );
            Expect.That(
                OtDecimal.Compare(multiplied, a * b, out var c3) == WireReason.None && c3 == 0,
                $"{Show(da)} x {Show(db)} differs from the runtime"
            );

            // A sum that needs more than 34 digits is refused, never rounded; every other sum is the exact one.
            var addedReason = OtDecimal.AddExact(a, b, out var added);
            var subtractedReason = OtDecimal.SubtractExact(a, b, out var subtracted);
            Expect.That(
                (addedReason == WireReason.None) == Fits(alignedA + alignedB),
                $"{Show(da)} + {Show(db)}: {addedReason.ToCode()}"
            );
            Expect.That(
                (subtractedReason == WireReason.None) == Fits(alignedA - alignedB),
                $"{Show(da)} - {Show(db)}: {subtractedReason.ToCode()}"
            );
            if (addedReason == WireReason.None)
            {
                var sum = Datum(added);
                Expect.That(
                    SameValueAtPreferredOrLaterExponent(sum, alignedA + alignedB, exponent),
                    $"{Show(da)} + {Show(db)} = {Show(sum)}"
                );
                Expect.That(
                    OtDecimal.Compare(added, a + b, out var c1) == WireReason.None && c1 == 0,
                    $"{Show(da)} + {Show(db)} differs from the runtime"
                );
            }

            if (subtractedReason == WireReason.None)
            {
                var difference = Datum(subtracted);
                Expect.That(
                    SameValueAtPreferredOrLaterExponent(difference, alignedA - alignedB, exponent),
                    $"{Show(da)} - {Show(db)} = {Show(difference)}"
                );
                Expect.That(
                    OtDecimal.Compare(subtracted, a - b, out var c2) == WireReason.None && c2 == 0,
                    $"{Show(da)} - {Show(db)} differs from the runtime"
                );
            }
        }
    }

    /// <summary>
    /// The result is the exact value; it has the preferred exponent when the coefficient fits 34 digits there, and
    /// otherwise the smallest exponent above it that drops only zeros.
    /// </summary>
    private static bool SameValueAtPreferredOrLaterExponent(
        (BigInteger Value, int Exponent) result,
        BigInteger exact,
        int preferred
    )
    {
        if (
            result.Exponent < preferred
            || result.Value * BigInteger.Pow(10, result.Exponent - preferred) != exact
        )
        {
            return false;
        }

        var fitsAtPreferred =
            BigInteger.Abs(exact).ToString(CultureInfo.InvariantCulture).Length <= 34;
        return fitsAtPreferred
            ? result.Exponent == preferred
            : BigInteger.Abs(result.Value).ToString(CultureInfo.InvariantCulture).Length == 34
                && (
                    result.Value.IsZero
                    || !(result.Value % 10).IsZero
                    || result.Exponent > preferred
                );
    }

    /// <summary>Whether the value fits 34 digits at some exponent: without its trailing zeros it has at most 34 digits.</summary>
    private static bool Fits(BigInteger value)
    {
        value = BigInteger.Abs(value);
        while (!value.IsZero && (value % 10).IsZero)
        {
            value /= 10;
        }

        return value.ToString(CultureInfo.InvariantCulture).Length <= 34;
    }

    [Test]
    public void DivisionQuantizeAndRoundRoundOnceInTheDirectionOfTheMode()
    {
        var prng = new Prng(0xd1f);
        for (var i = 0; i < 20_000; i++)
        {
            var a = Small(prng);
            var b = Small(prng);
            var quantum = Quantum(prng);
            var (da, db, dq) = (Datum(a), Datum(b), Datum(quantum));
            foreach (var mode in MODES)
            {
                var divided = OtDecimal.Divide(a, b, quantum, mode, out var quotient);
                if (db.Value.IsZero)
                {
                    Expect.That(divided == WireReason.NonFinite, "division by zero");
                }
                else if (divided == WireReason.None)
                {
                    // x = (a / b) in units of 10^q = (da.Value x 10^(ea - eb - q)) / db.Value; the result r must be the mode's choice.
                    var shift = da.Exponent - db.Exponent - dq.Exponent;
                    var numerator = da.Value * (shift >= 0 ? BigInteger.Pow(10, shift) : 1);
                    var denominator = db.Value * (shift < 0 ? BigInteger.Pow(10, -shift) : 1);
                    var r = Datum(quotient);
                    Expect.That(
                        r.Exponent == dq.Exponent
                            && IsRoundedBy(numerator, denominator, r.Value, mode),
                        $"{Show(da)} / {Show(db)} at {Show(dq)} by {mode} gave {Show(r)}"
                    );
                }
                else
                {
                    Expect.That(
                        divided == WireReason.Range,
                        $"{Show(da)} / {Show(db)} at {Show(dq)}: {divided.ToCode()}"
                    );
                }

                var quantized = OtDecimal.Quantize(a, quantum, mode, out var q);
                if (quantized == WireReason.None)
                {
                    var shift = da.Exponent - dq.Exponent;
                    var r = Datum(q);
                    var expectedExact =
                        shift >= 0
                            ? (da.Value * BigInteger.Pow(10, shift), BigInteger.One)
                            : (da.Value, BigInteger.Pow(10, -shift));
                    Expect.That(
                        r.Exponent == dq.Exponent
                            && IsRoundedBy(expectedExact.Item1, expectedExact.Item2, r.Value, mode),
                        $"quantize {Show(da)} to {Show(dq)} by {mode} gave {Show(r)}"
                    );
                }

                var digits = prng.Between(0, 8);
                var rounded = OtDecimal.Round(a, digits, mode, out var rd);
                if (rounded == WireReason.None)
                {
                    var r = Datum(rd);
                    Expect.That(
                        r.Exponent >= -digits || r.Exponent == da.Exponent,
                        $"round {Show(da)} to {digits} gave {Show(r)}"
                    );
                    if (da.Exponent >= -digits)
                    {
                        Expect.That(
                            r.Exponent == da.Exponent && r.Value == da.Value,
                            "a value with fewer digits is not extended"
                        );
                    }
                }
            }
        }
    }

    [Test]
    public void ConversionsKeepTheDatumOrRefuse()
    {
        var prng = new Prng(0xc0f);
        for (var i = 0; i < 20_000; i++)
        {
            var value = OtDecimalRandom.Decimal128(prng);
            var datum = Datum(value);
            var fits64 =
                datum.Value.GetBitLength() >= 0
                && BigInteger.Abs(datum.Value) < BigInteger.Pow(10, 16)
                && datum.Exponent is >= -398 and <= 369;
            var reason64 = OtDecimal.ToDecimal64(value, out var narrow64);
            Expect.That(
                (reason64 == WireReason.None) == fits64 && (fits64 || reason64 == WireReason.Range),
                $"{Show(datum)} to decimal64: {reason64.ToCode()}"
            );
            if (fits64)
            {
                Expect.That(
                    OtDecimal.FromDecimal64(narrow64, out var back) == WireReason.None
                        && Decimal128.EncodeBinary(back) == Decimal128.EncodeBinary(value),
                    "decimal64 round trip"
                );
            }

            var fits32 =
                BigInteger.Abs(datum.Value) < BigInteger.Pow(10, 7)
                && datum.Exponent is >= -101 and <= 90;
            var reason32 = OtDecimal.ToDecimal32(value, out var narrow32);
            Expect.That(
                (reason32 == WireReason.None) == fits32,
                $"{Show(datum)} to decimal32: {reason32.ToCode()}"
            );
            if (fits32)
            {
                Expect.That(
                    OtDecimal.FromDecimal32(narrow32, out var back) == WireReason.None
                        && Decimal128.EncodeBinary(back) == Decimal128.EncodeBinary(value),
                    "decimal32 round trip"
                );
            }

            var fitsFixed =
                BigInteger.Abs(datum.Value) < BigInteger.Pow(2, 96)
                && datum.Exponent is >= -28 and <= 0;
            var reasonFixed = OtDecimal.ToSystemDecimal(value, out var system);
            Expect.That(
                (reasonFixed == WireReason.None) == fitsFixed,
                $"{Show(datum)} to decimal: {reasonFixed.ToCode()}"
            );
            if (fitsFixed)
            {
                Expect.That(
                    Decimal128.EncodeBinary(OtDecimal.FromSystemDecimal(system))
                        == Decimal128.EncodeBinary(value),
                    "System.Decimal round trip keeps the datum"
                );
            }
        }

        for (var i = 0; i < 20_000; i++)
        {
            var system = new decimal(
                prng.Next(int.MaxValue),
                prng.Next(int.MaxValue),
                prng.Next(int.MaxValue),
                prng.Next(2) == 1,
                (byte)prng.Between(0, 28)
            );
            var wide = OtDecimal.FromSystemDecimal(system);
            Expect.That(
                OtDecimal.ToSystemDecimal(wide, out var back) == WireReason.None
                    && decimal.GetBits(back).AsSpan().SequenceEqual(decimal.GetBits(system)),
                $"{system}: the System.Decimal changed through decimal128"
            );
        }

        Expect.That(
            OtDecimal.FromInt128(Int128.MaxValue, out _) == WireReason.Range,
            "int128 maximum has 39 digits"
        );
        Expect.That(
            OtDecimal.FromInt128(-(Int128)BigInteger.Pow(10, 34) + 1, out var minusMax)
                == WireReason.None
                && Datum(minusMax).Value == -(BigInteger.Pow(10, 34) - 1),
            "34 nines"
        );
        Expect.That(
            OtDecimal.FromUInt128(UInt128.MaxValue, out _) == WireReason.Range,
            "uint128 maximum has 39 digits"
        );
    }

    private static bool IsRoundedBy(
        BigInteger numerator,
        BigInteger denominator,
        BigInteger result,
        MidpointRounding mode
    )
    {
        // x = numerator / denominator with a positive denominator; the conditions are the definitions of the modes.
        if (denominator.Sign < 0)
        {
            (numerator, denominator) = (-numerator, -denominator);
        }

        BigInteger Times(BigInteger n) => n * denominator;
        var below = Times(result) <= numerator; // result <= x
        var above = Times(result) >= numerator; // result >= x
        var half = denominator; // compare 2|x - r| with 1 in units: |2 n - 2 r d| vs d
        var twiceDistance = BigInteger.Abs((2 * numerator) - (2 * Times(result)));
        switch (mode)
        {
            case MidpointRounding.ToZero:
                return numerator.Sign >= 0
                    ? below && Times(result + 1) > numerator
                    : above && Times(result - 1) < numerator;
            case MidpointRounding.ToPositiveInfinity:
                return above && Times(result - 1) < numerator;
            case MidpointRounding.ToNegativeInfinity:
                return below && Times(result + 1) > numerator;
            case MidpointRounding.AwayFromZero:
                return twiceDistance < half
                    || (
                        twiceDistance == half
                        && BigInteger.Abs(result) * denominator > BigInteger.Abs(numerator)
                    );
            default:
                return twiceDistance < half || (twiceDistance == half && result.IsEven);
        }
    }

    private static Decimal128 Small(Prng prng)
    {
        OtDecimalRandom.Draw(
            prng,
            14,
            -12,
            12,
            out var negative,
            out var coefficient,
            out var exponent
        );
        _ = OtDecimal.TryCreateDecimal128(negative, coefficient, exponent, out var value);
        return value;
    }

    private static Decimal128 Quantum(Prng prng)
    {
        _ = OtDecimal.TryCreateDecimal128(false, 1, prng.Between(-14, 3), out var value);
        return value;
    }

    private static (BigInteger Value, int Exponent) Datum(Decimal128 value)
    {
        Expect.That(
            OtDecimal.GetDatum(value, out var negative, out var coefficient, out var exponent)
                == WireReason.None,
            "a datum"
        );
        return (negative ? -(BigInteger)coefficient : (BigInteger)coefficient, exponent);
    }

    private static Decimal128 Check(WireReason reason, Decimal128 value)
    {
        Expect.That(reason == WireReason.None, $"unexpected refusal {reason.ToCode()}");
        return value;
    }

    private static string Show((BigInteger Value, int Exponent) datum) =>
        string.Create(CultureInfo.InvariantCulture, $"{datum.Value}e{datum.Exponent}");
}
