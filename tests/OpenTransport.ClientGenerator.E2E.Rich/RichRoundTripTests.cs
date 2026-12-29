// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.E2E.Rich.Contracts;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Generated;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.E2E.Rich;

internal delegate WireReason WriteFn<T>(T value, IBufferWriter<byte> output);

internal delegate WireReason ReadFn<T>(ReadOnlySpan<byte> input, out T? value)
    where T : class;

/// <summary>
/// A value of every type of <c>rich.catalog.json</c>, built through the generated records, goes through the generated
/// codecs on both wires and comes back the same: the second write gives the same bytes, and the record compares equal
/// to the original (a <c>json</c> tree has value equality too).
/// </summary>
internal sealed class RichRoundTripTests
{
    private static void RoundTrip<T>(
        string name,
        T value,
        WriteFn<T> writeJson,
        ReadFn<T> readJson,
        WriteFn<T> writeMessagePack,
        ReadFn<T> readMessagePack,
        bool equal = true
    )
        where T : class
    {
        var json = new ArrayBufferWriter<byte>();
        var messagePack = new ArrayBufferWriter<byte>();
        Expect.That(writeJson(value, json) == WireReason.None, name + ": json write");
        Expect.That(
            writeMessagePack(value, messagePack) == WireReason.None,
            name + ": messagepack write"
        );
        Expect.That(
            readJson(json.WrittenSpan, out var fromJson) == WireReason.None,
            name + ": json read"
        );
        Expect.That(
            readMessagePack(messagePack.WrittenSpan, out var fromMessagePack) == WireReason.None,
            name + ": messagepack read"
        );
        var again = new ArrayBufferWriter<byte>();
        Expect.That(
            writeMessagePack(fromJson!, again) == WireReason.None,
            name + ": write of the JSON read"
        );
        Expect.That(
            again.WrittenSpan.SequenceEqual(messagePack.WrittenSpan),
            name + ": a value read from JSON writes the same MessagePack"
        );
        again.ResetWrittenCount();
        Expect.That(
            writeJson(fromMessagePack!, again) == WireReason.None,
            name + ": write of the MessagePack read"
        );
        Expect.That(
            again.WrittenSpan.SequenceEqual(json.WrittenSpan),
            name + ": a value read from MessagePack writes the same JSON"
        );
        if (equal)
        {
            Expect.That(
                value.Equals(fromJson) && value.Equals(fromMessagePack),
                name + ": the read is not equal to the value"
            );
            Expect.That(
                fromJson!.GetHashCode() == value.GetHashCode()
                    && fromMessagePack!.GetHashCode() == value.GetHashCode(),
                name + ": equal values, equal hash codes"
            );
        }
    }

