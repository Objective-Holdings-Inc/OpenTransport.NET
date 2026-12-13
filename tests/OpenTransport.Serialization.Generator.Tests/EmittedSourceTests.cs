// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The code the generator emits for the fixture contracts: it compiles clean, has the shape the design note shows, and has no reflection.</summary>
internal sealed class EmittedSourceTests
{
    private static readonly Lazy<string> _fixture = new(() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FixtureContracts.cs.txt"))
    );

    private static readonly Lazy<Run> _run = new(() =>
        Harness.GenerateRaw(
            _fixture.Value
                + """

                internal abstract class SlotRoots
                {
                    [global::OpenTransport.Serialization.Generated.WireRoots]
                    internal abstract void Slots(int? a, IReadOnlyList<int>? b, Shape? c, IReadOnlyDictionary<string, Shape> d, Page<int> e, Page<Flat5> g, Page<string> h, JsonNode f);
                }
                """
        )
    );

    [Test]
    public void TheFixtureContractsGenerateWithoutAnyDiagnosticOrWarning()
    {
        var run = _run.Value;
        Expect.That(run.OtsIds.Count == 0, "OTS: " + string.Join(", ", run.OtsIds));
        Expect.That(
            run.CompileProblems.Count == 0,
            string.Join("\n", run.CompileProblems.Select(d => d.ToString()))
        );
        Expect.That(run.Files.Count >= 15, "generated " + run.Files.Count + " files");
    }

    [Test]
    public void ACodecHasTheShapeOfTheDesignNote()
    {
        var flat = _run.Value.Files["Flat5Codec.g.cs"];
        foreach (
            var expected in new[]
            {
                "internal static class Flat5Codec",
                "internal static readonly ObjectShape Shape = new(\"alpha\", \"beta\", \"delta\", \"epsilon\", \"gamma\");",
                "internal static class Json",
                "internal static class MessagePack",
                "internal static WireReason Write(ref JsonWriter writer,",
                "internal static WireReason Read(ref MessagePackReader reader, out",
                "internal static WireReason Write(global::OpenTransport.Serialization.Tests.Contracts.Flat5 value, global::System.Buffers.IBufferWriter<byte> output)",
                "internal static WireReason Read(global::System.Buffers.ReadOnlySequence<byte> input, out",
                "internal static WireReason Read(global::System.ReadOnlySpan<byte> input, out",
                "writer.WriteObjectBegin(Shape)",
                "reader.ReadObjectEnd(Shape)",
                "global::System.Buffers.ArrayPool<byte>.Shared.Rent(length)",
            }
        )
        {
            Expect.That(flat.Contains(expected, StringComparison.Ordinal), "missing: " + expected);
        }
    }

    [Test]
    public void AUnionNamesItsCasesInTagOrderAndAGenericIsOneClassPerUse()
    {
        var shape = _run.Value.Files["ShapeCodec.g.cs"];
        Expect.That(
            shape.Contains(
                "UnionShape Cases = new(\"circle\", \"square\")",
                StringComparison.Ordinal
            ),
            "the union shape"
        );
        Expect.That(
            shape.Contains(
                "case global::OpenTransport.Serialization.Tests.Contracts.Circle c0:",
                StringComparison.Ordinal
            ),
            "the case switch"
        );
        Expect.That(
            shape.Contains("return WireReason.UnionTag;", StringComparison.Ordinal),
            "the default case"
        );
        foreach (
            var name in new[]
            {
                "PageOfInt32Codec.g.cs",
                "PageOfFlat5Codec.g.cs",
                "PageOfStringCodec.g.cs",
            }
        )
        {
            Expect.That(_run.Value.Files.ContainsKey(name), "no " + name);
        }

        Expect.That(!_run.Value.Files.ContainsKey("PageCodec.g.cs"), "an open generic got a codec");
    }

    /// <summary>OT-WIRE-407: the generated code holds a uuid as <c>System.Guid</c> wherever it occurs, a map key included.</summary>
    [Test]
    public void AUuidIsAGuidInTheGeneratedCodeEvenAsAMapKey()
    {
        var registry = _run.Value.Files["RegistryCodec.g.cs"];
        foreach (
            var expected in new[]
            {
                "Dictionary<global::System.Guid, string>",
                "WriteMapUuidKey",
                "ReadMapUuidKey",
                "WireUuid.Compare",
            }
        )
        {
            Expect.That(
                registry.Contains(expected, StringComparison.Ordinal),
                "missing: " + expected
            );
        }

        foreach (var (name, text) in _run.Value.Files)
        {
            Expect.That(
                !text.Contains("ParseUuid", StringComparison.Ordinal)
                    && !text.Contains("Guid.Parse", StringComparison.Ordinal)
                    && !text.Contains("TryParse", StringComparison.Ordinal),
                name + " parses a uuid text of its own; the runtime does"
            );
        }
    }

    [Test]
    public void TheEmittedCodeHasNoReflectionAndNoConfiguration()
    {
        var forbidden = new[]
        {
            "System.Reflection",
            "typeof(",
            "Activator",
            "MakeGeneric",
            "Expression",
            "dynamic",
            "GetType()",
            "Options",
            "Resolver",
            "Converter",
            "System.Text.Json",
            "unsafe",
            "#pragma",
        };
        var findings = new List<string>();
        foreach (
            var (name, text) in _run.Value.Files.Where(f => f.Key != "WireRootsAttribute.g.cs")
        )
        {
            foreach (var word in forbidden.Where(w => text.Contains(w, StringComparison.Ordinal)))
            {
                findings.Add($"{name} contains {word}");
            }
        }

        Expect.That(findings.Count == 0, string.Join("\n", findings));
    }

