// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The catalog the writer emits for the C# mirror of the object-vector fixture, against the spec's catalog of it.</summary>
internal sealed class CatalogWriterTests
{
    private const string FIXTURE_ROOTS = """


        internal abstract class FixtureRoots
        {
            [global::OpenTransport.Serialization.Generated.WireRoots]
            public abstract void Of(Page<int> a, Page<string> b, Page<Flat5> c);
        }
        """;

    private static string FixtureSource() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FixtureContracts.cs.txt"))
        + FIXTURE_ROOTS;

    /// <summary>The catalog text of the mirror contracts, as the generator emits it into <c>OpenTransportCatalog.Json</c>.</summary>
    internal static string FixtureCatalog()
    {
        var run = Harness.GenerateRaw(
            FixtureSource(),
            buildProperties: Harness.CatalogProperties("Fixture of the object vectors", "1.0")
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0
                && run.Output.GetDiagnostics()
                    .All(d => d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
            string.Join("\n", run.Output.GetDiagnostics().Select(d => d.ToString()))
        );
        return Extract(run);
    }

    /// <summary>The value of the generated constant, read out of the emitted source.</summary>
    internal static string Extract(Run run)
    {
        var text = run.Files["OpenTransportCatalog.g.cs"];
        var open = text.IndexOf("Json = \"\"\"", StringComparison.Ordinal);
        Expect.That(open >= 0, "no Json constant in " + text);
        var start = text.IndexOf('\n', open, StringComparison.Ordinal) + 1;
        var end = text.LastIndexOf("\n\"\"\";", StringComparison.Ordinal);
        return text.Substring(start, end - start);
    }

    [Test]
    public void TheMirrorOfTheObjectFixtureWritesTheSpecCatalog()
    {
        var expected = File.ReadAllText(
            Path.Combine(SpecLocator.Find(), "conformance", "catalog", "objects.catalog.json")
        );
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "OpenTransport.Serialization.Tests.Contracts"),
                withoutText: true,
                withoutServices: false
            ),
            CatalogCompare.Canonical(FixtureCatalog(), withoutText: true, withoutServices: false)
        );
        Expect.That(difference is null, difference ?? string.Empty);
    }

    private static string Sink() => Written(CatalogSamples.KITCHEN_SINK, "Sink", "2.1");

    private static string Written(string source, string title, string version)
    {
        var run = Harness.GenerateRaw(
            source,
            buildProperties: Harness.CatalogProperties(title, version)
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0
                && run.Output.GetDiagnostics()
                    .All(d => d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
            string.Join(
                "\n",
                run.GeneratorDiagnostics.Concat(
                        run.Output.GetDiagnostics()
                            .Where(d =>
                                d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                            )
                    )
                    .Select(d => d.ToString())
            )
        );
        return Extract(run);
    }

    [Test]
    public void TheKitchenSinkCatalogIsByteForByteTheGoldenText()
    {
        var golden = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Golden", "kitchen-sink.catalog.json")
        );
        Expect.That(
            Sink() == golden,
            "the kitchen sink catalog differs from Golden/kitchen-sink.catalog.json"
        );
    }

    [Test]
    public void TheConstantCompilesAndIsTheTextTheWriterPromises()
    {
        var run = Harness.GenerateRaw(
            CatalogSamples.KITCHEN_SINK,
            buildProperties: Harness.CatalogProperties("Sink", "2.1")
        );
        var text = Extract(run);
        Expect.That(
            text.StartsWith("{\n  \"format\": \"1.1\",\n", StringComparison.Ordinal),
            "the head"
        );
        Expect.That(text.EndsWith("\n}\n", StringComparison.Ordinal), "ends in one line feed");
        Expect.That(!text.Contains('\r', StringComparison.Ordinal), "a carriage return");
        // the compiler's value of the constant is the text
        var type = run.Output.GetTypeByMetadataName(
            "OpenTransport.Serialization.Generated.OpenTransportCatalog"
        )!;
        var field = (Microsoft.CodeAnalysis.IFieldSymbol)type.GetMembers("Json").Single();
        Expect.That((string)field.ConstantValue! == text, "the constant is not the text");
        Expect.That(
            field.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Internal
                && type.IsStatic,
            "internal static"
        );
    }

    [Test]
    public void TheCatalogHoldsTheFactsOfTheKitchenSink()
    {
        using var catalog = JsonDocument.Parse(Sink());
        var root = catalog.RootElement;
        Expect.That(root.GetProperty("format").GetString() == "1.1", "format");
        Expect.That(root.GetProperty("info").GetProperty("title").GetString() == "Sink", "title");
        Expect.That(
            root.GetProperty("info").GetProperty("version").GetString() == "2.1",
            "version"
        );
        Expect.That(
            root.GetProperty("services").GetArrayLength() == 0,
            "services are out of scope"
        );
        var types = root.GetProperty("types")
            .EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!);
        // the names are ascending by their bytes
        var names = types.Keys.ToList();
        Expect.That(
            root.GetProperty("types")
                .EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()!)
                .SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal)),
            "types are not ascending"
        );
        // closedUses: the two that only the [WireRoots] method names, and none that a member names or closing reaches
        Expect.That(
            root.GetProperty("closedUses")
                .EnumerateArray()
                .Select(u => u.GetString())
                .SequenceEqual(["Acme.Sink.Chain<string>", "Acme.Sink.Pair<string,uuid>"]),
            "closedUses"
        );
        // a union: its own members first, the cases by the rank of their ids, an abstract level between
        var @event = types["Event"];
        Expect.That(@event.GetProperty("entry").GetString() == "union", "Event is a union");
        Expect.That(
            @event
                .GetProperty("cases")
                .EnumerateArray()
                .Select(c =>
                    c.GetProperty("id").GetString()
                    + ":"
                    + c.GetProperty("type").GetString()
                    + ":"
                    + c.GetProperty("tag").GetInt32()
                )
                .SequenceEqual([
                    "noted:Acme.Sink.Noted:0",
                    "started:Acme.Sink.Started:1",
                    "stopped:Acme.Sink.Stopped:2",
                ]),
            "the cases of Event"
        );
        Expect.That(
            @event
                .GetProperty("members")
                .EnumerateArray()
                .Select(m =>
                    m.GetProperty("name").GetString() + "@" + m.GetProperty("position").GetInt32()
                )
                .SequenceEqual(["source@0", "at@1"]),
            "members of Event"
        );
        Expect.That(
            @event.GetProperty("members")[0].GetProperty("order").GetInt32() == 0,
            "the order of source"
        );
        Expect.That(
            types["Audited"].GetProperty("abstract").GetBoolean()
                && types["Audited"].GetProperty("parent").GetString() == "Acme.Sink.Event",
            "Audited is an abstract level below the union"
        );
        Expect.That(
            types["Audited"].GetProperty("members")[0].GetProperty("position").GetInt32() == 2,
            "by follows the union's level"
        );
        Expect.That(
            types["Noted"].GetProperty("parent").GetString() == "Acme.Sink.Audited"
                && types["Noted"].GetProperty("members")[0].GetProperty("position").GetInt32() == 3,
            "Noted below Audited"
        );
        // generics: an open definition with parameters, a generic abstract base, a closed parent
        Expect.That(
            types["Page"]
                .GetProperty("parameters")
                .EnumerateArray()
                .Select(p => p.GetString())
                .SequenceEqual(["T"]),
            "Page<T>"
        );
        Expect.That(
            types["Pair"]
                .GetProperty("parameters")
                .EnumerateArray()
                .Select(p => p.GetString())
                .SequenceEqual(["K", "V"]),
            "Pair<K,V>"
        );
        Expect.That(
            types["Envelope"].GetProperty("abstract").GetBoolean(),
            "Envelope<T> is abstract"
        );
        Expect.That(
            types["Letter"].GetProperty("parent").GetString() == "Acme.Sink.Envelope<string>",
            "the parent is a closed use"
        );
        Expect.That(
            types["Letter"].GetProperty("members")[0].GetProperty("position").GetInt32() == 1,
            "subject follows payload"
        );
        Expect.That(
            types["Chain"].GetProperty("members")[0].GetProperty("type").GetString()
                == "nullable<Acme.Sink.Chain<T>>",
            "regular recursion"
        );
        // enums: the underlying kind is always written, 64-bit values exactly, flags only on [Flags]
        Expect.That(types["Level8"].GetProperty("underlying").GetString() == "int8", "int8");
        Expect.That(types["Code64"].GetProperty("underlying").GetString() == "uint64", "uint64");
        Expect.That(
            types["Code64"]
                .GetProperty("members")
                .EnumerateArray()
                .Select(m => m.GetProperty("value").GetRawText())
                .SequenceEqual(["0", "9223372036854775808", "18446744073709551615"]),
            "uint64 values"
        );
        Expect.That(
            types["Level64"]
                .GetProperty("members")
                .EnumerateArray()
                .Select(m => m.GetProperty("value").GetRawText())
                .SequenceEqual(["9007199254740992", "9007199254740993"]),
            "two values one double apart"
        );
        Expect.That(
            types["Rights"].GetProperty("flags").GetBoolean()
                && !types["Level8"].TryGetProperty("flags", out _),
            "flags"
        );
        // descriptions come from [Description] and nothing else
        Expect.That(
            types["Page"].GetProperty("description").GetString() == "One page of T.",
            "a type description"
        );
        Expect.That(
            types["Rights"].GetProperty("members")[1].GetProperty("description").GetString()
                == "May read.",
            "an enum member description"
        );
        Expect.That(
            types["Containers"].GetProperty("description").GetString()
                == "First line.\nSecond line\twith a tab and \"\"\"three quotes\"\"\".",
            "a description with a line break, a tab and quotes"
        );
        Expect.That(
            !types["Started"].TryGetProperty("description", out _),
            "an XML summary is not a description"
        );
    }

    /// <summary>The catalog of the C# mirror of <c>client-defaults.catalog.json</c>.</summary>
    internal static string ClientDefaultsCatalog() =>
        Written(CatalogSamples.CLIENT_DEFAULTS, "Client defaults", "1.0");

    [Test]
    public void TheMirrorOfTheClientDefaultsFixtureWritesTheSpecTypes()
    {
        var expected = File.ReadAllText(
            Path.Combine(
                SpecLocator.Find(),
                "conformance",
                "catalog",
                "client-defaults.catalog.json"
            )
        );
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "Acme.Defaults"),
                withoutText: true,
                withoutServices: true
            ),
            CatalogCompare.Canonical(
                ClientDefaultsCatalog(),
                withoutText: true,
                withoutServices: true
            )
        );
        Expect.That(difference is null, difference ?? string.Empty);
    }

    [Test]
    public void DraftLiteralIsByteExactInTheCatalogJson()
    {
        using var catalog = JsonDocument.Parse(ClientDefaultsCatalog());
        var draft = catalog
            .RootElement.GetProperty("types")
            .EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "Draft");
        var literal = draft
            .GetProperty("members")
            .EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == "literal")
            .GetProperty("clientDefault");
        Expect.That(
            literal.GetString() == "say \"hi\" \\ $ {x} café",
            "the decoded string: " + literal.GetString()
        );
        Expect.That(
            literal.GetRawText() == "\"say \\\"hi\\\" \\\\ $ {x} café\"",
            "the JSON spelling: " + literal.GetRawText()
        );
    }

    [Test]
    public void TwoRunsWriteOneClientDefaultsCatalog()
    {
        Expect.That(ClientDefaultsCatalog() == ClientDefaultsCatalog(), "two runs differ");
    }

    [Test]
    public void AnInitializerWithoutTheMarkerEmitsNoClientDefault()
    {
        using var catalog = JsonDocument.Parse(
            Written(
                Harness.Contracts(
                    "[DataContract] public sealed record A { [DataMember] public required int X { get; init; } = 7; }"
                ),
                "T",
                "1.0"
            )
        );
        var member = catalog.RootElement.GetProperty("types")[0].GetProperty("members")[0];
        Expect.That(
            !member.TryGetProperty("clientDefault", out _),
            "an initializer with no marker wrote clientDefault"
        );
    }

    [Test]
    public void EveryEligibleIntegerKindWritesItsSlotJson()
    {
        using var catalog = JsonDocument.Parse(
            Written(
                Harness.Contracts(
                    """
                    using System.Numerics;
                    [DataContract] public sealed record Width
                    {
                        [DataMember, ClientDefault] public required sbyte I8 { get; init; } = -8;
                        [DataMember, ClientDefault] public required short I16 { get; init; } = -16;
                        [DataMember, ClientDefault] public required int I32 { get; init; } = -32;
                        [DataMember, ClientDefault] public required long I64 { get; init; } = -64;
                        [DataMember, ClientDefault] public required Int128 I128 { get; init; } = 0;
                        [DataMember, ClientDefault] public required byte U8 { get; init; } = 8;
                        [DataMember, ClientDefault] public required ushort U16 { get; init; } = 16;
                        [DataMember, ClientDefault] public required uint U32 { get; init; } = 32;
                        [DataMember, ClientDefault] public required ulong U64 { get; init; } = 64;
                        [DataMember, ClientDefault] public required UInt128 U128 { get; init; } = 0;
                        [DataMember, ClientDefault] public bool? Flag { get; init; } = true;
                    }
                    """
                ),
                "T",
                "1.0"
            )
        );
        var members = catalog
            .RootElement.GetProperty("types")
            .EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "Width")
            .GetProperty("members")
            .EnumerateArray()
            .ToDictionary(
                m => m.GetProperty("name").GetString()!,
                m => m.GetProperty("clientDefault").GetRawText()
            );
        Expect.That(
            string.Join(
                " ",
                members
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => p.Key + "=" + p.Value)
            ) == "flag=true i128=0 i16=-16 i32=-32 i64=-64 i8=-8 u128=0 u16=16 u32=32 u64=64 u8=8",
            string.Join(" ", members.Select(p => p.Key + "=" + p.Value))
        );
    }

    [Test]
    public void ACatalogWithoutTypesIsTheMinimalCatalog()
    {
        var text = Written("namespace N { }", "Minimal API", "1.0");
        var expected = File.ReadAllText(
            Path.Combine(SpecLocator.Find(), "conformance", "catalog", "minimal.catalog.json")
        );
        Expect.That(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "N"),
                withoutText: true,
                withoutServices: false
            ) == CatalogCompare.Canonical(text, withoutText: true, withoutServices: false),
            text
        );
    }

    private static string ClosedUsesOf(string contracts)
    {
        using var catalog = JsonDocument.Parse(Written(Harness.Contracts(contracts), "T", "1.0"));
        return catalog.RootElement.TryGetProperty("closedUses", out var uses)
            ? string.Join(" ", uses.EnumerateArray().Select(u => u.GetString()))
            : "(none)";
    }

    private const string TEMPLATES = """
        [DataContract] public sealed record Page<T> { [DataMember] public required IReadOnlyList<T> Items { get; init; } }
        [DataContract] public sealed record Pair<K, V> { [DataMember] public required K First { get; init; } [DataMember] public required V Second { get; init; } }
        [DataContract] public sealed record Outer<T> { [DataMember] public required Page<T> Inner { get; init; } }
        [DataContract] public sealed record Ping<T> { [DataMember] public Pong<T>? Other { get; init; } [DataMember] public required T Value { get; init; } }
        [DataContract] public sealed record Pong<T> { [DataMember] public Ping<T>? Other { get; init; } [DataMember] public required T Value { get; init; } }
        """;

    private static string Roots(string parameters) =>
        $$"""
            internal abstract class Roots { [global::OpenTransport.Serialization.Generated.WireRoots] public abstract void Of({{parameters}}); }
            """;

    [Test]
    public void ARootThatNothingNamesIsAClosedUse()
    {
        Expect.That(
            ClosedUsesOf(TEMPLATES + Roots("Page<int> a")) == "Cases.Page<int32>",
            "a root"
        );
    }

    [Test]
    public void ARootThatAMemberNamesIsNotAClosedUse()
    {
        var holder =
            "[DataContract] public sealed record Holder { [DataMember] public required Page<int> P { get; init; } }";
        Expect.That(
            ClosedUsesOf(TEMPLATES + holder + Roots("Page<int> a")) == "(none)",
            "named by a member"
        );
    }

    [Test]
    public void ARootThatClosingATemplateReachesIsNotAClosedUse()
    {
        var holder =
            "[DataContract] public sealed record Holder { [DataMember] public required Outer<int> O { get; init; } }";
        Expect.That(
            ClosedUsesOf(TEMPLATES + holder + Roots("Page<int> a, Page<string> b"))
                == "Cases.Page<string>",
            "Outer<int> reaches Page<int> and not Page<string>"
        );
    }

    [Test]
    public void AUseThatAnotherRootHoldsIsNotAClosedUse()
    {
        Expect.That(
            ClosedUsesOf(TEMPLATES + Roots("Page<Pair<int, string>> a"))
                == "Cases.Page<Cases.Pair<int32,string>>",
            "the argument is held by the use that has it"
        );
    }

    [Test]
    public void OfTwoRootsThatReachEachOtherTheLaterOneIsDropped()
    {
        Expect.That(
            ClosedUsesOf(TEMPLATES + Roots("Pong<int> b, Ping<int> a")) == "Cases.Ping<int32>",
            "Ping<int32> sorts before Pong<int32>"
        );
    }

    [Test]
    public void ARootThatIsAListOfAClosedUseGivesTheClosedUseAndNotTheList()
    {
        Expect.That(
            ClosedUsesOf(TEMPLATES + Roots("IReadOnlyList<Page<int>> a")) == "Cases.Page<int32>",
            "the list is no closed use"
        );
    }

    [Test]
    public void TheClosedUsesAreAscendingByTheirBytes()
    {
        Expect.That(
            ClosedUsesOf(
                TEMPLATES + Roots("Page<string> c, Page<int> b, Pair<int, int> a, Page<bool> d")
            ) == "Cases.Page<boolean> Cases.Page<int32> Cases.Page<string> Cases.Pair<int32,int32>",
            "ascending, the uses spelled as the catalog spells them"
        );
    }

    [Test]
    public void AGenericThatNothingClosesIsNotACatalogType()
    {
        using var catalog = JsonDocument.Parse(Written(Harness.Contracts(TEMPLATES), "T", "1.0"));
        Expect.That(
            catalog.RootElement.GetProperty("types").GetArrayLength() == 0,
            "an open generic has no codec and so no catalog type"
        );
    }

    [Test]
    public void TwoRunsAndAnotherOrderOfTheDeclarationsWriteOneCatalog()
    {
        var first = Sink();
        var parts = CatalogSamples.KITCHEN_SINK.Split("\n\n", StringSplitOptions.None);
        var reversed =
            parts[0] + "\n\n" + parts[1] + "\n\n" + string.Join("\n\n", parts.Skip(2).Reverse());
        Expect.That(first == Sink(), "two runs differ");
        Expect.That(
            first == Written(reversed, "Sink", "2.1"),
            "the order of the declarations changed the catalog"
        );
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(9)]
    public void ARunOfQuotesInTheTextGetsALongerDelimiterAndTheConstantIsStillTheText(int quotes)
    {
        // the writer never makes such a text (a quote in it is escaped and no string is empty); the emitter does not rely on that
        var text = "{\n  \"a\": \"x" + new string('"', quotes) + "y\"\n}\n";
        var source = CatalogEmitter.ForCatalog(text).Text;
        var compilation = Harness
            .Compile(source)
            .AddSyntaxTrees(
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    WireGenerator.EmbeddedAttributeSource
                )
            );
        var errors = compilation
            .GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToList();
        Expect.That(errors.Count == 0, string.Join("\n", errors));
        var type = compilation.GetTypeByMetadataName(
            "OpenTransport.Serialization.Generated.OpenTransportCatalog"
        )!;
        var field = (Microsoft.CodeAnalysis.IFieldSymbol)type.GetMembers("Json").Single();
        Expect.That((string)field.ConstantValue! == text, "the constant is not the text");
    }
}