    [Test]
    public void EveryRecordOfTheCatalogRoundTripsOnBothWires()
    {
        RoundTrip(
            "Everything",
            RichValues.Everything(),
            EverythingCodec.Json.Write,
            EverythingCodec.Json.Read,
            EverythingCodec.MessagePack.Write,
            EverythingCodec.MessagePack.Read
        );
        RoundTrip(
            "Everything without the decimal",
            RichValues.Everything(withDecimal: false),
            EverythingCodec.Json.Write,
            EverythingCodec.Json.Read,
            EverythingCodec.MessagePack.Write,
            EverythingCodec.MessagePack.Read
        );
        RoundTrip(
            "Containers",
            RichValues.Containers(),
            ContainersCodec.Json.Write,
            ContainersCodec.Json.Read,
            ContainersCodec.MessagePack.Write,
            ContainersCodec.MessagePack.Read
        );
        RoundTrip(
            "Ids",
            RichValues.Ids(),
            IdsCodec.Json.Write,
            IdsCodec.Json.Read,
            IdsCodec.MessagePack.Write,
            IdsCodec.MessagePack.Read
        );
        RoundTrip(
            "Moments",
            RichValues.Moments(),
            MomentsCodec.Json.Write,
            MomentsCodec.Json.Read,
            MomentsCodec.MessagePack.Write,
            MomentsCodec.MessagePack.Read
        );
        RoundTrip(
            "Money",
            RichValues.Money(),
            MoneyCodec.Json.Write,
            MoneyCodec.Json.Read,
            MoneyCodec.MessagePack.Write,
            MoneyCodec.MessagePack.Read
        );
        RoundTrip(
            "Sample",
            RichValues.Sample(),
            SampleCodec.Json.Write,
            SampleCodec.Json.Read,
            SampleCodec.MessagePack.Write,
            SampleCodec.MessagePack.Read
        );
        RoundTrip(
            "Letter",
            RichValues.Letter(),
            LetterCodec.Json.Write,
            LetterCodec.Json.Read,
            LetterCodec.MessagePack.Write,
            LetterCodec.MessagePack.Read
        );
        RoundTrip(
            "Tree",
            RichValues.Tree(),
            TreeCodec.Json.Write,
            TreeCodec.Json.Read,
            TreeCodec.MessagePack.Write,
            TreeCodec.MessagePack.Read
        );
        RoundTrip(
            "Uses",
            RichValues.Uses(),
            UsesCodec.Json.Write,
            UsesCodec.Json.Read,
            UsesCodec.MessagePack.Write,
            UsesCodec.MessagePack.Read
        );
        RoundTrip(
            "Box",
            RichValues.Box(),
            BoxCodec.Json.Write,
            BoxCodec.Json.Read,
            BoxCodec.MessagePack.Write,
            BoxCodec.MessagePack.Read
        );
        RoundTrip(
            "Survey",
            RichValues.Survey(),
            SurveyCodec.Json.Write,
            SurveyCodec.Json.Read,
            SurveyCodec.MessagePack.Write,
            SurveyCodec.MessagePack.Read
        );
        RoundTrip(
            "Note",
            new Note
            {
                Author = RichValues.A,
                Level = Level.Normal,
                Text = "hi",
            },
            NoteCodec.Json.Write,
            NoteCodec.Json.Read,
            NoteCodec.MessagePack.Write,
            NoteCodec.MessagePack.Read
        );
        RoundTrip(
            "Tick",
            new Tick { Count = long.MaxValue },
            TickCodec.Json.Write,
            TickCodec.Json.Read,
            TickCodec.MessagePack.Write,
            TickCodec.MessagePack.Read
        );
        RoundTrip(
            "Empty",
            new Empty(),
            EmptyCodec.Json.Write,
            EmptyCodec.Json.Read,
            EmptyCodec.MessagePack.Write,
            EmptyCodec.MessagePack.Read
        );
    }

    [Test]
    public void TheClosedUsesThatOnlyTheCatalogListsHaveCodecsAndRoundTrip()
    {
        // rich.catalog.json lists Chain<string> and Pair<string,uuid> in closedUses: no member names them.
        RoundTrip(
            "Chain<string>",
            new Chain<string>
            {
                Next = new Chain<string> { Next = null, Value = "b" },
                Value = "a",
            },
            ChainOfStringCodec.Json.Write,
            ChainOfStringCodec.Json.Read,
            ChainOfStringCodec.MessagePack.Write,
            ChainOfStringCodec.MessagePack.Read
        );
        RoundTrip(
            "Pair<string,uuid>",
            new Pair<string, Guid> { First = "a", Second = RichValues.A },
            PairOfStringAndUuidCodec.Json.Write,
            PairOfStringAndUuidCodec.Json.Read,
            PairOfStringAndUuidCodec.MessagePack.Write,
            PairOfStringAndUuidCodec.MessagePack.Read
        );
    }

