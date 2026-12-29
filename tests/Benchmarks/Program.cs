// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using OpenTransport.Benchmarks;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests.HandWritten;
using Generated = OpenTransport.Benchmarks.Contracts;

// A scratch measurement, not a gate: nanoseconds and allocated bytes per operation of the object, union and json
// tree paths on both wires (rows starting with "msgpack" are the MessagePack positional layout). Each row runs the
// hand-written codec of slice S1c (before) and the codec the generator writes for the same shape (after) in
// alternation, and prints the best of the rounds for each. Run it in Release:
//   dotnet build tests/Benchmarks -c Release && tests/Benchmarks/bin/Release/net11.0/Benchmarks
const int Rounds = 5;
const int Iterations = 200_000;

var buffer = new ArrayBufferWriter<byte>(1 << 16);
var five = new Flat5(7, "x", Half.One, 5, "g");
var twenty = Twenty.Sample();
var wide = new Wide15();
for (var i = 0; i < 15; i++)
{
    wide.Values[i] = (sbyte)((i * 7) - 50);
}

var circle = new Circle("c", 5);
var square = new Square(3);
var tree = TreeBuilder.Build();

var fiveG = new Generated.FiveMembers
{
    Alpha = 7,
    Beta = "x",
    Delta = Half.One,
    Epsilon = 5,
    Gamma = "g",
};
var twentyG = new Generated.TwentyMembers
{
    I0 = twenty.Ints[0],
    I1 = twenty.Ints[1],
    I2 = twenty.Ints[2],
    I3 = twenty.Ints[3],
    I4 = twenty.Ints[4],
    I5 = twenty.Ints[5],
    I6 = twenty.Ints[6],
    I7 = twenty.Ints[7],
    I8 = twenty.Ints[8],
    I9 = twenty.Ints[9],
    N0 = twenty.Nullables[0],
    N1 = twenty.Nullables[1],
    N2 = twenty.Nullables[2],
    N3 = twenty.Nullables[3],
    S0 = twenty.Strings[0],
    S1 = twenty.Strings[1],
    S2 = twenty.Strings[2],
    S3 = twenty.Strings[3],
    S4 = twenty.Strings[4],
    S5 = twenty.Strings[5],
};
var wideG = new Generated.FifteenMembers
{
    M00 = wide.Values[0],
    M01 = wide.Values[1],
    M02 = wide.Values[2],
    M03 = wide.Values[3],
    M04 = wide.Values[4],
    M05 = wide.Values[5],
    M06 = wide.Values[6],
    M07 = wide.Values[7],
    M08 = wide.Values[8],
    M09 = wide.Values[9],
    M10 = wide.Values[10],
    M11 = wide.Values[11],
    M12 = wide.Values[12],
    M13 = wide.Values[13],
    M14 = wide.Values[14],
};
Generated.Solid discG = new Generated.Circle { Label = "c", Radius = 5 };
Generated.Solid blockG = new Generated.Square { Side = 3 };

var fiveText = Write((ref JsonWriter w) => Flat5Codec.Write(ref w, five));
var twentyText = Write((ref JsonWriter w) => TwentyCodec.Write(ref w, twenty));
var wideText = Write((ref JsonWriter w) => Wide15Codec.Write(ref w, wide));
var circleText = Write((ref JsonWriter w) => FigureCodec.Write(ref w, circle));
var squareText = Write((ref JsonWriter w) => FigureCodec.Write(ref w, square));
var treeText = Write((ref JsonWriter w) => w.WriteJsonValue(tree));
var refusedText = fiveText[..^1].Concat(",\"zeta\":0}"u8.ToArray()).ToArray();
var fivePacked = WritePacked((ref MessagePackWriter w) => Flat5Codec.Write(ref w, five));
var twentyPacked = WritePacked((ref MessagePackWriter w) => TwentyCodec.Write(ref w, twenty));
var widePacked = WritePacked((ref MessagePackWriter w) => Wide15Codec.Write(ref w, wide));
var circlePacked = WritePacked((ref MessagePackWriter w) => FigureCodec.Write(ref w, circle));
var squarePacked = WritePacked((ref MessagePackWriter w) => FigureCodec.Write(ref w, square));
var treePacked = WritePacked((ref MessagePackWriter w) => w.WriteJsonValue(tree));
byte[] refusedPacked = [(byte)(fivePacked[0] + 1), .. fivePacked[1..], 0x00];

