// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// OpenTransport.NET-archive#180: a C# <see cref="decimal"/> member is the <c>decimal128</c> slot (design lock D11, no new kind). The codec
/// converts at the edge: a write is exact (a 96-bit coefficient and a scale up to 28 fit the 34 digits of decimal128,
/// and the scale is kept, OT-WIRE-303), and a read refuses a decimal128 that no <see cref="decimal"/> holds with
/// <c>range</c> (OT-WIRE-700, the fixed96 conversion), never rounding or clamping. The wire form is the decimal128 form on both wires.
/// </summary>
internal sealed class SystemDecimalTests
{
    private const string CONTRACTS = """
        [DataContract]
        public sealed record Money
        {
            [DataMember]
            public required decimal Amount { get; init; }

            [DataMember]
            public required decimal? Maybe { get; init; }

            [DataMember]
            public required IReadOnlyList<decimal> Items { get; init; }
        }

        [DataContract]
        public sealed record Money128
        {
            [DataMember]
            public required System.Numerics.Decimal128 Amount { get; init; }

            [DataMember]
            public required System.Numerics.Decimal128? Maybe { get; init; }

            [DataMember]
            public required IReadOnlyList<System.Numerics.Decimal128> Items { get; init; }
        }
        """;

    private static readonly Lazy<Assembly> _assembly = new(() =>
    {
        var run = Harness.Generate(CONTRACTS);
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        return run.Load();
    });

    private static readonly string[] _wires = ["Json", "MessagePack"];

    [Test]
    public void TheCatalogSlotOfADecimalIsDecimal128()
    {
        var run = Harness.GenerateCatalog("namespace Cases;\n" + CONTRACTS);
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        var catalog = CatalogWriterTests.Extract(run);
        var money = Section(catalog, "\"Money\"", "\"Money128\"");
        Expect.That(money.Contains("\"type\": \"decimal128\"", StringComparison.Ordinal), money);
        Expect.That(
            money.Contains("\"type\": \"nullable<decimal128>\"", StringComparison.Ordinal),
            money
        );
        Expect.That(
            money.Contains("\"type\": \"list<decimal128>\"", StringComparison.Ordinal),
            money
        );
    }

    [Test]
    public void TheEdgesOfDecimalRoundTripExactlyWithTheirScale()
    {
        decimal[] values =
        [
            decimal.MaxValue,
            decimal.MinValue,
            0m,
            7m,
            1.5m,
            1.50m,
            0.0000000000000000000000000001m,
            -7.9228162514264337593543950335m,
        ];
        foreach (var wire in _wires)
        {
            foreach (var value in values)
            {
                foreach (var maybe in new decimal?[] { null, value })
                {
                    var written = Money(value, maybe, [value, 1.50m, 1.5m]);
                    var (writeReason, bytes) = Codecs.Write(
                        _assembly.Value,
                        "MoneyCodec",
                        wire,
                        written
                    );
                    Expect.That(
                        writeReason == WireReason.None,
                        $"{wire} write {value}: {writeReason}"
                    );
                    var (readReason, read) = Codecs.Read(
                        _assembly.Value,
                        "MoneyCodec",
                        wire,
                        bytes
                    );
                    Expect.That(
                        readReason == WireReason.None,
                        $"{wire} read {value}: {readReason}"
                    );
                    ExpectSame(Get<decimal>(read!, "Amount"), value, wire + " amount");
                    var readMaybe = Get<decimal?>(read!, "Maybe");
                    Expect.That(readMaybe.HasValue == maybe.HasValue, $"{wire} maybe {readMaybe}");
                    if (maybe is { } some)
                    {
                        ExpectSame(readMaybe!.Value, some, wire + " maybe");
                    }

                    var items = Get<IReadOnlyList<decimal>>(read!, "Items");
                    Expect.That(items.Count == 3, $"{wire} items {items.Count}");
                    ExpectSame(items[0], value, wire + " item 0");
                    ExpectSame(items[1], 1.50m, wire + " item 1");
                    ExpectSame(items[2], 1.5m, wire + " item 2");
                }
            }
        }
    }

    [Test]
    public void ADecimalIsWrittenAsTheDecimal128FormWithItsScale()
    {
        foreach (var wire in _wires)
        {
            var asDecimal = Codecs.Write(
                _assembly.Value,
                "MoneyCodec",
                wire,
                Money(1.50m, null, [decimal.MaxValue, 0.0000000000000000000000000001m])
            );
            var asDecimal128 = Codecs.Write(
                _assembly.Value,
                "Money128Codec",
                wire,
                Money128(
                    Exact(false, 150, -2),
                    null,
                    [
                        Exact(false, ((UInt128)uint.MaxValue << 64) | ulong.MaxValue, 0),
                        Exact(false, 1, -28),
                    ]
                )
            );
            Expect.That(
                asDecimal.Reason == WireReason.None && asDecimal128.Reason == WireReason.None,
                $"{wire}: {asDecimal.Reason} {asDecimal128.Reason}"
            );
            Expect.That(
                asDecimal.Bytes.AsSpan().SequenceEqual(asDecimal128.Bytes),
                $"{wire}: a decimal is not written as the same decimal128"
            );
        }

        var json = Encoding.UTF8.GetString(
            Codecs.Write(_assembly.Value, "MoneyCodec", "Json", Money(1.50m, 1.5m, [])).Bytes
        );
        Expect.That(json.Contains("\"amount\":1.50", StringComparison.Ordinal), json);
        Expect.That(json.Contains("\"maybe\":1.5}", StringComparison.Ordinal), json);
    }