    [Test]
    public void TheUnionsRoundTripThroughTheirBase()
    {
        RoundTrip<Event>(
            "Event started",
            RichValues.Started(),
            EventCodec.Json.Write,
            EventCodec.Json.Read,
            EventCodec.MessagePack.Write,
            EventCodec.MessagePack.Read
        );
        RoundTrip<Event>(
            "Event stopped",
            RichValues.Stopped(),
            EventCodec.Json.Write,
            EventCodec.Json.Read,
            EventCodec.MessagePack.Write,
            EventCodec.MessagePack.Read
        );
        RoundTrip<Shape>(
            "Shape",
            new Circle { Label = null, Radius = 9 },
            ShapeCodec.Json.Write,
            ShapeCodec.Json.Read,
            ShapeCodec.MessagePack.Write,
            ShapeCodec.MessagePack.Read
        );
        RoundTrip<SurveyOutput>(
            "SurveyOutput survey",
            RichValues.Survey(),
            SurveyOutputCodec.Json.Write,
            SurveyOutputCodec.Json.Read,
            SurveyOutputCodec.MessagePack.Write,
            SurveyOutputCodec.MessagePack.Read
        );
        RoundTrip<SurveyOutput>(
            "SurveyOutput deleted",
            new SurveyDeleted { Id = RichValues.B },
            SurveyOutputCodec.Json.Write,
            SurveyOutputCodec.Json.Read,
            SurveyOutputCodec.MessagePack.Write,
            SurveyOutputCodec.MessagePack.Read
        );
        RoundTrip<SurveyInput>(
            "SurveyInput patch",
            new SurveyPatch { Status = null, Title = "new" },
            SurveyInputCodec.Json.Write,
            SurveyInputCodec.Json.Read,
            SurveyInputCodec.MessagePack.Write,
            SurveyInputCodec.MessagePack.Read
        );
        RoundTrip<SurveyInput>(
            "SurveyInput delete",
            new SurveyDelete(),
            SurveyInputCodec.Json.Write,
            SurveyInputCodec.Json.Read,
            SurveyInputCodec.MessagePack.Write,
            SurveyInputCodec.MessagePack.Read
        );
    }

    [Test]
    public void AUnionWithMembersWritesItsMembersBeforeThoseOfTheCase()
    {
        var json = new ArrayBufferWriter<byte>();
        Expect.That(EventCodec.Json.Write(RichValues.Started(), json) == WireReason.None, "write");
        Expect.That(
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"$type\":\"started\",\"source\":\"00000000-0000-4000-8000-00000000000a\",\"at\":\"2026-12-01T12:00:00.000000Z\",\"plan\":\"p\"}",
            Encoding.UTF8.GetString(json.WrittenSpan)
        );
    }

    [Test]
    public void ARecordWhoseParentIsAGenericWritesTheParentsMembersFirst()
    {
        var json = new ArrayBufferWriter<byte>();
        Expect.That(LetterCodec.Json.Write(RichValues.Letter(), json) == WireReason.None, "write");
        Expect.That(
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"payload\":\"dear\",\"subject\":\"hello\"}",
            Encoding.UTF8.GetString(json.WrittenSpan)
        );
    }

    [Test]
    public void AThreeLevelHierarchyWritesTheMembersInTheOrderOfTheCatalog()
    {
        var json = new ArrayBufferWriter<byte>();
        Expect.That(SampleCodec.Json.Write(RichValues.Sample(), json) == WireReason.None, "write");
        Expect.That(
            Encoding.UTF8.GetString(json.WrittenSpan)
                == "{\"id\":\"00000000-0000-4000-8000-00000000000a\",\"kind\":\"sample\",\"createdAt\":\"2026-12-01T12:00:00.000000Z\",\"zoom\":4,\"note\":null,\"title\":\"t\"}",
            Encoding.UTF8.GetString(json.WrittenSpan)
        );
    }