Console.WriteLine(
    $"json bytes: five {fiveText.Length}, twenty {twentyText.Length}, wide15 {wideText.Length}, circle {circleText.Length}, tree {treeText.Length} ({TreeBuilder.Count(tree)} nodes)"
);
Console.WriteLine(
    $"msgpack bytes: five {fivePacked.Length}, twenty {twentyPacked.Length}, wide15 {widePacked.Length}, circle {circlePacked.Length}, tree {treePacked.Length}"
);
Console.WriteLine(
    string.Format(
        CultureInfo.InvariantCulture,
        "{0,-44} {1,9} {2,9} {3,9} {4,9}",
        "operation",
        "before ns",
        "after ns",
        "before B",
        "after B"
    )
);

// the generated codecs must agree with the hand-written ones on the bytes before anything is timed
Same("five json", fiveText, b => FiveMembersCodec.Json.Write(fiveG, b));
Same("twenty json", twentyText, b => TwentyMembersCodec.Json.Write(twentyG, b));
Same("wide json", wideText, b => FifteenMembersCodec.Json.Write(wideG, b));
Same("circle json", circleText, b => SolidCodec.Json.Write(discG, b));
Same("square json", squareText, b => SolidCodec.Json.Write(blockG, b));
Same("five msgpack", fivePacked, b => FiveMembersCodec.MessagePack.Write(fiveG, b));
Same("twenty msgpack", twentyPacked, b => TwentyMembersCodec.MessagePack.Write(twentyG, b));
Same("wide msgpack", widePacked, b => FifteenMembersCodec.MessagePack.Write(wideG, b));
Same("circle msgpack", circlePacked, b => SolidCodec.MessagePack.Write(discG, b));
Same("square msgpack", squarePacked, b => SolidCodec.MessagePack.Write(blockG, b));

Row(
    "5 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = Flat5Codec.Write(ref w, five);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = FiveMembersCodec.Json.Write(fiveG, buffer);
    }
);
Row(
    "5 members, read",
    () =>
    {
        var r = new JsonReader(fiveText);
        _ = Flat5Codec.Read(ref r, out _);
    },
    () => _ = FiveMembersCodec.Json.Read(fiveText, out _)
);
Row(
    "20 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = TwentyCodec.Write(ref w, twenty);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = TwentyMembersCodec.Json.Write(twentyG, buffer);
    }
);
Row(
    "20 members, read",
    () =>
    {
        var r = new JsonReader(twentyText);
        _ = TwentyCodec.Read(ref r, out _);
    },
    () => _ = TwentyMembersCodec.Json.Read(twentyText, out _)
);
Row(
    "15 int8 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = Wide15Codec.Write(ref w, wide);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = FifteenMembersCodec.Json.Write(wideG, buffer);
    }
);
Row(
    "15 int8 members, read (after: a new record)",
    () =>
    {
        var r = new JsonReader(wideText);
        _ = Wide15Codec.Read(ref r, wide);
    },
    () => _ = FifteenMembersCodec.Json.Read(wideText, out _)
);
Row(
    "union circle, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = FigureCodec.Write(ref w, circle);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = SolidCodec.Json.Write(discG, buffer);
    }
);
Row(
    "union circle, read",
    () =>
    {
        var r = new JsonReader(circleText);
        _ = FigureCodec.Read(ref r, out _);
    },
    () => _ = SolidCodec.Json.Read(circleText, out _)
);
Row(
    "union square, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = FigureCodec.Write(ref w, square);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = SolidCodec.Json.Write(blockG, buffer);
    }
);
Row(
    "union square, read",
    () =>
    {
        var r = new JsonReader(squareText);
        _ = FigureCodec.Read(ref r, out _);
    },
    () => _ = SolidCodec.Json.Read(squareText, out _)
);
Row(
    "json tree 131 nodes, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = w.WriteJsonValue(tree);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = JsonCodec.Json.Write(tree, buffer);
    }
);
Row(
    "json tree 131 nodes, read",
    () =>
    {
        var r = new JsonReader(treeText);
        _ = r.ReadJsonValue(out _);
    },
    () => _ = JsonCodec.Json.Read(treeText, out _)
);
Row(
    "object refused (unknown member)",
    () =>
    {
        var r = new JsonReader(refusedText);
        _ = Flat5Codec.Read(ref r, out _);
    },
    () => _ = FiveMembersCodec.Json.Read(refusedText, out _)
);
Row(
    "msgpack 5 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = Flat5Codec.Write(ref w, five);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = FiveMembersCodec.MessagePack.Write(fiveG, buffer);
    }
);
Row(
    "msgpack 5 members, read",
    () =>
    {
        var r = new MessagePackReader(fivePacked);
        _ = Flat5Codec.Read(ref r, out _);
    },
    () => _ = FiveMembersCodec.MessagePack.Read(fivePacked, out _)
);
Row(
    "msgpack 20 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = TwentyCodec.Write(ref w, twenty);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = TwentyMembersCodec.MessagePack.Write(twentyG, buffer);
    }
);
Row(
    "msgpack 20 members, read",
    () =>
    {
        var r = new MessagePackReader(twentyPacked);
        _ = TwentyCodec.Read(ref r, out _);
    },
    () => _ = TwentyMembersCodec.MessagePack.Read(twentyPacked, out _)
);
Row(
    "msgpack 15 int8 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = Wide15Codec.Write(ref w, wide);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = FifteenMembersCodec.MessagePack.Write(wideG, buffer);
    }
);
Row(
    "msgpack 15 int8 members, read (after: new)",
    () =>
    {
        var r = new MessagePackReader(widePacked);
        _ = Wide15Codec.Read(ref r, wide);
    },
    () => _ = FifteenMembersCodec.MessagePack.Read(widePacked, out _)
);
Row(
    "msgpack union circle, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = FigureCodec.Write(ref w, circle);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = SolidCodec.MessagePack.Write(discG, buffer);
    }
);
Row(
    "msgpack union circle, read",
    () =>
    {
        var r = new MessagePackReader(circlePacked);
        _ = FigureCodec.Read(ref r, out _);
    },
    () => _ = SolidCodec.MessagePack.Read(circlePacked, out _)
);
Row(
    "msgpack union square, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = FigureCodec.Write(ref w, square);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = SolidCodec.MessagePack.Write(blockG, buffer);
    }
);
Row(
    "msgpack union square, read",
    () =>
    {
        var r = new MessagePackReader(squarePacked);
        _ = FigureCodec.Read(ref r, out _);
    },
    () => _ = SolidCodec.MessagePack.Read(squarePacked, out _)
);
Row(
    "msgpack json tree 131 nodes, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = w.WriteJsonValue(tree);
    },
    () =>
    {
        buffer.ResetWrittenCount();
        _ = JsonCodec.MessagePack.Write(tree, buffer);
    }
);
Row(
    "msgpack json tree 131 nodes, read",
    () =>
    {
        var r = new MessagePackReader(treePacked);
        _ = r.ReadJsonValue(out _);
    },
    () => _ = JsonCodec.MessagePack.Read(treePacked, out _)
);
Row(
    "msgpack object refused (extra item)",
    () =>
    {
        var r = new MessagePackReader(refusedPacked);
        _ = Flat5Codec.Read(ref r, out _);
    },
    () => _ = FiveMembersCodec.MessagePack.Read(refusedPacked, out _)
);
return 0;

