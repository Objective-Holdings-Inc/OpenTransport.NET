// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.Contracts;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The proof of slice S7: every case of <c>objects.json</c> (295 at spec <c>5d4fdcb</c>, 192 at <c>2d81d3a</c>) runs on both wires against the codecs the S2 generator
/// wrote for the contract types that <c>opentransport-gen</c> generated from <c>objects.catalog.json</c> during this build,
/// and the catalog-driven interpreter, which is the independent oracle, gives the same outcome for every case.
/// </summary>
internal sealed class GeneratedDtoVectorTests
{
    // The file stays open for the life of the test run: its cases hold elements of the parsed document.
    private static readonly Lazy<(string Spec, List<VectorCase> Cases)> _objects = new(() =>
    {
        var spec = SpecLocator.Find();
        var file = VectorFile.Load(spec, "objects.json");
        return (spec, [.. file.Cases]);
    });

    private static readonly Lazy<List<Outcome>> _outcomes = new(RunAll);

    [Test]
    public void GeneratedCodecsPassEveryObjectsVector()
    {
        var cases = _objects.Value.Cases;
        Expect.That(cases.Count == 295, $"objects.json holds {cases.Count} cases, expected 295");
        var outcomes = _outcomes.Value;
        var failed = outcomes.Where(o => o.Failure is not null).ToList();
        foreach (var group in outcomes.GroupBy(o => o.Case.Kind).OrderBy(g => g.Key))
        {
            Console.WriteLine(
                $"generated objects.json {group.Key, -10} passed {group.Count(o => o.Failure is null), 3}  failed {group.Count(o => o.Failure is not null), 3}"
            );
        }

        Console.WriteLine(
            $"generated objects.json total {outcomes.Count} passed {outcomes.Count - failed.Count} failed {failed.Count}"
        );
        Expect.That(
            outcomes.Count == cases.Count,
            "a case was not run: " + outcomes.Count + " of " + cases.Count
        );
        Expect.That(
            failed.Count == 0,
            string.Join("\n", failed.Select(o => o.Case.Id + ": " + o.Failure))
        );
        Expect.That(
            cases.All(c => c.Status != "pending-owner"),
            "a case of objects.json is marked pending-owner"
        );
    }

