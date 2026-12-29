// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text.Json;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The namespaces of the catalog the writer writes (OT-CAT-097, OT-CAT-093, OT-CAT-098).</summary>
internal sealed class CatalogNamespaceTests
{
    private static Run Generate(string source) =>
        Harness.GenerateRaw(Harness.Prelude + source, buildProperties: Harness.CatalogProperties());

    [Test]
    public void TwoTypesOfOneSimpleNameInTwoNamespacesHaveOneEntryAndOneCodecEach()
    {
        var run = Generate(
            """
            namespace Shop.Items { [DataContract] public sealed record Item { [DataMember] public required int Count { get; init; } } }
            namespace Shop.Orders { [DataContract] public sealed record Item { [DataMember] public required Shop.Items.Item Of { get; init; } } }
            """
        );
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(
            run.Files.ContainsKey("Shop_Items_ItemCodec.g.cs")
                && run.Files.ContainsKey("Shop_Orders_ItemCodec.g.cs"),
            string.Join(", ", run.Files.Keys)
        );
        using var catalog = JsonDocument.Parse(CatalogWriterTests.Extract(run));
        var types = catalog
            .RootElement.GetProperty("types")
            .EnumerateArray()
            .Select(t =>
                t.GetProperty("namespace").GetString() + " " + t.GetProperty("name").GetString()
            );
        Expect.That(
            types.SequenceEqual(["Shop.Items Item", "Shop.Orders Item"]),
            CatalogWriterTests.Extract(run)
        );
    }

    [Test]
    public void TheReservedWordsOfDartAreWrittenAsTheyAre()
    {
        var run = Generate(
            """
            namespace Shop;

            [DataContract] public enum Word { [EnumMember] Default = 0, [EnumMember] Int = 1, [EnumMember] Name = 2 }
            [DataContract] public sealed record Words { [DataMember] public required int Class { get; init; } [DataMember] public required Word Int { get; init; } }
            """
        );
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
    }

    [Test]
    [Arguments("[DataContract] public sealed record A;", "the global namespace")]
    [Arguments("namespace shop; [DataContract] public sealed record A;", "a small first letter")]
    [Arguments("namespace Shop_1; [DataContract] public sealed record A;", "an underscore")]
    public void ANamespaceTheFormatDoesNotHoldIsRefused(string source, string what)
    {
        var run = Generate(source);
        Expect.That(
            run.OtsIds.SequenceEqual(["OTS0030"]),
            what + ": " + string.Join(", ", run.OtsIds)
        );
        Expect.That(!run.Files.ContainsKey("OpenTransportCatalog.g.cs"), what + ": a catalog");
    }

    [Test]
    public void KeywordNamespaceSegmentDoesNotPutAtSignInCodecClassName()
    {
        var run = Harness.GenerateRaw(
            Harness.Prelude
                + """
                namespace Acme.@event { [DataContract] public sealed record Item { [DataMember] public required int X { get; init; } } }
                namespace Acme.Other { [DataContract] public sealed record Item { [DataMember] public required int X { get; init; } } }
                """
        );
        Expect.That(run.GeneratorDiagnostics.Length == 0, string.Join("\n", run.OtsIds));
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(
            run.Files.ContainsKey("Acme_event_ItemCodec.g.cs")
                && !run.Files.Keys.Any(k => k.Contains('@', StringComparison.Ordinal)),
            string.Join(", ", run.Files.Keys)
        );
    }
}
