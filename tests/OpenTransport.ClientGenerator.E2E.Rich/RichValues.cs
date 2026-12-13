// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using OpenTransport.ClientGenerator.E2E.Rich.Contracts;
using OpenTransport.Serialization;

namespace OpenTransport.ClientGenerator.E2E.Rich;

/// <summary>One value of each type of <c>rich.catalog.json</c>, built through the generated records.</summary>
internal static class RichValues
{
    internal static readonly Guid A = new("00000000-0000-4000-8000-00000000000a");
    internal static readonly Guid B = new("00000000-0000-4000-8000-00000000000b");
    internal static readonly Guid C = new("ffffffff-0000-4000-8000-00000000000c");

    internal static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    internal static Everything Everything(bool withDecimal = true) =>
        new()
        {
            Binary128Value = (Binary128)1.5,
            Binary16Value = (Half)1.5,
            Binary32Value = 1.25f,
            Binary64Value = 0.1,
            BooleanValue = true,
            BytesValue = [1, 2, 3],
            DateValue = new DateOnly(2026, 12, 1),
            DatetimeValue = Noon,
            Decimal128Value = Decimal128.Parse("1.50", CultureInfo.InvariantCulture),
            Decimal32Value = Decimal32.Parse("0.25", CultureInfo.InvariantCulture),
            Decimal64Value = Decimal64.Parse("12345.678", CultureInfo.InvariantCulture),
            DurationValue = TimeSpan.FromMilliseconds(1500),
            Int128Value = Int128.MinValue,
            Int16Value = -2,
            Int32Value = int.MaxValue,
            Int64Value = long.MinValue,
            Int8Value = -3,
            JsonList = [JsonNode.FromInteger(1), JsonNode.Null, JsonNode.FromString("x")],
            JsonValue = JsonNode.FromBoolean(true),
            NullableDecimal = withDecimal
                ? Decimal128.Parse("-0.5", CultureInfo.InvariantCulture)
                : null,
            StringValue = "héllo \"quoted\"",
            TimeValue = new TimeOnly(10, 30, 15),
            Uint128Value = UInt128.MaxValue,
            Uint16Value = 65535,
            Uint32Value = uint.MaxValue,
            Uint64Value = ulong.MaxValue,
            Uint8Value = 255,
            UriList =
            [
                new Uri("HTTP://EXAMPLE.com/a%7e", UriKind.Absolute),
                new Uri("ab://b", UriKind.Absolute),
            ],
            UriValue = new Uri("https://example.com", UriKind.Absolute),
            UuidValue = A,
        };

    internal static Containers Containers() =>
        new()
        {
            Blobs = new Dictionary<string, byte[]> { ["a"] = [1], ["b"] = [] },
            Grid =
            [
                [1, 2],
                [3],
                [],
            ],
            Items = [1, null, 3],
            Labels = new Dictionary<string, string> { ["x"] = "y" },
            MaybeLabels = null,
            MaybeNames = ["n"],
            Names = ["a", "b"],
            Nested = new Dictionary<string, IReadOnlyDictionary<string, long>>
            {
                ["o"] = new Dictionary<string, long> { ["i"] = 7 },
            },
            Owners = new Dictionary<Guid, string> { [C] = "c", [A] = "a" },
            Payload = new Dictionary<string, JsonNode> { ["k"] = JsonNode.FromInteger(5) },
            TagsById = new Dictionary<Guid, IReadOnlyList<Guid>> { [B] = [A, C] },
        };

    internal static Ids Ids() =>
        new()
        {
            ById = new Dictionary<Guid, Everything> { [A] = Everything(withDecimal: false) },
            Many = [A, B],
            ManyMaybe = [A, null],
            Maybe = null,
            Pairs = new Dictionary<Guid, Guid> { [A] = B },
            Rows = [new Dictionary<Guid, string> { [A] = "r" }],
            Single = C,
        };

