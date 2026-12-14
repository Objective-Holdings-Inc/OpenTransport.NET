// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace OpenTransport.Serialization.Tests;

/// <summary>The outcome counts of one kind in one file.</summary>
internal sealed class KindCounts
{
    internal int Passed { get; set; }

    internal int Pending { get; set; }

    internal int OutOfScope { get; set; }

    internal int Failed { get; set; }
}

/// <summary>What running one vector file did: every case is passed, pending-owner (marked in the file), out-of-scope or failed.</summary>
internal sealed class FileReport(string name)
{
    internal string Name { get; } = name;

    internal int Total { get; set; }

    internal int Passed { get; set; }

    internal HashSet<string> PassedIds { get; } = [];

    /// <summary>Cases the file marks <c>pending-owner</c>: never run.</summary>
    internal List<string> PendingIds { get; } = [];

    internal int OutOfScope { get; set; }

    internal List<string> Failures { get; } = [];

    internal SortedDictionary<string, KindCounts> ByKind { get; } = [];

    internal int Pending => PendingIds.Count;

    internal KindCounts Kind(string kind)
    {
        if (!ByKind.TryGetValue(kind, out var counts))
        {
            ByKind[kind] = counts = new KindCounts();
        }

        return counts;
    }

    internal string Summary()
    {
        var text = new StringBuilder();
        text.Append(
            CultureInfo.InvariantCulture,
            $"{Name, -20} total {Total, 4}  passed {Passed, 4}  pending-owner {Pending, 3}  out-of-scope {OutOfScope, 4}  failed {Failures.Count, 3}"
        );
        foreach (var (kind, counts) in ByKind)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"\n    {kind, -12} passed {counts.Passed, 3}  pending-owner {counts.Pending, 3}  out-of-scope {counts.OutOfScope, 3}  failed {counts.Failed, 3}"
            );
        }

        if (PendingIds.Count > 0)
        {
            text.Append("\n    pending-owner ids (marked in the file): ")
                .Append(string.Join(", ", PendingIds));
        }

        return text.ToString();
    }
}

/// <summary>
/// Runs every case of the vector files against the codecs, on both wires. Every case ends in exactly one outcome: passed,
/// pending-owner (the file marks it so; reported with its id, not failed, not run), out-of-scope (a kind
/// these codecs do not implement yet) or failed, so a skipped case can never be mistaken for a passed one.
/// </summary>
internal static class VectorRunner
{
    internal static readonly string[] FILES =
    [
        "ieee.json",
        "decimal.json",
        "json-numbers.json",
        "decimal-arith.json",
        "wire.json",
        "objects.json",
    ];

    internal static FileReport Run(VectorFile file)
    {
        var report = new FileReport(file.Name);
        foreach (var vector in file.Cases)
        {
            report.Total++;
            var counts = report.Kind(vector.Kind);
            var (outcome, failure) = Classify(vector);
            switch (outcome)
            {
                case Outcome.Passed:
                    report.Passed++;
                    report.PassedIds.Add(vector.Id);
                    counts.Passed++;
                    break;
                case Outcome.PendingMarked:
                    report.PendingIds.Add(vector.Id);
                    counts.Pending++;
                    break;
                case Outcome.OutOfScope:
                    report.OutOfScope++;
                    counts.OutOfScope++;
                    break;
                default:
                    report.Failures.Add($"{vector.Id}: {failure}");
                    counts.Failed++;
                    break;
            }
        }

        return report;
    }

    private enum Outcome
    {
        Passed,
        PendingMarked,
        OutOfScope,
        Failed,
    }

    private static (Outcome Outcome, string? Failure) Classify(VectorCase vector)
    {
        if (vector.Status == "pending-owner")
        {
            return (Outcome.PendingMarked, null);
        }

        if (vector.File == "decimal-arith.json")
        {
            return vector.Kind == "decimal128"
                ? Executed(vector, null)
                : (Outcome.OutOfScope, null);
        }

        KindCodec? codec;
        try
        {
            codec = KindCodecs.For(vector.Kind, vector.Slot);
        }
        catch (InvalidOperationException ex)
        {
            return (Outcome.Failed, $"the runner could not build the slot: {ex.Message}");
        }

        if (codec is null)
        {
            return (Outcome.OutOfScope, null);
        }

        return Executed(vector, codec);
    }

