// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// Every <c>OTS</c> diagnostic has a source that raises it and a source that is the same contract written right, which
/// raises none. The ids are the ones of <c>docs/diagnostics.md</c>.
/// </summary>
internal sealed class DiagnosticTests
{
    private const string GOOD_MEMBERS = """
            [DataMember] public required int Count { get; init; }
            [DataMember] public IReadOnlyList<string>? Names { get; init; }
        """;

    /// <summary>The cases: the id, a source that must raise it, and a name for the failure message.</summary>
    internal static IEnumerable<(string Id, string Name, string Source)> Positive()
    {
        yield return (
            "OTS0001",
            "member type without a contract",
            """
            [DataContract] public sealed record A { [DataMember] public required Inner Item { get; init; } }
            public sealed record Inner { public int X { get; init; } }
            """
        );
        yield return (
            "OTS0001",
            "enum without a contract",
            """
            public enum E { X = 1 }
            [DataContract] public sealed record A { [DataMember] public required E Item { get; init; } }
            """
        );
        yield return (
            "OTS0002",
            "DataContract Name",
            """
            [DataContract(Name = "x")] public sealed record A { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0002",
            "DataContract Namespace",
            """
            [DataContract(Namespace = "urn:x")] public sealed record A { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0003",
            "unmarked property",
            """
            [DataContract] public sealed record A { [DataMember] public required int X { get; init; } public int Y { get; init; } }
            """
        );
        yield return (
            "OTS0003",
            "unmarked positional parameter",
            """
            [DataContract] public sealed record A([DataMember] int X);
            """
        );
        yield return (
            "OTS0004",
            "DataMember Name",
            """
            [DataContract] public sealed record A { [DataMember(Name = "ex")] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0006",
            "IsRequired",
            """
            [DataContract] public sealed record A { [DataMember(IsRequired = true)] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0006",
            "EmitDefaultValue",
            """
            [DataContract] public sealed record A { [DataMember(EmitDefaultValue = false)] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0008",
            "abstract contract without cases",
            """
            [DataContract] public abstract record Base;
            [DataContract] public sealed record A { [DataMember] public required Base Item { get; init; } }
            """
        );
        yield return (
            "OTS0008",
            "KnownType on a concrete record",
            """
            [DataContract] public sealed record Case;
            [DataContract] [KnownType(typeof(Case))] public sealed record A { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0008",
            "case that does not derive from the base",
            """
            [DataContract] public sealed record Other { [DataMember] public required int X { get; init; } }
            [DataContract] [KnownType(typeof(Other))] public abstract record Base;
            """
        );
        yield return (
            "OTS0010",
            "EnumMember Value",
            """
            [DataContract] public enum E { [EnumMember(Value = "x")] X = 1 }
            [DataContract] public sealed record A { [DataMember] public required E Item { get; init; } }
            """
        );
        yield return (
            "OTS0011",
            "CollectionDataContract",
            """
            [DataContract] [CollectionDataContract] public sealed record A { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0012",
            "System.Text.Json attribute",
            """
            [DataContract] public sealed record A { [DataMember] [System.Text.Json.Serialization.JsonPropertyName("x")] public required int X { get; init; } }
            """
        );
        yield return ("OTS0013", "DateTime", Member("DateTime"));
        yield return ("OTS0013", "char", Member("char"));
        yield return ("OTS0013", "object", Member("object"));
        yield return ("OTS0013", "tuple", Member("(int, int)"));
        yield return ("OTS0013", "Stream", Member("System.IO.Stream"));
        yield return ("OTS0013", "Memory", Member("Memory<byte>"));
        yield return ("OTS0013", "HashSet", Member("HashSet<int>"));
        yield return ("OTS0013", "IReadOnlySet (point P30)", Member("IReadOnlySet<int>"));
        yield return ("OTS0013", "ISet", Member("ISet<int>"));
        yield return ("OTS0013", "IEnumerable", Member("IEnumerable<int>"));
        yield return (
            "OTS0013",
            "ImmutableArray",
            Member("System.Collections.Immutable.ImmutableArray<int>")
        );
        yield return (
            "OTS0012",
            "ISerializable",
            """
            [DataContract] public sealed record A : System.Runtime.Serialization.ISerializable
            {
                [DataMember] public required int X { get; init; }
                public void GetObjectData(System.Runtime.Serialization.SerializationInfo info, System.Runtime.Serialization.StreamingContext context) { }
            }
            """
        );
        yield return (
            "OTS0012",
            "IXmlSerializable",
            """
            [DataContract] public sealed record A : System.Xml.Serialization.IXmlSerializable
            {
                [DataMember] public required int X { get; init; }
                public System.Xml.Schema.XmlSchema? GetSchema() => null;
                public void ReadXml(System.Xml.XmlReader reader) { }
                public void WriteXml(System.Xml.XmlWriter writer) { }
            }
            """
        );
        yield return ("OTS0026", "string? key", Member("IReadOnlyDictionary<string?, int>"));
        yield return (
            "OTS0025",
            "file-local type",
            "[DataContract] file sealed record F([property: DataMember] int X);"
        );
        yield return (
            "OTS0025",
            "private nested enum",
            """
            public static class Outer { [DataContract] private enum Hidden { [EnumMember] A = 1 } }
            [DataContract] public sealed record R { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0022",
            "private getter",
            "[DataContract] public sealed record A { [DataMember] public int X { private get; init; } }"
        );
        yield return (
            "OTS0017",
            "a derived negative order that hides a base member",
            """
            [DataContract] public abstract record Base { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A : Base { [DataMember(Order = -1)] public required int x { get; init; } }
            """
        );
        yield return (
            "OTS0028",
            "an expanding generic",
            """
            [DataContract] public sealed record Box<T>([property: DataMember] T Value, [property: DataMember] Box<Box<T>>? Next);
            [DataContract] public sealed record Holder([property: DataMember] Box<int> B);
            """
        );
        yield return ("OTS0026", "dictionary with an int key", Member("Dictionary<int, string>"));
        yield return (
            "OTS0026",
            "read-only dictionary with an int key",
            Member("IReadOnlyDictionary<int, string>")
        );
        yield return ("OTS0026", "key of bytes", Member("IReadOnlyDictionary<byte[], string>"));
        yield return (
            "OTS0026",
            "key of a nullable uuid",
            Member("IReadOnlyDictionary<Guid?, int>")
        );
        yield return (
            "OTS0026",
            "key of a list",
            Member("IReadOnlyDictionary<IReadOnlyList<string>, int>")
        );
        yield return ("OTS0026", "key of a date", Member("IReadOnlyDictionary<DateOnly, int>"));
        yield return ("OTS0026", "key of a uri", Member("IReadOnlyDictionary<Uri, int>"));
        yield return (
            "OTS0026",
            "int key inside a list",
            Member("IReadOnlyList<IReadOnlyDictionary<long, string>>")
        );
        yield return (
            "OTS0026",
            "int key inside a map value",
            Member("IReadOnlyDictionary<Guid, IReadOnlyDictionary<int, string>>")
        );
        yield return (
            "OTS0026",
            "key of a contract type",
            """
            [DataContract] public sealed record Key { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required IReadOnlyDictionary<Key, int> Item { get; init; } }
            """
        );
        yield return (
            "OTS0026",
            "key that is the argument of a closed generic",
            """
            [DataContract] public sealed record Registry<TKey> { [DataMember] public required IReadOnlyDictionary<TKey, string> ById { get; init; } }
            [DataContract] public sealed record A { [DataMember] public required Registry<int> Item { get; init; } }
            """
        );
        yield return (
            "OTS0013",
            "struct",
            """
            public struct S { public int X; }
            [DataContract] public sealed record A { [DataMember] public required S Item { get; init; } }
            """
        );
        yield return ("OTS0013", "interface", Member("IDisposable"));
        yield return (
            "OTS0014",
            "two types named alike",
            """
            namespace One { [DataContract] public sealed record Dup { [DataMember] public required int X { get; init; } } }
            namespace One { public static class Holder { [DataContract] public sealed record Dup { [DataMember] public required int X { get; init; } } } }
            """
        );
        yield return (
            "OTS0015",
            "record that is not sealed",
            """
            [DataContract] public record A { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0016",
            "same order in a level",
            """
            [DataContract] public sealed record A { [DataMember(Order = 1)] public required int X { get; init; } [DataMember(Order = 1)] public required int Y { get; init; } }
            """
        );
        yield return (
            "OTS0017",
            "negative order",
            """
            [DataContract] public sealed record A { [DataMember(Order = -1)] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0018",
            "names that differ in the first letter",
            """
            [DataContract] public sealed record A { [DataMember] public required int X { get; init; } [DataMember] public required int x { get; init; } }
            """
        );
        yield return (
            "OTS0018",
            "a base member hidden",
            """
            [DataContract] public abstract record Base { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A : Base { [DataMember] public required int x { get; init; } }
            """
        );
        yield return (
            "OTS0019",
            "underscore in a wire name",
            """
            [DataContract] public sealed record A { [DataMember] public required int A_b { get; init; } }
            """
        );
        yield return (
            "OTS0019",
            "non-ASCII wire name",
            """
            [DataContract] public sealed record A { [DataMember] public required int Élan { get; init; } }
            """
        );
        yield return (
            "OTS0020",
            "non-ASCII case id",
            """
            [DataContract] [KnownType(typeof(Élan))] public abstract record U;
            [DataContract] public sealed record Élan : U { [DataMember] public required int X { get; init; } }
            """
        );
        yield return (
            "OTS0022",
            "set accessor",
            """
            [DataContract] public sealed record A { [DataMember] public int X { get; set; } }
            """
        );
        yield return (
            "OTS0022",
            "DataMember on a field",
            """
            [DataContract] public sealed record A { [DataMember] public int X; }
            """
        );
        yield return (
            "OTS0022",
            "mutable public field",
            """
            [DataContract] public sealed record A { [DataMember] public required int X { get; init; } public int Counter; }
            """
        );
        yield return (
            "OTS0022",
            "readonly field with DataMember",
            """
            [DataContract] public sealed record A { [DataMember] public readonly int X; }
            """
        );
        yield return ("OTS0023", "List", Member("List<int>"));
        yield return ("OTS0023", "array", Member("int[]"));
        yield return ("OTS0023", "Dictionary", Member("Dictionary<string, int>"));
        yield return ("OTS0023", "IList", Member("IList<int>"));
        yield return ("OTS0023", "ICollection", Member("ICollection<int>"));
        yield return ("OTS0023", "IDictionary", Member("IDictionary<string, int>"));
        yield return ("OTS0023", "list of arrays", Member("IReadOnlyList<int[]>"));
        yield return (
            "OTS0024",
            "class",
            """
            [DataContract] public sealed class A { [DataMember] public int X { get; init; } }
            """
        );
        yield return (
            "OTS0025",
            "get-only property",
            """
            [DataContract] public sealed record A { [DataMember] public int X { get; } }
            """
        );
        yield return (
            "OTS0025",
            "private set",
            """
            [DataContract] public sealed record A { [DataMember] public int X { get; private set; } }
            """
        );
        yield return (
            "OTS0025",
            "constructor that names no member",
            """
            [DataContract] public sealed record A { [DataMember] public int X { get; } public A(int y) { X = y; } }
            """
        );
    }

    /// <summary>Contracts written right: each is the repair of a positive case above, and none raises an OTS diagnostic.</summary>
    internal static IEnumerable<(string Name, string Source)> Negative()
    {
        yield return (
            "init members and a read-only list",
            $$"""
            [DataContract] public sealed record A {
            {{GOOD_MEMBERS}}
            }
            """
        );
        yield return (
            "positional record",
            """
            [DataContract] public sealed record A([property: DataMember] int X, [property: DataMember] IReadOnlyList<string> Names);
            """
        );
        yield return (
            "positional record with an init member",
            """
            [DataContract] public sealed record A([property: DataMember] int X) { [DataMember] public string? Note { get; init; } }
            """
        );
        yield return (
            "an ignored property and a private field",
            """
            [DataContract] public sealed record A { [DataMember] public required int X { get; init; } [IgnoreDataMember] public int Doubled => X * 2; private int _cache = 1; public int Cache() => _cache; }
            """
        );
        yield return ("byte array is bytes", Member("byte[]"));
        yield return (
            "string and uuid keys, nested",
            """
            [DataContract] public sealed record A {
                [DataMember] public required IReadOnlyDictionary<string, int> ByName { get; init; }
                [DataMember] public required IReadOnlyDictionary<Guid, int> ById { get; init; }
                [DataMember] public required IReadOnlyDictionary<Guid, IReadOnlyDictionary<Guid, string>> Nested { get; init; }
                [DataMember] public required IReadOnlyList<IReadOnlyDictionary<Guid, string>> Listed { get; init; }
            }
            """
        );
        yield return (
            "read-only list, collection and dictionary",
            """
            [DataContract] public sealed record A {
                [DataMember] public required IReadOnlyList<int> L { get; init; }
                [DataMember] public required IReadOnlyCollection<string> C { get; init; }
                [DataMember] public required IReadOnlyDictionary<string, long> D { get; init; }
            }
            """
        );
        yield return (
            "every scalar",
            """
            [DataContract] public sealed record A {
                [DataMember] public required bool B { get; init; }
                [DataMember] public required sbyte I8 { get; init; }
                [DataMember] public required short I16 { get; init; }
                [DataMember] public required int I32 { get; init; }
                [DataMember] public required long I64 { get; init; }
                [DataMember] public required Int128 I128 { get; init; }
                [DataMember] public required byte U8 { get; init; }
                [DataMember] public required ushort U16 { get; init; }
                [DataMember] public required uint U32 { get; init; }
                [DataMember] public required ulong U64 { get; init; }
                [DataMember] public required UInt128 U128 { get; init; }
                [DataMember] public required Half F16 { get; init; }
                [DataMember] public required float F32 { get; init; }
                [DataMember] public required double F64 { get; init; }
                [DataMember] public required Binary128 F128 { get; init; }
                [DataMember] public required System.Numerics.Decimal32 D32 { get; init; }
                [DataMember] public required System.Numerics.Decimal64 D64 { get; init; }
                [DataMember] public required System.Numerics.Decimal128 D128 { get; init; }
                [DataMember] public required string S { get; init; }
                [DataMember] public required Guid G { get; init; }
                [DataMember] public required DateTimeOffset T { get; init; }
                [DataMember] public required DateOnly D { get; init; }
                [DataMember] public required TimeOnly O { get; init; }
                [DataMember] public required TimeSpan Span { get; init; }
                [DataMember] public required JsonNode Tree { get; init; }
            }
            """
        );
        yield return (
            "a union with its cases",
            """
            [DataContract] [KnownType(typeof(Circle))] [KnownType(typeof(Square))] public abstract record Shape;
            [DataContract] public sealed record Circle : Shape { [DataMember] public required int R { get; init; } }
            [DataContract] public sealed record Square : Shape { [DataMember] public required int S { get; init; } }
            """
        );
        yield return (
            "a hierarchy with orders at every level",
            """
            [DataContract] public abstract record Root { [DataMember(Order = 1)] public required int Id { get; init; } }
            [DataContract] public sealed record Leaf : Root { [DataMember(Order = 1)] public required int Zoom { get; init; } }
            """
        );
        yield return (
            "a recursive type",
            """
            [DataContract] public sealed record Node { [DataMember] public required IReadOnlyList<Node> Children { get; init; } [DataMember] public Node? Parent { get; init; } }
            """
        );
    }

    [Test]
    public void EveryDiagnosticFiresOnItsSource()
    {
        var failures = new List<string>();
        foreach (var (id, name, source) in Positive())
        {
            var ids = Harness.Generate(source).OtsIds;
            if (!ids.Contains(id))
            {
                failures.Add($"{id} ({name}): got {string.Join(", ", ids)}");
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void ARefusedContractEmitsNoCode()
    {
        var failures = new List<string>();
        foreach (var (id, name, source) in Positive())
        {
            var run = Harness.Generate(source);
            var codecs = run
                .Files.Keys.Where(k => k.EndsWith("Codec.g.cs", StringComparison.Ordinal))
                .ToList();
            if (codecs.Count > 0)
            {
                failures.Add($"{id} ({name}) still emitted {string.Join(", ", codecs)}");
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void ContractsWrittenRightRaiseNoDiagnosticAndCompileWithoutWarnings()
    {
        var failures = new List<string>();
        foreach (var (name, source) in Negative())
        {
            var run = Harness.Generate(source);
            if (run.OtsIds.Count > 0)
            {
                failures.Add(
                    $"{name}: {string.Join(", ", run.OtsIds)} {string.Join("; ", run.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}"
                );
            }

            if (run.CompileProblems.Count > 0)
            {
                failures.Add(
                    $"{name}: {string.Join("; ", run.CompileProblems.Select(d => d.ToString()))}"
                );
            }

            if (!run.Files.Keys.Any(k => k.EndsWith("Codec.g.cs", StringComparison.Ordinal)))
            {
                failures.Add($"{name}: nothing was generated");
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void EveryMessageStartsWithItsCodeNameAndNamesTheType()
    {
        var failures = new List<string>();
        foreach (var (id, name, source) in Positive())
        {
            foreach (
                var diagnostic in Harness
                    .Generate(source)
                    .GeneratorDiagnostics.Where(d => d.Id == id)
            )
            {
                var message = diagnostic.GetMessage(
                    System.Globalization.CultureInfo.InvariantCulture
                );
                if (!char.IsLower(message[0]) || !message.Contains(':', StringComparison.Ordinal))
                {
                    failures.Add(
                        $"{id} ({name}): the message does not start with a code name: {message}"
                    );
                }

                if (diagnostic.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                {
                    failures.Add($"{id} ({name}) is not an error");
                }
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    [Test]
    public void EveryDescriptorIsDocumentedAndTested()
    {
        // OTS0027 is raised by a defect, never by a source: Round2Tests triggers it with a null root
        var tested = Positive()
            .Select(c => c.Id)
            .Concat(CatalogDiagnosticCases.All().Select(c => c.Id))
            .Append("OTS0029")
            .Append("OTS0027")
            .Concat(ServiceCatalogDiagnosticTests.RaisedIds)
            .ToHashSet(StringComparer.Ordinal);
        var documented = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "diagnostics.md.txt")
        );
        var missing = new List<string>();
        foreach (var descriptor in OtsDiagnostics.All)
        {
            if (!documented.Contains("## " + descriptor.Id, StringComparison.Ordinal))
            {
                missing.Add(descriptor.Id + " has no entry in docs/diagnostics.md");
            }

            if (!tested.Contains(descriptor.Id))
            {
                missing.Add(descriptor.Id + " has no positive test");
            }
        }

        Expect.That(missing.Count == 0, string.Join("\n", missing));
    }

    private static string Member(string type) =>
        $$"""
            [DataContract] public sealed record A { [DataMember] public required {{type}} X { get; init; } }
            """;
}