    [Test]
    public void TheOutputIsTheSameEveryTime()
    {
        var again = Harness.GenerateRaw(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FixtureContracts.cs.txt"))
        );
        var first = Harness.GenerateRaw(_fixture.Value);
        Expect.That(first.Files.Keys.SequenceEqual(again.Files.Keys), "the same files");
        foreach (var (name, text) in first.Files)
        {
            Expect.That(text == again.Files[name], name + " differs between runs");
        }
    }

    [Test]
    public void TheWalkResultIsTheSlotKindTreeOfEachRoot()
    {
        var compilation = Harness.Compile(_fixture.Value);
        var types = compilation
            .Assembly.GlobalNamespace.GetNamespaceMembers()
            .SelectMany(n => n.GetNamespaceMembers())
            .SelectMany(n => n.GetNamespaceMembers())
            .SelectMany(n => n.GetNamespaceMembers())
            .SelectMany(n => n.GetTypeMembers())
            .ToList();
        ITypeSymbol Find(string name) => types.First(t => t.Name == name);
        var result = WireGenerator.Generate(
            compilation,
            [
                Find("Holder"),
                Find("Shape"),
                Find("Color"),
                Find("Permission"),
                Find("Ordered"),
                Find("Leaf"),
            ]
        );
        Expect.That(
            result.Diagnostics.Count == 0,
            string.Join("; ", result.Diagnostics.Select(d => d.ToString()))
        );
        var holder = result.Roots[0].Node!;
        Expect.That(holder.Kind == WireKind.Ref, "Holder is a ref");
        Expect.That(
            holder
                .Contract!.Members.Select(m => m.WireName)
                .SequenceEqual(["flat", "leaf", "rows"]),
            "Holder members"
        );
        Expect.That(holder.Contract.Members[0].Node.Kind == WireKind.Ref, "flat is a ref");
        Expect.That(holder.Contract.Members[1].Node.Kind == WireKind.Nullable, "leaf is nullable");
        Expect.That(holder.Contract.Members[1].Node.Item!.Kind == WireKind.Ref, "of a ref");
        var rows = holder.Contract.Members[2].Node;
        Expect.That(
            rows.Kind == WireKind.List && rows.Item!.Kind == WireKind.Ref,
            "rows is a list of refs"
        );

        var shape = result.Roots[1].Node!;
        Expect.That(shape.Kind == WireKind.Union, "Shape is a union");
        Expect.That(
            shape
                .Union!.Cases.Select(c => (c.Id, c.Tag))
                .SequenceEqual([("circle", 0), ("square", 1)]),
            "the cases and their tags"
        );
        Expect.That(result.Roots[2].Node!.Kind == WireKind.Enum, "Color is an enum");
        Expect.That(
            result
                .Roots[2]
                .Node!.Enumeration!.Members.Select(m => m.Literal)
                .SequenceEqual(["1", "2", "5"]),
            "Color values"
        );
        Expect.That(result.Roots[3].Node!.Kind == WireKind.Flags, "Permission is flags");
        Expect.That(
            result.Roots[3].Node!.Enumeration!.Underlying == WireKind.Unsigned8,
            "over uint8"
        );
        var ordered = result.Roots[4].Node!.Contract!;
        Expect.That(
            ordered
                .Members.Select(m => (m.WireName, m.Position))
                .SequenceEqual([("beta", 0), ("zeta", 1), ("aB", 2), ("alpha", 3), ("mid", 4)]),
            "Ordered positions"
        );
        var leaf = result.Roots[5].Node!.Contract!;
        Expect.That(
            leaf.Members.Select(m => m.WireName)
                .SequenceEqual(["id", "kind", "createdAt", "zoom", "note", "title"]),
            "Leaf positions across three levels"
        );
        Expect.That(
            leaf.Members.Select(m => m.Level).SequenceEqual([0, 0, 1, 2, 2, 2]),
            "Leaf levels"
        );
    }

    [Test]
    public void ACollectionRootGetsACodecAndCarriesItsWalk()
    {
        var run = _run.Value;
        foreach (
            var name in new[]
            {
                "NullableOfInt32Codec",
                "NullableOfListOfInt32Codec",
                "NullableOfShapeCodec",
                "MapOfShapeCodec",
                "PageOfInt32Codec",
                "JsonCodec",
            }
        )
        {
            Expect.That(run.Files.ContainsKey(name + ".g.cs"), "no " + name);
        }

        var compilation = Harness.Compile(
            "using System.Collections.Generic; using System.Runtime.Serialization;\n[DataContract] public sealed record A { [DataMember] public required int X { get; init; } }"
        );
        var a = compilation.Assembly.GlobalNamespace.GetTypeMembers("A").Single();
        var listOfA = compilation
            .GetTypeByMetadataName("System.Collections.Generic.IReadOnlyList`1")!
            .Construct(a);
        var result = WireGenerator.Generate(compilation, [listOfA, a, listOfA]);
        Expect.That(result.Roots.Count == 2, "a root given twice is walked once");
        Expect.That(result.Roots[0].Node!.Kind == WireKind.List, "the list root");
        Expect.That(
            ReferenceEquals(result.Roots[0].Node!.Item!.Contract, result.Roots[1].Node!.Contract),
            "the object is walked once and shared"
        );
        Expect.That(
            result.Roots[0].CodecName == "ListOfACodec",
            "the codec name " + result.Roots[0].CodecName
        );
    }
}