    private static (Outcome Outcome, string? Failure) Executed(VectorCase vector, KindCodec? codec)
    {
        try
        {
            var failure = vector.Op is not null
                ? ExecuteArithmetic(vector)
                : ExecuteWire(vector, codec!);
            return failure is null ? (Outcome.Passed, null) : (Outcome.Failed, failure);
        }
        catch (Exception ex)
            when (ex
                    is InvalidOperationException
                        or FormatException
                        or KeyNotFoundException
                        or ArgumentException
                        or OverflowException
            )
        {
            return (Outcome.Failed, $"the runner could not run the case: {ex.Message}");
        }
    }

    private static string? ExecuteWire(VectorCase vector, KindCodec codec)
    {
        switch (vector.Expect)
        {
            case "golden":
                return Golden(vector, codec, vector.Value!.Value, vector.Value!.Value);
            case "write-fold":
                return Golden(vector, codec, vector.Value!.Value, vector.FoldedValue!.Value);
            case "refuse":
                return Refuse(vector, codec);
            case "write-refuse":
                return WriteRefuse(vector, codec);
            default:
                return $"unknown expectation {vector.Expect}";
        }
    }

    /// <summary>write(value) is the bytes and the text; read of them is the read-back value (the value itself, or the fold of it).</summary>
    private static string? Golden(
        VectorCase vector,
        KindCodec codec,
        JsonElement value,
        JsonElement readBack
    )
    {
        var written = codec.ParseValue(value);
        var expected = codec.ParseValue(readBack);
        if (vector.MsgPack is not null)
        {
            var reason = codec.WriteMsgPack(written, out var bytes);
            if (reason != WireReason.None)
            {
                return $"msgpack write refused: {reason.ToCode()}";
            }

            if (KindCodecs.ToHex(bytes) != vector.MsgPack)
            {
                return $"msgpack write gave {KindCodecs.ToHex(bytes)}, expected {vector.MsgPack}";
            }

            reason = codec.ReadMsgPack(System.Convert.FromHexString(vector.MsgPack), out var read);
            if (reason != WireReason.None)
            {
                return $"msgpack read refused the golden: {reason.ToCode()}";
            }

            if (!codec.Same(read!, expected))
            {
                return "msgpack read gave another value";
            }
        }

        if (vector.Json is not null)
        {
            var reason = codec.WriteJson(written, out var text);
            if (reason != WireReason.None)
            {
                return $"json write refused: {reason.ToCode()}";
            }

            if (Encoding.UTF8.GetString(text) != vector.Json)
            {
                return $"json write gave {Encoding.UTF8.GetString(text)}, expected {vector.Json}";
            }

            reason = codec.ReadJson(Encoding.UTF8.GetBytes(vector.Json), out var read);
            if (reason != WireReason.None)
            {
                return $"json read refused the golden: {reason.ToCode()}";
            }

            if (!codec.Same(read!, expected))
            {
                return "json read gave another value";
            }
        }

        return null;
    }

    private static string? Refuse(VectorCase vector, KindCodec codec)
    {
        WireReason reason;
        object? value;
        if (vector.Wire == "msgpack")
        {
            reason = codec.ReadMsgPack(System.Convert.FromHexString(vector.Input!), out value);
        }
        else
        {
            var input = vector.InputHex is not null
                ? System.Convert.FromHexString(vector.InputHex)
                : Encoding.UTF8.GetBytes(vector.Input!);
            reason = codec.ReadJson(input, out value);
        }

        if (reason.ToCode() != vector.Reason)
        {
            return $"{vector.Wire} read gave {reason.ToCode()}, expected {vector.Reason}";
        }

        return value is null ? null : "the refused read still returned a value";
    }