void Same(string name, byte[] expected, Func<ArrayBufferWriter<byte>, WireReason> write)
{
    var output = new ArrayBufferWriter<byte>();
    if (write(output) != WireReason.None || !output.WrittenSpan.SequenceEqual(expected))
    {
        throw new InvalidOperationException(
            $"the generated codec writes other bytes than the hand-written one for {name}"
        );
    }
}

byte[] Write(WriteBody body)
{
    var output = new ArrayBufferWriter<byte>();
    var writer = new JsonWriter(output);
    _ = body(ref writer);
    return output.WrittenSpan.ToArray();
}

byte[] WritePacked(WritePackedBody body)
{
    var output = new ArrayBufferWriter<byte>();
    var writer = new MessagePackWriter(output);
    _ = body(ref writer);
    return output.WrittenSpan.ToArray();
}

void Row(string name, Action before, Action after)
{
    for (var i = 0; i < Iterations; i++)
    {
        before();
        after();
    }

    var (beforeNs, beforeBytes) = (double.MaxValue, 0L);
    var (afterNs, afterBytes) = (double.MaxValue, 0L);
    for (var round = 0; round < Rounds; round++)
    {
        var (ns, bytes) = Time(before);
        (beforeNs, beforeBytes) = (Math.Min(beforeNs, ns), bytes);
        (ns, bytes) = Time(after);
        (afterNs, afterBytes) = (Math.Min(afterNs, ns), bytes);
    }

    Console.WriteLine(
        string.Create(
            CultureInfo.InvariantCulture,
            $"{name, -44} {beforeNs, 9:F1} {afterNs, 9:F1} {beforeBytes / (double)Iterations, 9:F1} {afterBytes / (double)Iterations, 9:F1}"
        )
    );
}

(double Nanoseconds, long Bytes) Time(Action body)
{
    var before = GC.GetAllocatedBytesForCurrentThread();
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < Iterations; i++)
    {
        body();
    }

    clock.Stop();
    return (
        clock.Elapsed.TotalNanoseconds / Iterations,
        GC.GetAllocatedBytesForCurrentThread() - before
    );
}

namespace OpenTransport.Benchmarks
{
    internal delegate WireReason WriteBody(ref JsonWriter writer);

    internal delegate WireReason WritePackedBody(ref MessagePackWriter writer);
}
