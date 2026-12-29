// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>The implementation is held to <c>spec/slots.json</c>: the reason list, the ext codes, the text bounds.</summary>
internal sealed class SlotTableTests
{
    private static readonly Lazy<JsonDocument> _slots = new(() =>
        JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "spec", "slots.json"))
        )
    );

    [Test]
    public void WireReasonMatchesTheReasonTable()
    {
        var table = _slots
            .Value.RootElement.GetProperty("reasons")
            .EnumerateArray()
            .Select(r => r.GetProperty("code").GetString()!)
            .ToList();
        var members = Enum.GetValues<WireReason>().Where(r => r != WireReason.None).ToList();
        Expect.That(
            members.Count == table.Count,
            $"WireReason has {members.Count} reasons, slots.json has {table.Count}"
        );
        for (var i = 0; i < table.Count; i++)
        {
            Expect.That(
                members[i].ToCode() == table[i],
                $"reason {i}: the enum says {members[i].ToCode()}, the table says {table[i]}"
            );
            Expect.That((int)members[i] == i + 1, $"reason {table[i]} is not the number {i + 1}");
        }

        Expect.That(WireReason.None.ToCode() == "none", "None has no code in the table");
    }

    [Test]
    public void TheWritersUseTheExtCodesAndWidthsOfTheTable()
    {
        var seen = new HashSet<string>();
        foreach (var kind in _slots.Value.RootElement.GetProperty("kinds").EnumerateArray())
        {
            var msgpack = kind.GetProperty("msgpack");
            if (
                msgpack.GetProperty("family").GetString() != "fixext"
                || !HasWriter(kind.GetProperty("id").GetString()!)
            )
            {
                continue;
            }

            var buffer = new ArrayBufferWriter<byte>();
            Write(kind.GetProperty("id").GetString()!, buffer);
            var marker = Convert.ToByte(msgpack.GetProperty("marker").GetString(), 16);
            var code = Convert.ToByte(msgpack.GetProperty("extCode").GetString()![2..], 16);
            var written = buffer.WrittenSpan;
            Expect.That(
                written[0] == marker && written[1] == code,
                $"{kind.GetProperty("id").GetString()} is written with {Convert.ToHexString(written[..2])}"
            );
            Expect.That(
                written.Length == 2 + msgpack.GetProperty("payloadBytes").GetInt32(),
                $"{kind.GetProperty("id").GetString()} is {written.Length} bytes"
            );
            seen.Add(kind.GetProperty("id").GetString()!);
        }

        Expect.That(
            seen.Count == 7,
            $"{seen.Count} ext kinds were checked, expected 7 (int128, uint128, binary16, binary128, decimal32, decimal64, decimal128)"
        );
    }

    [Test]
    public void TheTextBoundsAreTheOnesOfTheTable()
    {
        var bounds = new Dictionary<string, int>
        {
            ["int8"] = JsonNumbers.INT8_MAX_LENGTH,
            ["int16"] = JsonNumbers.INT16_MAX_LENGTH,
            ["int32"] = JsonNumbers.INT32_MAX_LENGTH,
            ["int64"] = JsonNumbers.INT64_MAX_LENGTH,
            ["int128"] = JsonNumbers.INT128_MAX_LENGTH,
            ["uint8"] = JsonNumbers.UINT8_MAX_LENGTH,
            ["uint16"] = JsonNumbers.UINT16_MAX_LENGTH,
            ["uint32"] = JsonNumbers.UINT32_MAX_LENGTH,
            ["uint64"] = JsonNumbers.UINT64_MAX_LENGTH,
            ["uint128"] = JsonNumbers.UINT128_MAX_LENGTH,
            ["duration"] = JsonNumbers.INT64_MAX_LENGTH,
            ["binary16"] = JsonNumbers.BINARY16_MAX_LENGTH,
            ["binary32"] = JsonNumbers.BINARY32_MAX_LENGTH,
            ["binary64"] = JsonNumbers.BINARY64_MAX_LENGTH,
            ["binary128"] = JsonNumbers.BINARY128_MAX_LENGTH,
            ["decimal32"] = JsonNumbers.DECIMAL32_MAX_LENGTH,
            ["decimal64"] = JsonNumbers.DECIMAL64_MAX_LENGTH,
            ["decimal128"] = JsonNumbers.DECIMAL128_MAX_LENGTH,
        };
        var checkedKinds = 0;
        foreach (var kind in _slots.Value.RootElement.GetProperty("kinds").EnumerateArray())
        {
            if (bounds.TryGetValue(kind.GetProperty("id").GetString()!, out var bound))
            {
                var json = kind.GetProperty("json");
                Expect.That(
                    json.GetProperty("maxLength").GetInt32() == bound,
                    $"{kind.GetProperty("id").GetString()}: the table says {json.GetProperty("maxLength").GetInt32()}, the code {bound}"
                );
                checkedKinds++;
            }
        }

        Expect.That(
            checkedKinds == bounds.Count,
            $"{checkedKinds} of {bounds.Count} kinds were found in the table"
        );
        Expect.That(bounds.Values.Max() == JsonNumbers.MaxLength, "MaxLength is the longest bound");
    }

    [Test]
    public void TheDecimalParametersAreTheOnesOfTheTable()
    {
        var expected = new Dictionary<string, DecimalKind>
        {
            ["decimal32"] = DecimalKind.Decimal32,
            ["decimal64"] = DecimalKind.Decimal64,
            ["decimal128"] = DecimalKind.Decimal128,
        };
        foreach (var kind in _slots.Value.RootElement.GetProperty("kinds").EnumerateArray())
        {
            if (expected.TryGetValue(kind.GetProperty("id").GetString()!, out var decimalKind))
            {
                var set = kind.GetProperty("valueSet");
                Expect.That(set.GetProperty("digits").GetInt32() == decimalKind.Digits, "digits");
                Expect.That(
                    set.GetProperty("exponentMin").GetInt32() == decimalKind.MinExponent,
                    "exponentMin"
                );
                Expect.That(
                    set.GetProperty("exponentMax").GetInt32() == decimalKind.MaxExponent,
                    "exponentMax"
                );
                Expect.That(
                    decimalKind.Limit
                        == UInt128.Parse(
                            "1" + new string('0', decimalKind.Digits),
                            System.Globalization.CultureInfo.InvariantCulture
                        ),
                    "the coefficient limit is 10^p"
                );
                Expect.That(set.GetProperty("bias").GetInt32() == -decimalKind.MinExponent, "bias");
            }
        }
    }

    private static bool HasWriter(string kind) =>
        kind
            is "int128"
                or "uint128"
                or "binary16"
                or "binary128"
                or "decimal32"
                or "decimal64"
                or "decimal128";

    private static void Write(string kind, IBufferWriter<byte> buffer)
    {
        var writer = new MessagePackWriter(buffer);
        switch (kind)
        {
            case "int128":
                writer.WriteInt128(5);
                break;
            case "uint128":
                writer.WriteUInt128(5);
                break;
            case "binary16":
                _ = writer.WriteBinary16(Half.One);
                break;
            case "binary128":
                _ = writer.WriteBinary128(1.0);
                break;
            case "decimal32":
                _ = writer.WriteDecimal32(Decimal32.One);
                break;
            case "decimal64":
                _ = writer.WriteDecimal64(Decimal64.One);
                break;
            default:
                _ = writer.WriteDecimal128(Decimal128.One);
                break;
        }
    }
}