    private static string? WriteRefuse(VectorCase vector, KindCodec codec)
    {
        var value = vector.Value!.Value;
        if (value.TryGetProperty("nanoseconds", out var nanoseconds))
        {
            var refused = WireDuration.TryFromNanoseconds(
                Int128.Parse(nanoseconds.GetString()!, CultureInfo.InvariantCulture),
                out _
            );
            return refused.ToCode() == vector.Reason
                ? null
                : $"duration conversion gave {refused.ToCode()}, expected {vector.Reason}";
        }

        if (WireKindCodecs.WriteOutsideKind(vector.Slot, value) is { } outside)
        {
            return outside.ToCode() == vector.Reason
                ? null
                : $"flags write of an integer outside the kind gave {outside.ToCode()}, expected {vector.Reason}";
        }

        if (vector.Kind == "uri")
        {
            return WriteRefuseUri(vector, codec, value);
        }

        var parsed = codec.ParseValue(value);
        var msgPack = codec.WriteMsgPack(parsed, out _);
        if (msgPack.ToCode() != vector.Reason)
        {
            return $"msgpack write gave {msgPack.ToCode()}, expected {vector.Reason}";
        }

        var json = codec.WriteJson(parsed, out _);
        return json.ToCode() == vector.Reason
            ? null
            : $"json write gave {json.ToCode()}, expected {vector.Reason}";
    }

    /// <summary>
    /// A <c>uri</c> write refusal: the writer's check of the text gives the reason, and so do both writers when
    /// <see cref="Uri"/> holds the text as written. A text that no <see cref="Uri"/> holds cannot reach a writer of this
    /// language, so only the check of the text judges it (<see cref="UriVectors.Unholdable"/>).
    /// </summary>
    private static string? WriteRefuseUri(VectorCase vector, KindCodec codec, JsonElement value)
    {
        var text = WireKindCodecs.ParseString(value);
        var reason = WireUri.Encode(text, new byte[WireUri.STACK_BYTES], out _);
        if (reason.ToCode() != vector.Reason)
        {
            return $"the check of the text gave {reason.ToCode()}, expected {vector.Reason}";
        }

        if (UriVectors.Unholdable(text))
        {
            return null;
        }

        var parsed = codec.ParseValue(value);
        var msgPack = codec.WriteMsgPack(parsed, out _);
        if (msgPack.ToCode() != vector.Reason)
        {
            return $"msgpack write gave {msgPack.ToCode()}, expected {vector.Reason}";
        }

        var json = codec.WriteJson(parsed, out _);
        return json.ToCode() == vector.Reason
            ? null
            : $"json write gave {json.ToCode()}, expected {vector.Reason}";
    }

    private static string? ExecuteArithmetic(VectorCase vector)
    {
        var reason = Arithmetic(vector, out var result, out var comparison);
        if (vector.Expect == "write-refuse")
        {
            return reason.ToCode() == vector.Reason
                ? null
                : $"{vector.Op} gave {reason.ToCode()}, expected {vector.Reason}";
        }

        if (reason != WireReason.None)
        {
            return $"{vector.Op} refused with {reason.ToCode()}";
        }

        var expected = vector.Result!.Value;
        if (vector.Op == "compare")
        {
            return comparison == (int)KindCodec.ParseInt(expected)
                ? null
                : $"compare gave {comparison}";
        }

        DecimalValues.Datum(expected, out var negative, out var coefficient, out var exponent);
        var (gotNegative, gotCoefficient, gotExponent) = result;
        return gotNegative == negative && gotCoefficient == coefficient && gotExponent == exponent
            ? null
            : $"{vector.Op} gave {Describe(result)}, expected {Describe((negative, coefficient, exponent))}";
    }

    private static string Describe((bool Negative, UInt128 Coefficient, int Exponent) datum) =>
        $"{(datum.Negative ? "-" : string.Empty)}{datum.Coefficient}e{datum.Exponent}";

