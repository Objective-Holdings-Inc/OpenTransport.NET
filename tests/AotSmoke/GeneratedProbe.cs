// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generated;

namespace OpenTransport.AotSmoke;

/// <summary>The generated codecs of <c>AotContracts.cs</c> run in the published binary: no reflection, the typed entry points.</summary>
internal static class GeneratedProbe
{
    internal static void Run(Action<string, bool> check)
    {
        var row = new Row
        {
            Alpha = 7,
            Beta = "x",
            Delta = Half.One,
            Epsilon = 5,
            Gamma = "g",
        };
        var json = new ArrayBufferWriter<byte>();
        var packed = new ArrayBufferWriter<byte>();
        check("generated row write json", RowCodec.Json.Write(row, json) == WireReason.None);
        check(
            "generated row json text",
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"alpha\":7,\"beta\":\"x\",\"delta\":1,\"epsilon\":5,\"gamma\":\"g\"}"
        );
        check(
            "generated row write messagepack",
            RowCodec.MessagePack.Write(row, packed) == WireReason.None
        );
        check(
            "generated row messagepack bytes",
            Convert.ToHexStringLower(packed.WrittenSpan) == "9507a178d5183c0005a167"
        );

        check(
            "generated row json read",
            RowCodec.Json.Read(json.WrittenSpan, out var fromJson) == WireReason.None
                && fromJson == row
        );
        check(
            "generated row messagepack read",
            RowCodec.MessagePack.Read(packed.WrittenSpan, out var fromPacked) == WireReason.None
                && fromPacked == row
        );
        check(
            "generated row unknown member",
            RowCodec.Json.Read(
                "{\"alpha\":7,\"beta\":\"x\",\"delta\":1,\"epsilon\":5,\"gamma\":\"g\",\"zeta\":0}"u8,
                out _
            ) == WireReason.UnknownMember
        );
        check(
            "generated row escaped name",
            RowCodec.Json.Read("{\"\\u0061lpha\":7}"u8, out _) == WireReason.EscapedName
        );
        check(
            "generated row null member",
            RowCodec.Json.Read("{\"alpha\":null}"u8, out _) == WireReason.NullNotAllowed
        );
        check(
            "generated row as an array",
            RowCodec.Json.Read("[7]"u8, out _) == WireReason.WrongType
        );
        check(
            "generated row short array",
            RowCodec.MessagePack.Read(Convert.FromHexString("9401c0d5183c00c0"), out _)
                == WireReason.MissingMember
        );
        check(
            "generated row long array",
            RowCodec.MessagePack.Read(Convert.FromHexString("9601c0d5183c00c0a16700"), out _)
                == WireReason.UnknownMember
        );
        check(
            "generated row trailing bytes",
            RowCodec.MessagePack.Read(Convert.FromHexString("9507a178d5183c0005a167c0"), out _)
                == WireReason.TrailingBytes
        );
        check(
            "generated row null string refused",
            RowCodec.Json.Write(row with { Gamma = null! }, new ArrayBufferWriter<byte>())
                == WireReason.NullNotAllowed
        );

        Solid cube = new Cube { Side = 3 };
        var union = new ArrayBufferWriter<byte>();
        check(
            "generated union json",
            SolidCodec.Json.Write(cube, union) == WireReason.None
                && Encoding.UTF8.GetString(union.WrittenSpan) == "{\"$type\":\"cube\",\"side\":3}"
        );
        union.ResetWrittenCount();
        check(
            "generated union messagepack",
            SolidCodec.MessagePack.Write(cube, union) == WireReason.None
                && Convert.ToHexStringLower(union.WrittenSpan) == "920003"
        );
        check(
            "generated union read",
            SolidCodec.Json.Read(
                "{\"$type\":\"round\",\"label\":null,\"radius\":5}"u8,
                out var round
            ) == WireReason.None
                && round is Round { Radius: 5, Label: null }
        );
        check(
            "generated union tag",
            SolidCodec.Json.Read("{\"$type\":\"cone\",\"side\":3}"u8, out _) == WireReason.UnionTag
        );
        check(
            "generated union first key",
            SolidCodec.Json.Read("{\"side\":3,\"$type\":\"cube\"}"u8, out _) == WireReason.UnionTag
        );
        check(
            "generated union empty",
            SolidCodec.MessagePack.Read(Convert.FromHexString("90"), out _) == WireReason.UnionTag
        );

        var page = new Pager<int> { Total = 2, Items = [1, 2] };
        var pageBytes = new ArrayBufferWriter<byte>();
        check(
            "generated generic messagepack",
            PagerOfInt32Codec.MessagePack.Write(page, pageBytes) == WireReason.None
                && Convert.ToHexStringLower(pageBytes.WrittenSpan) == "93920102c002"
        );
        check(
            "generated generic read",
            PagerOfInt32Codec.MessagePack.Read(pageBytes.WrittenSpan, out var pageRead)
                == WireReason.None
                && pageRead!.Total == 2
                && pageRead.Items.Count == 2
        );
        check(
            "generated generic wrong argument",
            PagerOfStringCodec.MessagePack.Read(pageBytes.WrittenSpan, out _)
                == WireReason.WrongType
        );

        var mood = new ArrayBufferWriter<byte>();
        check(
            "generated enum",
            MoodCodec.Json.Write(Mood.Eager, mood) == WireReason.None
                && Encoding.UTF8.GetString(mood.WrittenSpan) == "5"
        );
        check(
            "generated enum undeclared",
            MoodCodec.Json.Read("3"u8, out _) == WireReason.UndeclaredEnum
        );
        check(
            "generated enum text",
            MoodCodec.Json.Read("\"calm\""u8, out _) == WireReason.WrongType
        );
        check(
            "generated enum write refused",
            MoodCodec.MessagePack.Write((Mood)2, new ArrayBufferWriter<byte>())
                == WireReason.UndeclaredEnum
        );

        var grid = new Grid
        {
            Rows =
            [
                [1, 2],
                [],
            ],
            Named = new Dictionary<string, Solid>
            {
                ["b"] = cube,
                ["a"] = new Round { Radius = 1 },
            },
            Page = new Pager<string> { Total = 1, Items = ["i"] },
            Mood = Mood.Calm,
            Elapsed = TimeSpan.FromSeconds(2),
            Id = new Guid("01020304-0506-0708-090a-0b0c0d0e0f10"),
            ById = new Dictionary<Guid, string>
            {
                [new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff")] = "last",
                [Guid.Empty] = "first",
            },
            Price = System.Numerics.Decimal128.Parse(
                "1250.50",
                System.Globalization.CultureInfo.InvariantCulture
            ),
            Cost = 1250.50m,
            Costs = [decimal.MaxValue, null, 0.0000000000000000000000000001m],
            Home = new Uri("HTTPS://Example.com/a%7e", UriKind.Absolute),
            Mirrors = [new Uri("https://example.com", UriKind.Absolute)],
        };
        foreach (var useJson in new[] { true, false })
        {
            var buffer = new ArrayBufferWriter<byte>();
            var wrote = useJson
                ? GridCodec.Json.Write(grid, buffer)
                : GridCodec.MessagePack.Write(grid, buffer);
            check(
                "generated grid write " + (useJson ? "json" : "messagepack"),
                wrote == WireReason.None
            );
            var read = useJson
                ? GridCodec.Json.Read(buffer.WrittenSpan, out var again)
                : GridCodec.MessagePack.Read(buffer.WrittenSpan, out again);
            check(
                "generated grid read " + (useJson ? "json" : "messagepack"),
                read == WireReason.None
                    && again!.Rows.Count == 2
                    && again.Named["a"] is Round
                    && again.Mood == Mood.Calm
                    && again.Id == grid.Id
                    && again.Elapsed == grid.Elapsed
                    && again.ById.Count == 2
                    && again.ById[Guid.Empty] == "first"
                    && decimal.GetBits(again.Cost).AsSpan().SequenceEqual(decimal.GetBits(1250.50m))
                    && again.Costs.Count == 3
                    && again.Costs[0] == decimal.MaxValue
                    && again.Costs[1] is null
                    && again.Costs[2] == 0.0000000000000000000000000001m
                    && again.Home.OriginalString == "HTTPS://Example.com/a%7e"
                    && again.Mirrors![0].OriginalString == "https://example.com"
            );
            var rewritten = new ArrayBufferWriter<byte>();
            _ = useJson
                ? GridCodec.Json.Write(again!, rewritten)
                : GridCodec.MessagePack.Write(again!, rewritten);
            check(
                "generated grid rewrite " + (useJson ? "json" : "messagepack"),
                rewritten.WrittenSpan.SequenceEqual(buffer.WrittenSpan)
            );
            var mutated = false;
            try
            {
                ((IList<IReadOnlyList<int>>)again!.Rows).Add([]);
                mutated = true;
            }
            catch (NotSupportedException) { }

            check("generated grid is read-only " + (useJson ? "json" : "messagepack"), !mutated);
        }

        check(
            "generated grid duration beyond a TimeSpan",
            GridCodec.Json.Read("{\"elapsed\":9223372036854775807}"u8, out _) != WireReason.None
        );
        var oneSegment = new ReadOnlySequence<byte>(
            Convert.FromHexString("9507a178d5183c0005a167")
        );
        check(
            "generated sequence, one segment",
            RowCodec.MessagePack.Read(oneSegment, out _) == WireReason.None
        );
        var first = new Chunk(Convert.FromHexString("9507a178"));
        var last = first.Append(Convert.FromHexString("d5183c0005a167"));
        var severalSegments = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        check(
            "generated sequence, several segments",
            RowCodec.MessagePack.Read(severalSegments, out var spread) == WireReason.None
                && spread == row
        );
    }

    private sealed class Chunk : ReadOnlySequenceSegment<byte>
    {
        internal Chunk(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Chunk Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Chunk(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