    [Test]
    public void TheEnumsOfTheCatalogKeepTheirSixtyFourBitValues()
    {
        Expect.That(
            Enum.GetValues<Edge>()
                .Select(e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture))
                .Order()
                .SequenceEqual([9007199254740992L, 9007199254740993L]),
            "two values one double apart"
        );
        Expect.That(
            Enum.GetValues<Mask64>()
                .Select(e => Convert.ToUInt64(e, System.Globalization.CultureInfo.InvariantCulture))
                .Order()
                .SequenceEqual([1UL, 9223372036854775808UL, ulong.MaxValue]),
            "the 64-bit mask"
        );
        Expect.That(
            typeof(Mask64).IsDefined(typeof(FlagsAttribute), false)
                && typeof(Permission).IsDefined(typeof(FlagsAttribute), false),
            "flags enums carry [Flags]"
        );
        Expect.That(
            !typeof(Level).IsDefined(typeof(FlagsAttribute), false),
            "an enum is no flags type"
        );
        var mask = new ArrayBufferWriter<byte>();
        Expect.That(
            Mask64Codec.MessagePack.Write(Mask64.All, mask) == WireReason.None,
            "write the mask"
        );
        Expect.That(
            Mask64Codec.MessagePack.Read(mask.WrittenSpan, out var read) == WireReason.None
                && read == Mask64.All,
            "read the mask"
        );
        var edge = new ArrayBufferWriter<byte>();
        Expect.That(EdgeCodec.Json.Write(Edge.Above, edge) == WireReason.None, "write the edge");
        Expect.That(
            Encoding.UTF8.GetString(edge.WrittenSpan) == "9007199254740993",
            Encoding.UTF8.GetString(edge.WrittenSpan)
        );
    }

    [Test]
    public void EveryContractTypeIsSealedOrAbstractAndHasNoPublicSetter()
    {
        var types = typeof(Sample)
            .Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(Sample).Namespace && !t.IsEnum && t.IsClass)
            .ToList();
        Expect.That(types.Count >= 30, "the generated types: " + types.Count);
        foreach (var type in types)
        {
            Expect.That(
                type.IsSealed || type.IsAbstract,
                type.Name + " is neither sealed nor abstract"
            );
            Expect.That(
                type.GetFields(
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                ).Length == 0,
                type.Name + " has a public field"
            );
            foreach (
                var property in type.GetProperties(
                    System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.DeclaredOnly
                )
            )
            {
                var setter = property.SetMethod;
                Expect.That(
                    setter is null
                        || (
                            setter
                                .ReturnParameter.GetRequiredCustomModifiers()
                                .Any(m => m.Name == "IsExternalInit")
                        ),
                    type.Name + "." + property.Name + " has a setter that is not init-only"
                );
            }
        }
    }

    [Test]
    public void AReadValueCannotBeChangedThroughTheMutableInterfaceOfItsCollections()
    {
        var bytes = new ArrayBufferWriter<byte>();
        Expect.That(
            ContainersCodec.MessagePack.Write(RichValues.Containers(), bytes) == WireReason.None,
            "write"
        );
        Expect.That(
            ContainersCodec.MessagePack.Read(bytes.WrittenSpan, out var read) == WireReason.None,
            "read"
        );
        Expect.That(
            read!.Names is not List<string> && read.Names is not string[],
            "a read list is neither a List nor an array"
        );
        Expect.Throws<NotSupportedException>(() => ((IList<string>)read.Names).Add("x"));
        Expect.Throws<NotSupportedException>(() => ((IList<string>)read.Names)[0] = "x");
        Expect.That(
            read.Labels is not Dictionary<string, string>,
            "a read map is not a Dictionary"
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<string, string>)read.Labels).Add("k", "v")
        );
        Expect.Throws<NotSupportedException>(() =>
            ((IDictionary<Guid, string>)read.Owners).Remove(RichValues.A)
        );
    }

    /// <summary>OT-WIRE-420: a generated record compares a uri by its text, as the spec says, and not by the equality of <c>System.Uri</c>.</summary>
    [Test]
    public void AGeneratedRecordComparesAUriByItsText()
    {
        var shouted = RichValues.Everything() with
        {
            UriValue = new Uri("HTTPS://EXAMPLE.com/", UriKind.Absolute),
        };
        var plain = RichValues.Everything() with
        {
            UriValue = new Uri("https://example.com/", UriKind.Absolute),
        };
        Expect.That(shouted.UriValue.Equals(plain.UriValue), "System.Uri calls the two equal");
        Expect.That(shouted != plain, "the record does not: the texts differ");
        Expect.That(
            shouted
                == RichValues.Everything() with
                {
                    UriValue = new Uri("HTTPS://EXAMPLE.com/", UriKind.Absolute),
                },
            "equal texts are equal values"
        );
        Expect.That(
            shouted.GetHashCode()
                == (
                    RichValues.Everything() with
                    {
                        UriValue = new Uri("HTTPS://EXAMPLE.com/", UriKind.Absolute),
                    }
                ).GetHashCode(),
            "equal values hash alike"
        );
        var listed = RichValues.Everything() with
        {
            UriList =
            [
                new Uri("HTTP://EXAMPLE.com/a%7E", UriKind.Absolute),
                new Uri("ab://b", UriKind.Absolute),
            ],
        };
        Expect.That(
            listed != RichValues.Everything(),
            "a uri in a list is compared by its text too"
        );
    }
}