    internal static Moments Moments() =>
        new()
        {
            At = Noon,
            Clock = new TimeOnly(1, 2, 3),
            Day = new DateOnly(2026, 1, 31),
            Days = new Dictionary<string, DateOnly> { ["d"] = new DateOnly(2026, 2, 1) },
            MaybeAt = Noon.AddHours(1),
            Span = TimeSpan.FromSeconds(90),
            Spans = [TimeSpan.Zero, TimeSpan.FromMicroseconds(5)],
        };

    internal static Money Money() =>
        new()
        {
            Amount = Decimal128.Parse("100.00", CultureInfo.InvariantCulture),
            Amounts = [Decimal128.Parse("1", CultureInfo.InvariantCulture)],
            Fee = Decimal32.Parse("0.01", CultureInfo.InvariantCulture),
            MaybeAmount = null,
            Rate = Decimal64.Parse("0.0725", CultureInfo.InvariantCulture),
            Ratio = 0.5,
        };

    internal static Sample Sample() =>
        new()
        {
            CreatedAt = Noon,
            Id = A,
            Kind = "sample",
            Note = null,
            Title = "t",
            Zoom = 4,
        };

    internal static Started Started() =>
        new()
        {
            At = Noon,
            Plan = "p",
            Source = A,
        };

    internal static Stopped Stopped() =>
        new()
        {
            At = Noon,
            Reason = null,
            Source = B,
        };

    internal static Letter Letter() => new() { Payload = "dear", Subject = "hello" };

    internal static Tree Tree() =>
        new()
        {
            Children = new Page<Tree>
            {
                Items =
                [
                    new Tree
                    {
                        Children = new Page<Tree>
                        {
                            Items = [],
                            Next = null,
                            Total = 0,
                        },
                        Label = "leaf",
                    },
                ],
                Next = "n",
                Total = 1,
            },
            Label = "root",
        };

    internal static Uses Uses() =>
        new()
        {
            Amounts = new Dictionary<Guid, Decimal128>
            {
                [A] = Decimal128.Parse("2.5", CultureInfo.InvariantCulture),
            },
            Chain = new Chain<int>
            {
                Next = new Chain<int> { Next = null, Value = 2 },
                Value = 1,
            },
            Clocks = [new TimeOnly(0, 0, 1)],
            Events = [Started(), Stopped()],
            Letters = [Letter()],
            Levels = [Level.Low, Level.High],
            Mask = Mask64.All,
            MaybeClock = null,
            MaybeDay = new DateOnly(2026, 12, 2),
            MaybeSpan = null,
            Permissions = [Permission.Read | Permission.Write, Permission.None],
            Prices = new Page<Decimal128>
            {
                Items = [Decimal128.Parse("9.99", CultureInfo.InvariantCulture)],
                Next = null,
                Total = 1,
            },
            Shapes = new Dictionary<string, Shape>
            {
                ["c"] = new Circle { Label = "l", Radius = 2 },
                ["s"] = new Square { Side = 3 },
            },
            Spans = new Dictionary<Guid, TimeSpan> { [B] = TimeSpan.FromHours(1) },
            Trees = [Tree()],
        };

    internal static Box Box() =>
        new()
        {
            MaybeValue = new Page<Sample>
            {
                Items = [Sample()],
                Next = null,
                Total = 1,
            },
            Nested = new Page<IdList>
            {
                Items = [new IdList { Ids = [A, B] }, new IdList { Ids = [] }],
                Next = "more",
                Total = 2,
            },
            Numbers = new Page<int>
            {
                Items = [1, 2, 3],
                Next = null,
                Total = 3,
            },
            Page = new Page<Sample>
            {
                Items = [],
                Next = null,
                Total = 0,
            },
            Pairs =
            [
                new Pair<string, int?> { First = "a", Second = null },
                new Pair<string, int?> { First = "b", Second = 2 },
            ],
        };

    internal static Survey Survey() =>
        new()
        {
            CreatedAt = Noon,
            Id = A,
            Owner = null,
            Shape = new Square { Side = 1 },
            Status = SurveyStatus.Active,
            Tags = ["t"],
            Title = "survey",
        };
}