    /// <summary>
    /// <c>decimal.Negate(0.00m)</c> is a negative zero of scale 2. The writer folds it to the zero of that scale on both
    /// wires (OT-WIRE-305: a negative zero is never written), so the bytes are those of <c>0.00m</c> and a reader that
    /// refuses a negative zero accepts them.
    /// </summary>
    [Test]
    public void ANegativeZeroDecimalIsWrittenAsTheZeroOfItsScale()
    {
        var negativeZero = decimal.Negate(0.00m);
        Expect.That(
            decimal.GetBits(negativeZero)[3] < 0,
            "decimal.Negate(0.00m) has no sign bit on this runtime"
        );
        foreach (var wire in _wires)
        {
            var negative = Codecs.Write(
                _assembly.Value,
                "MoneyCodec",
                wire,
                Money(negativeZero, negativeZero, [negativeZero])
            );
            var positive = Codecs.Write(
                _assembly.Value,
                "MoneyCodec",
                wire,
                Money(0.00m, 0.00m, [0.00m])
            );
            Expect.That(
                negative.Reason == WireReason.None && positive.Reason == WireReason.None,
                $"{wire}: {negative.Reason} {positive.Reason}"
            );
            Expect.That(
                negative.Bytes.AsSpan().SequenceEqual(positive.Bytes),
                $"{wire}: a negative zero is not written as the zero of its scale"
            );
            var (reason, read) = Codecs.Read(_assembly.Value, "MoneyCodec", wire, negative.Bytes);
            Expect.That(reason == WireReason.None, $"{wire} read: {reason}");
            ExpectSame(Get<decimal>(read!, "Amount"), 0.00m, wire + " amount");
        }
    }

    [Test]
    public void ADecimal128ThatNoDecimalHoldsIsRefusedWithRange()
    {
        // 34 digits, a coefficient past 96 bits, an exponent above 0, and a scale of 29.
        Decimal128[] refused =
        [
            Exact(
                false,
                UInt128.Parse(
                    "1234567890123456789012345678901234",
                    System.Globalization.CultureInfo.InvariantCulture
                ),
                0
            ),
            Exact(true, (UInt128)1 << 96, 0),
            Exact(false, 1, 1),
            Exact(false, 1, -29),
        ];
        foreach (var wire in _wires)
        {
            foreach (var value in refused)
            {
                foreach (var place in new[] { "amount", "maybe", "item" })
                {
                    var source = place switch
                    {
                        "amount" => Money128(value, null, []),
                        "maybe" => Money128(Exact(false, 1, 0), value, []),
                        _ => Money128(Exact(false, 1, 0), null, [value]),
                    };
                    var (writeReason, bytes) = Codecs.Write(
                        _assembly.Value,
                        "Money128Codec",
                        wire,
                        source
                    );
                    Expect.That(
                        writeReason == WireReason.None,
                        $"{wire} {place} write {writeReason}"
                    );
                    var (readReason, read) = Codecs.Read(
                        _assembly.Value,
                        "MoneyCodec",
                        wire,
                        bytes
                    );
                    Expect.That(
                        readReason == WireReason.Range && read is null,
                        $"{wire} {place} {value}: read {readReason}"
                    );
                }
            }
        }
    }

    private static Decimal128 Exact(bool negative, UInt128 coefficient, int exponent)
    {
        var reason = OtDecimal.TryCreateDecimal128(negative, coefficient, exponent, out var value);
        Expect.That(reason == WireReason.None, $"decimal128 {coefficient}e{exponent}: {reason}");
        return value;
    }

    private static void ExpectSame(decimal actual, decimal expected, string what) =>
        Expect.That(
            decimal.GetBits(actual).SequenceEqual(decimal.GetBits(expected)),
            $"{what}: {actual} is not {expected} with its scale"
        );

    private static object Money(decimal amount, decimal? maybe, IReadOnlyList<decimal> items) =>
        Create("Money", ("Amount", amount), ("Maybe", maybe), ("Items", items));

    private static object Money128(
        Decimal128 amount,
        Decimal128? maybe,
        IReadOnlyList<Decimal128> items
    ) => Create("Money128", ("Amount", amount), ("Maybe", maybe), ("Items", items));

    private static object Create(string name, params (string Name, object? Value)[] members)
    {
        var type = _assembly.Value.GetTypes().Single(t => t.Name == name);
        var value = Activator.CreateInstance(type)!;
        foreach (var (member, set) in members)
        {
            type.GetProperty(member)!.SetValue(value, set);
        }

        return value;
    }

    private static T Get<T>(object value, string member) =>
        (T)value.GetType().GetProperty(member)!.GetValue(value)!;

    private static string Section(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        var end = text.IndexOf(to, start + 1, StringComparison.Ordinal);
        Expect.That(start >= 0, "no " + from + " in " + text);
        return end > start ? text[start..end] : text[start..];
    }
}
