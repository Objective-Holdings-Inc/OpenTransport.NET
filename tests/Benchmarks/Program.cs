using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using OpenTransport.Benchmarks;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;

// A scratch measurement, not a gate: nanoseconds and allocated bytes per operation of the object, union and json
// tree primitives on both wires (rows starting with "msgpack" are the MessagePack positional layout), with
// hand-written codecs shaped like the generated code of a later slice (the codecs of the test project, and a
// twenty-member one). Run it in Release:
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
var header = string.Format(
    CultureInfo.InvariantCulture,
    "{0,-40} {1,10} {2,10}",
    "operation",
    "ns/op",
    "bytes/op"
);
Console.WriteLine(header);
Measure(
    "5 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = Flat5Codec.Write(ref w, five);
    }
);
Measure(
    "5 members, read",
    () =>
    {
        var r = new JsonReader(fiveText);
        _ = Flat5Codec.Read(ref r, out _);
    }
);
Measure(
    "20 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = TwentyCodec.Write(ref w, twenty);
    }
);
Measure(
    "20 members, read",
    () =>
    {
        var r = new JsonReader(twentyText);
        _ = TwentyCodec.Read(ref r, out _);
    }
);
Measure(
    "15 int8 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = Wide15Codec.Write(ref w, wide);
    }
);
Measure(
    "15 int8 members, read into instance",
    () =>
    {
        var r = new JsonReader(wideText);
        _ = Wide15Codec.Read(ref r, wide);
    }
);
Measure(
    "union circle, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = FigureCodec.Write(ref w, circle);
    }
);
Measure(
    "union circle, read",
    () =>
    {
        var r = new JsonReader(circleText);
        _ = FigureCodec.Read(ref r, out _);
    }
);
Measure(
    "union square, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = FigureCodec.Write(ref w, square);
    }
);
Measure(
    "union square, read",
    () =>
    {
        var r = new JsonReader(squareText);
        _ = FigureCodec.Read(ref r, out _);
    }
);
Measure(
    "json tree 100 nodes, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new JsonWriter(buffer);
        _ = w.WriteJsonValue(tree);
    }
);
Measure(
    "json tree 100 nodes, read",
    () =>
    {
        var r = new JsonReader(treeText);
        _ = r.ReadJsonValue(out _);
    }
);
Measure(
    "object refused (unknown member)",
    () =>
    {
        var r = new JsonReader(refusedText);
        _ = Flat5Codec.Read(ref r, out _);
    }
);
Measure(
    "msgpack 5 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = Flat5Codec.Write(ref w, five);
    }
);
Measure(
    "msgpack 5 members, read",
    () =>
    {
        var r = new MessagePackReader(fivePacked);
        _ = Flat5Codec.Read(ref r, out _);
    }
);
Measure(
    "msgpack 20 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = TwentyCodec.Write(ref w, twenty);
    }
);
Measure(
    "msgpack 20 members, read",
    () =>
    {
        var r = new MessagePackReader(twentyPacked);
        _ = TwentyCodec.Read(ref r, out _);
    }
);
Measure(
    "msgpack 15 int8 members, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = Wide15Codec.Write(ref w, wide);
    }
);
Measure(
    "msgpack 15 int8 members, read into instance",
    () =>
    {
        var r = new MessagePackReader(widePacked);
        _ = Wide15Codec.Read(ref r, wide);
    }
);
Measure(
    "msgpack union circle, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = FigureCodec.Write(ref w, circle);
    }
);
Measure(
    "msgpack union circle, read",
    () =>
    {
        var r = new MessagePackReader(circlePacked);
        _ = FigureCodec.Read(ref r, out _);
    }
);
Measure(
    "msgpack union square, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = FigureCodec.Write(ref w, square);
    }
);
Measure(
    "msgpack union square, read",
    () =>
    {
        var r = new MessagePackReader(squarePacked);
        _ = FigureCodec.Read(ref r, out _);
    }
);
Measure(
    "msgpack json tree 131 nodes, write",
    () =>
    {
        buffer.ResetWrittenCount();
        var w = new MessagePackWriter(buffer);
        _ = w.WriteJsonValue(tree);
    }
);
Measure(
    "msgpack json tree 131 nodes, read",
    () =>
    {
        var r = new MessagePackReader(treePacked);
        _ = r.ReadJsonValue(out _);
    }
);
Measure(
    "msgpack object refused (extra item)",
    () =>
    {
        var r = new MessagePackReader(refusedPacked);
        _ = Flat5Codec.Read(ref r, out _);
    }
);
return 0;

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

void Measure(string name, Action body)
{
    for (var i = 0; i < Iterations; i++)
    {
        body();
    }

    var best = double.MaxValue;
    var allocated = 0L;
    for (var round = 0; round < Rounds; round++)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < Iterations; i++)
        {
            body();
        }

        clock.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        best = Math.Min(best, clock.Elapsed.TotalNanoseconds / Iterations);
    }

    Console.WriteLine(
        string.Create(
            CultureInfo.InvariantCulture,
            $"{name, -40} {best, 10:F1} {allocated / (double)Iterations, 10:F1}"
        )
    );
}

namespace OpenTransport.Benchmarks
{
    internal delegate WireReason WriteBody(ref JsonWriter writer);

    internal delegate WireReason WritePackedBody(ref MessagePackWriter writer);
}