    private static WireReason Arithmetic(
        VectorCase vector,
        out (bool Negative, UInt128 Coefficient, int Exponent) result,
        out int comparison
    )
    {
        result = default;
        comparison = 0;
        var operands = vector.Operands!;
        Decimal128 value;
        WireReason reason;
        switch (vector.Op)
        {
            case "add":
                reason = OtDecimal.AddExact(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    out value
                );
                break;
            case "subtract":
                reason = OtDecimal.SubtractExact(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    out value
                );
                break;
            case "multiply":
                reason = OtDecimal.MultiplyExact(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    out value
                );
                break;
            case "divide":
                reason = OtDecimal.Divide(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    DecimalValues.Decimal128(operands[2]),
                    Mode(vector),
                    out value
                );
                break;
            case "quantize":
                reason = OtDecimal.Quantize(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    Mode(vector),
                    out value
                );
                break;
            case "round":
                reason = OtDecimal.Round(
                    DecimalValues.Decimal128(operands[0]),
                    (int)KindCodec.ParseInt(operands[1]),
                    Mode(vector),
                    out value
                );
                break;
            case "compare":
                return OtDecimal.Compare(
                    DecimalValues.Decimal128(operands[0]),
                    DecimalValues.Decimal128(operands[1]),
                    out comparison
                );
            case "convert":
                return ConvertDatum(vector, operands[0], out result);
            default:
                throw new InvalidOperationException($"unknown operation {vector.Op}");
        }

        return reason == WireReason.None ? Datum(value, out result) : reason;
    }

    private static MidpointRounding Mode(VectorCase vector) =>
        Enum.Parse<MidpointRounding>(vector.Mode!);

    private static WireReason Datum(
        Decimal128 value,
        out (bool Negative, UInt128 Coefficient, int Exponent) datum
    )
    {
        var reason = OtDecimal.GetDatum(
            value,
            out var negative,
            out var coefficient,
            out var exponent
        );
        datum = (negative, coefficient, exponent);
        return reason;
    }

    private static WireReason ConvertDatum(
        VectorCase vector,
        JsonElement operand,
        out (bool Negative, UInt128 Coefficient, int Exponent) result
    )
    {
        result = default;
        Decimal128 value;
        WireReason reason;
        switch ((vector.From, vector.To))
        {
            case ("decimal128", "decimal64"):
                reason = OtDecimal.ToDecimal64(DecimalValues.Decimal128(operand), out var narrow64);
                return reason == WireReason.None
                    ? OtDecimal.GetDatum(
                        narrow64,
                        out result.Negative,
                        out result.Coefficient,
                        out result.Exponent
                    )
                    : reason;
            case ("decimal128", "decimal32"):
                reason = OtDecimal.ToDecimal32(DecimalValues.Decimal128(operand), out var narrow32);
                return reason == WireReason.None
                    ? OtDecimal.GetDatum(
                        narrow32,
                        out result.Negative,
                        out result.Coefficient,
                        out result.Exponent
                    )
                    : reason;
            case ("decimal64", "decimal128"):
                reason = OtDecimal.FromDecimal64(DecimalValues.Decimal64(operand), out value);
                break;
            case ("decimal32", "decimal128"):
                reason = OtDecimal.FromDecimal32(DecimalValues.Decimal32(operand), out value);
                break;
            case ("decimal128", "fixed96"):
                reason = OtDecimal.ToSystemDecimal(
                    DecimalValues.Decimal128(operand),
                    out var fixedValue
                );
                if (reason == WireReason.None)
                {
                    Span<int> parts = stackalloc int[4];
                    _ = decimal.GetBits(fixedValue, parts);
                    var coefficient =
                        ((UInt128)(uint)parts[2] << 64)
                        | ((UInt128)(uint)parts[1] << 32)
                        | (uint)parts[0];
                    result = (parts[3] < 0, coefficient, -((parts[3] >> 16) & 0xff));
                }

                return reason;
            case ("fixed96", "decimal128"):
                DecimalValues.Datum(
                    operand,
                    out var negative,
                    out var datumCoefficient,
                    out var datumExponent
                );
                var fixedDecimal = new decimal(
                    (int)datumCoefficient,
                    (int)(datumCoefficient >> 32),
                    (int)(datumCoefficient >> 64),
                    negative,
                    (byte)-datumExponent
                );
                value = OtDecimal.FromSystemDecimal(fixedDecimal);
                reason = WireReason.None;
                break;
            case ("int128", "decimal128"):
                reason = OtDecimal.FromInt128((Int128)KindCodec.ParseInt(operand), out value);
                break;
            case ("uint64", "decimal128"):
                reason = OtDecimal.FromUInt128((UInt128)KindCodec.ParseInt(operand), out value);
                break;
            default:
                throw new InvalidOperationException(
                    $"unknown conversion {vector.From} to {vector.To}"
                );
        }

        return reason == WireReason.None ? Datum(value, out result) : reason;
    }
}