    [Test]
    public void GeneratedAndInterpretedCodecsAgreeOnEveryCase()
    {
        var disagreements = new List<string>();
        foreach (var outcome in _outcomes.Value)
        {
            var interpreted = Interpreted(outcome.Case);
            if (interpreted != outcome.Observed)
            {
                disagreements.Add(
                    $"{outcome.Case.Id}: generated {outcome.Observed}, interpreted {interpreted}"
                );
            }
        }

        Expect.That(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    [Test]
    public void EveryCaseIsRunByAGeneratedCodec()
    {
        var unrun = _objects
            .Value.Cases.Where(c => GeneratedSlots.For(c.Kind, c.Slot) is null)
            .Select(c => c.Id)
            .ToList();
        Expect.That(unrun.Count == 0, "no generated codec for: " + string.Join(", ", unrun));
    }

    /// <summary>The entry point that takes a sequence reads several segments like one.</summary>
    [Test]
    public void ASequenceOfSeveralSegmentsReadsLikeOneSpan()
    {
        var holder = HolderValue();
        var json = new ArrayBufferWriter<byte>();
        var messagePack = new ArrayBufferWriter<byte>();
        Expect.That(HolderCodec.Json.Write(holder, json) == WireReason.None, "json write");
        Expect.That(
            HolderCodec.MessagePack.Write(holder, messagePack) == WireReason.None,
            "messagepack write"
        );

        var jsonReason = HolderCodec.Json.Read(
            Segments(json.WrittenSpan.ToArray()),
            out var fromJson
        );
        var messagePackReason = HolderCodec.MessagePack.Read(
            Segments(messagePack.WrittenSpan.ToArray()),
            out var fromMessagePack
        );
        Expect.That(jsonReason == WireReason.None, "json sequence read: " + jsonReason.ToCode());
        Expect.That(
            messagePackReason == WireReason.None,
            "messagepack sequence read: " + messagePackReason.ToCode()
        );
        var again = new ArrayBufferWriter<byte>();
        Expect.That(
            HolderCodec.Json.Write(fromJson!, again) == WireReason.None
                && again.WrittenSpan.SequenceEqual(json.WrittenSpan),
            "the JSON sequence read gave another value"
        );
        again.ResetWrittenCount();
        Expect.That(
            HolderCodec.MessagePack.Write(fromMessagePack!, again) == WireReason.None
                && again.WrittenSpan.SequenceEqual(messagePack.WrittenSpan),
            "the MessagePack sequence read gave another value"
        );

        var empty = HolderCodec.Json.Read(ReadOnlySequence<byte>.Empty, out var none);
        Expect.That(
            empty == WireReason.UnderRead && none is null,
            "an empty sequence is under-read"
        );
        var trailing = HolderCodec.MessagePack.Read(
            Segments([.. messagePack.WrittenSpan.ToArray(), 0xc0]),
            out var rest
        );
        Expect.That(
            trailing == WireReason.TrailingBytes && rest is null,
            "a byte after the value is trailing-bytes"
        );
    }

    /// <summary>A value that a generated read returns cannot be changed through the mutable interface of its collection (the owner, 2026-12-01).</summary>
    [Test]
    public void AGeneratedReadHasNoMutableCollection()
    {
        var holder = HolderValue();
        var bytes = new ArrayBufferWriter<byte>();
        _ = HolderCodec.Json.Write(holder, bytes);
        Check(bytes);
        bytes.ResetWrittenCount();
        _ = HolderCodec.MessagePack.Write(holder, bytes);
        Check(bytes);

        void Check(ArrayBufferWriter<byte> written)
        {
            var reason =
                written.WrittenSpan[0] == (byte)'{'
                    ? HolderCodec.Json.Read(written.WrittenSpan, out var read)
                    : HolderCodec.MessagePack.Read(written.WrittenSpan, out read);
            Expect.That(reason == WireReason.None && read is not null, "read: " + reason.ToCode());
            var rows = read!.Rows;
            Expect.That(rows.Count == 2, "two rows");
            Expect.That(
                rows is not List<Flat5> && rows is not Flat5[],
                "rows must be neither a List nor an array"
            );
            var list = (IList<Flat5>)rows;
            Expect.That(list.IsReadOnly, "the list of a generated read is read-only");
            Expect.Throws<NotSupportedException>(() => list.Add(rows[0]));
            Expect.Throws<NotSupportedException>(() => list[0] = rows[1]);
            Expect.Throws<NotSupportedException>(() => list.Clear());
            Expect.Throws<NotSupportedException>(() =>
                ((System.Collections.IList)rows).Add(rows[0])
            );
        }

        var shapes = new Dictionary<string, Shape>
        {
            ["b"] = new Square { Side = 2 },
            ["a"] = new Circle { Label = null, Radius = 1 },
        };
        foreach (var json in new[] { true, false })
        {
            var map = new ArrayBufferWriter<byte>();
            var written = json
                ? MapOfShapeCodec.Json.Write(shapes, map)
                : MapOfShapeCodec.MessagePack.Write(shapes, map);
            Expect.That(written == WireReason.None, "map write");
            var reason = json
                ? MapOfShapeCodec.Json.Read(map.WrittenSpan, out var read)
                : MapOfShapeCodec.MessagePack.Read(map.WrittenSpan, out read);
            Expect.That(reason == WireReason.None && read is not null, "map read");
            Expect.That(read!.Count == 2, "two entries");
            Expect.That(read is not Dictionary<string, Shape>, "the map is a Dictionary");
            var dictionary = (IDictionary<string, Shape>)read;
            Expect.That(dictionary.IsReadOnly, "the map of a generated read is read-only");
            Expect.Throws<NotSupportedException>(() => dictionary.Add("c", read["a"]));
            Expect.Throws<NotSupportedException>(() => dictionary["a"] = read["b"]);
            Expect.Throws<NotSupportedException>(() => dictionary.Remove("a"));
        }
    }

    private static Holder HolderValue() =>
        new()
        {
            Flat = Row(1),
            Leaf = null,
            Rows = [Row(2), Row(3)],
        };

    private static Flat5 Row(int alpha) =>
        new()
        {
            Alpha = alpha,
            Beta = "b" + alpha,
            Delta = (Half)1.5,
            Epsilon = alpha,
            Gamma = "gamma",
        };

    private static ReadOnlySequence<byte> Segments(byte[] bytes)
    {
        if (bytes.Length < 2)
        {
            return new ReadOnlySequence<byte>(bytes);
        }

        Segment? first = null;
        Segment? last = null;
        for (var i = 0; i < bytes.Length; i += 3)
        {
            var part = new Segment(bytes.AsMemory(i, Math.Min(3, bytes.Length - i)));
            if (first is null)
            {
                first = last = part;
            }
            else
            {
                last = last!.Append(part);
            }
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private static List<Outcome> RunAll()
    {
        var outcomes = new List<Outcome>();
        foreach (var vector in _objects.Value.Cases)
        {
            var slot = GeneratedSlots.For(vector.Kind, vector.Slot);
            outcomes.Add(
                slot is null
                    ? new Outcome(vector, "no generated codec", "no generated codec")
                    : Run(vector, slot)
            );
        }

        return outcomes;
    }

    private static Outcome Run(VectorCase vector, GeneratedSlot slot)
    {
        switch (vector.Expect)
        {
            case "golden":
            case "write-fold":
                return Golden(vector, slot);
            case "refuse":
                return Refuse(vector, slot);
            default:
                return WriteRefuse(vector, slot);
        }
    }

    /// <summary>read(bytes) then write gives the bytes again on both wires, and a value read from one wire writes the other.</summary>
    private static Outcome Golden(VectorCase vector, GeneratedSlot slot)
    {
        var observed = new StringBuilder();
        string? failure = null;
        object? fromMessagePack = null;
        object? fromJson = null;
        if (vector.MsgPack is not null)
        {
            var reason = slot.ReadMessagePack(
                Convert.FromHexString(vector.MsgPack),
                out fromMessagePack
            );
            if (reason != WireReason.None)
            {
                failure = "messagepack read refused the golden: " + reason.ToCode();
            }
        }

        if (vector.Json is not null && failure is null)
        {
            var reason = slot.ReadJson(Encoding.UTF8.GetBytes(vector.Json), out fromJson);
            if (reason != WireReason.None)
            {
                failure = "json read refused the golden: " + reason.ToCode();
            }
        }

        var value = fromMessagePack ?? fromJson;
        if (failure is null && value is null && !IsNull(vector))
        {
            failure = "the read gave no value";
        }

        if (failure is null)
        {
            var mp = slot.WriteMessagePack(value, out var mpBytes);
            var js = slot.WriteJson(value, out var jsBytes);
            observed
                .Append("messagepack:")
                .Append(mp == WireReason.None ? Convert.ToHexStringLower(mpBytes) : mp.ToCode())
                .Append(" json:")
                .Append(js == WireReason.None ? Encoding.UTF8.GetString(jsBytes) : js.ToCode());
            if (vector.MsgPack is not null && Convert.ToHexStringLower(mpBytes) != vector.MsgPack)
            {
                failure =
                    $"messagepack write gave {Convert.ToHexStringLower(mpBytes)}, expected {vector.MsgPack}";
            }
            else if (vector.Json is not null && Encoding.UTF8.GetString(jsBytes) != vector.Json)
            {
                failure =
                    $"json write gave {Encoding.UTF8.GetString(jsBytes)}, expected {vector.Json}";
            }
        }

        return new Outcome(vector, observed.ToString(), failure);
    }

    private static bool IsNull(VectorCase vector) =>
        vector.Value is { } value && value.TryGetProperty("null", out _);

    private static Outcome Refuse(VectorCase vector, GeneratedSlot slot)
    {
        WireReason reason;
        object? value;
        if (vector.Wire == "msgpack")
        {
            reason = slot.ReadMessagePack(Convert.FromHexString(vector.Input!), out value);
        }
        else
        {
            var input = vector.InputHex is not null
                ? Convert.FromHexString(vector.InputHex)
                : Encoding.UTF8.GetBytes(vector.Input!);
            reason = slot.ReadJson(input, out value);
        }

        string? failure = null;
        if (reason.ToCode() != vector.Reason)
        {
            failure = $"{vector.Wire} read gave {reason.ToCode()}, expected {vector.Reason}";
        }
        else if (value is not null)
        {
            failure = "the refused read still returned a value";
        }

        return new Outcome(vector, reason.ToCode(), failure);
    }

    private static Outcome WriteRefuse(VectorCase vector, GeneratedSlot slot)
    {
        if (WireKindCodecs.WriteOutsideKind(vector.Slot, vector.Value!.Value) is { } outside)
        {
            // An integer outside the underlying kind (256 into a uint8 flags slot) cannot be held by the C# enum of the
            // contract, so no generated writer can be handed it (point P53): no generated codec runs for this case. The
            // rule is judged by WireEnums.CheckFlags on a wider integer type, which the generated writers call.
            return new Outcome(
                vector,
                $"messagepack:{outside.ToCode()} json:{outside.ToCode()}",
                outside.ToCode() == vector.Reason
                    ? null
                    : $"an integer outside the kind gave {outside.ToCode()}, expected {vector.Reason}"
            );
        }

        var typed = GeneratedSlots.TypedValue(vector);
        var mp = slot.WriteMessagePack(typed, out _);
        var js = slot.WriteJson(typed, out _);
        var observed = $"messagepack:{mp.ToCode()} json:{js.ToCode()}";
        string? failure = null;
        if (mp.ToCode() != vector.Reason)
        {
            failure = $"messagepack write gave {mp.ToCode()}, expected {vector.Reason}";
        }
        else if (js.ToCode() != vector.Reason)
        {
            failure = $"json write gave {js.ToCode()}, expected {vector.Reason}";
        }

        return new Outcome(vector, observed, failure);
    }

    /// <summary>What the catalog-driven interpreter gives for the same case, in the form <see cref="Outcome.Observed"/> uses.</summary>
    private static string Interpreted(VectorCase vector)
    {
        var codec =
            KindCodecs.For(vector.Kind, vector.Slot)
            ?? throw new InvalidOperationException("no interpreter for " + vector.Id);
        switch (vector.Expect)
        {
            case "golden":
            case "write-fold":
                object? value = null;
                var reason = WireReason.None;
                if (vector.MsgPack is not null)
                {
                    reason = codec.ReadMsgPack(Convert.FromHexString(vector.MsgPack), out value);
                }
                else
                {
                    reason = codec.ReadJson(Encoding.UTF8.GetBytes(vector.Json!), out value);
                }

                if (reason != WireReason.None)
                {
                    return "interpreter refused: " + reason.ToCode();
                }

                var mp = codec.WriteMsgPack(value!, out var mpBytes);
                var js = codec.WriteJson(value!, out var jsBytes);
                return "messagepack:"
                    + (mp == WireReason.None ? Convert.ToHexStringLower(mpBytes) : mp.ToCode())
                    + " json:"
                    + (js == WireReason.None ? Encoding.UTF8.GetString(jsBytes) : js.ToCode());
            case "refuse":
                var refused =
                    vector.Wire == "msgpack"
                        ? codec.ReadMsgPack(Convert.FromHexString(vector.Input!), out _)
                        : codec.ReadJson(
                            vector.InputHex is not null
                                ? Convert.FromHexString(vector.InputHex)
                                : Encoding.UTF8.GetBytes(vector.Input!),
                            out _
                        );
                return refused.ToCode();
            default:
                if (
                    WireKindCodecs.WriteOutsideKind(vector.Slot, vector.Value!.Value) is { } outside
                )
                {
                    return $"messagepack:{outside.ToCode()} json:{outside.ToCode()}";
                }

                var parsed = codec.ParseValue(vector.Value!.Value);
                return $"messagepack:{codec.WriteMsgPack(parsed, out _).ToCode()} json:{codec.WriteJson(parsed, out _).ToCode()}";
        }
    }

    private sealed record Outcome(VectorCase Case, string Observed, string? Failure);

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(Segment next)
        {
            next.RunningIndex = RunningIndex + Memory.Length;
            Next = next;
            return next;
        }
    }
}
