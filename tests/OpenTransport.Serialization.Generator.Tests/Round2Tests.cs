// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>Review round 1: each blocker is a source that the generator got wrong, with the test that fails without the fix.</summary>
internal sealed class Round2Tests
{
    private const string PAGE = """
        [DataContract] public sealed record Page<T>([property: DataMember] T Item);
        """;

    private static string Describe(Run run) =>
        string.Join("\n", run.GeneratorDiagnostics.Select(d => d.ToString()))
        + "\n"
        + string.Join("\n", run.CompileProblems.Select(d => d.ToString()));

    private static void Clean(Run run)
    {
        Expect.That(
            run.GeneratorDiagnostics.All(d =>
                d.Severity < Microsoft.CodeAnalysis.DiagnosticSeverity.Warning
            )
                && run.CompileProblems.Count == 0,
            Describe(run)
        );
    }

    // ---- B2: the nullability of a type argument is part of the identity of a closed generic ----

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void PageOfStringAndPageOfNullableStringAreTwoCodecsInEitherOrder(bool looseFirst)
    {
        var loose =
            "[DataContract] public sealed record HolderA([property: DataMember] Page<string?> Loose);";
        var strict =
            "[DataContract] public sealed record HolderB([property: DataMember] Page<string> Strict);";
        var run = Harness.Generate(
            PAGE + "\n" + (looseFirst ? loose + "\n" + strict : strict + "\n" + loose)
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k => k.StartsWith("PageOf", StringComparison.Ordinal)) == 2,
            "two page codecs: " + string.Join(", ", run.Files.Keys)
        );
        var assembly = run.Load();
        foreach (var wire in new[] { "Json", "MessagePack" })
        {
            var strictBody =
                wire == "Json"
                    ? Codecs.Utf8("{\"strict\":{\"item\":null}}")
                    : Convert.FromHexString("9191c0");
            var looseBody =
                wire == "Json"
                    ? Codecs.Utf8("{\"loose\":{\"item\":null}}")
                    : Convert.FromHexString("9191c0");
            var (refused, none) = Codecs.Read(assembly, "HolderBCodec", wire, strictBody);
            Expect.That(
                refused == WireReason.NullNotAllowed && none is null,
                wire + " strict: " + refused.ToCode()
            );
            var (accepted, value) = Codecs.Read(assembly, "HolderACodec", wire, looseBody);
            Expect.That(
                accepted == WireReason.None && value is not null,
                wire + " loose: " + accepted.ToCode()
            );
        }
    }

    // ---- B3: names that collided now stay apart; the generator never throws ----

    [Test]
    public void ListAndCollectionArgumentsGetTheirOwnCodecs()
    {
        var run = Harness.Generate(
            PAGE
                + """
                [DataContract] public sealed record A(
                    [property: DataMember] Page<IReadOnlyList<int>> List,
                    [property: DataMember] Page<IReadOnlyCollection<int>> Collection);
                """
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k => k.StartsWith("PageOf", StringComparison.Ordinal)) == 2,
            "two codecs"
        );
    }

    [Test]
    public void ARecordNamedLikeAMangledGenericDoesNotCollide()
    {
        var run = Harness.Generate(
            PAGE
                + """
                [DataContract] public sealed record PageOfInt32([property: DataMember] int X);
                [DataContract] public sealed record A([property: DataMember] Page<int> P, [property: DataMember] PageOfInt32 Q);
                """
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k => k.StartsWith("PageOfInt32", StringComparison.Ordinal)) == 2,
            "two codecs"
        );
    }

    [Test]
    public void MapsWithStringAndUuidKeysGetTheirOwnCodecs()
    {
        var run = Harness.Generate(
            PAGE
                + """
                [DataContract] public sealed record A(
                    [property: DataMember] Page<IReadOnlyDictionary<string, int>> ByName,
                    [property: DataMember] Page<IReadOnlyDictionary<Guid, int>> ById);
                """
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k => k.StartsWith("PageOf", StringComparison.Ordinal)) == 2,
            "two codecs"
        );
    }

    [Test]
    public void ANestedTypeOfTwoClosuresOfItsContainerGetsTwoCodecs()
    {
        var run = Harness.Generate(
            """
            public sealed class Outer<T> { [DataContract] public sealed record Inner([property: DataMember] int X); }
            [DataContract] public sealed record A(
                [property: DataMember] Outer<int>.Inner I,
                [property: DataMember] Outer<long>.Inner L);
            """
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k => k.StartsWith("Inner", StringComparison.Ordinal)) == 2,
            "two codecs: " + string.Join(", ", run.Files.Keys)
        );
    }

    [Test]
    public void TwoRootsOfOneDtoInListAndCollectionShapeBothGetACodec()
    {
        var run = Harness.Generate(
            """
            [DataContract] public sealed record Dto([property: DataMember] int X);
            public abstract class Roots
            {
                [global::OpenTransport.Serialization.Generated.WireRoots]
                public abstract void Of(IReadOnlyList<Dto> list, IReadOnlyCollection<Dto> collection);
            }
            """
        );
        Clean(run);
        Expect.That(
            run.Files.Keys.Count(k =>
                k.StartsWith("ListOfDto", StringComparison.Ordinal)
                || k.StartsWith("CollectionOfDto", StringComparison.Ordinal)
            ) == 2,
            string.Join(", ", run.Files.Keys)
        );
    }

    [Test]
    public void AnInternalFailureOfTheGeneratorIsADiagnosticNotAnException()
    {
        var compilation = Harness.Compile(
            Harness.Prelude + "[DataContract] public sealed record A([property: DataMember] int X);"
        );
        var result = WireGenerator.Generate(compilation, [null!]);
        Expect.That(
            result.Sources.Count == 0 && result.Diagnostics.Any(d => d.Id == "OTS0027"),
            string.Join("; ", result.Diagnostics.Select(d => d.ToString()))
        );
    }

    // ---- B4: recursion through unions, in any declaration order ----

    private const string EXPR = """
        [DataContract] [KnownType(typeof(Lit))] [KnownType(typeof(Add))] public abstract record Expr;
        [DataContract] public sealed record Lit([property: DataMember] int Value) : Expr;
        [DataContract] public sealed record Add([property: DataMember] Expr Left, [property: DataMember] Expr Right) : Expr;
        """;

    [Test]
    public void ARecursiveUnionGeneratesAndRoundTrips()
    {
        var run = Harness.Generate(EXPR);
        Clean(run);
        var assembly = run.Load();
        const string json =
            "{\"$type\":\"add\",\"left\":{\"$type\":\"lit\",\"value\":1},\"right\":{\"$type\":\"add\",\"left\":{\"$type\":\"lit\",\"value\":2},\"right\":{\"$type\":\"lit\",\"value\":3}}}";
        foreach (var wire in new[] { "Json", "MessagePack" })
        {
            var body = Codecs.Utf8(json);
            if (wire == "MessagePack")
            {
                var (_, tree) = Codecs.Read(assembly, "ExprCodec", "Json", body);
                body = Codecs.Write(assembly, "ExprCodec", "MessagePack", tree).Bytes;
            }

            var (reason, value) = Codecs.Read(assembly, "ExprCodec", wire, body);
            Expect.That(
                reason == WireReason.None && value is not null,
                wire + ": " + reason.ToCode()
            );
            var (written, again) = Codecs.Write(assembly, "ExprCodec", wire, value);
            Expect.That(
                written == WireReason.None && again.AsSpan().SequenceEqual(body),
                wire + " writes the same bytes"
            );
        }

        var chain =
            string.Concat(
                Enumerable.Repeat(
                    "{\"$type\":\"add\",\"left\":{\"$type\":\"lit\",\"value\":1},\"right\":",
                    65
                )
            )
            + "{\"$type\":\"lit\",\"value\":1}"
            + new string('}', 65);
        var (deep, _) = Codecs.Read(assembly, "ExprCodec", "Json", Codecs.Utf8(chain));
        Expect.That(deep == WireReason.Depth, "65 nested adds: " + deep.ToCode());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void AUnionReachedThroughAnObjectGeneratesInEitherOrder(bool unionFirst)
    {
        var union = """
            [DataContract] [KnownType(typeof(C1))] public abstract record U;
            [DataContract] public sealed record C1([property: DataMember] A Inner) : U;
            """;
        var obj = "[DataContract] public sealed record A([property: DataMember] U? Next);";
        var run = Harness.Generate(unionFirst ? union + "\n" + obj : obj + "\n" + union);
        Clean(run);
        foreach (var name in new[] { "UCodec.g.cs", "C1Codec.g.cs", "ACodec.g.cs" })
        {
            Expect.That(run.Files.ContainsKey(name), "no " + name);
        }

        var assembly = run.Load();
        var (reason, value) = Codecs.Read(
            assembly,
            "UCodec",
            "Json",
            Codecs.Utf8(
                "{\"$type\":\"c1\",\"inner\":{\"next\":{\"$type\":\"c1\",\"inner\":{\"next\":null}}}}"
            )
        );
        Expect.That(reason == WireReason.None && value is not null, reason.ToCode());
    }

    // ---- B5: code that does not compile becomes correct code or a diagnostic ----

    [Test]
    public void KeywordMemberNamesAreEscaped()
    {
        var run = Harness.Generate(
            "[DataContract] public sealed record K { [DataMember] public required int @event { get; init; } [DataMember] public required string @class { get; init; } }"
        );
        Clean(run);
        var assembly = run.Load();
        var (reason, value) = Codecs.Read(
            assembly,
            "KCodec",
            "Json",
            Codecs.Utf8("{\"class\":\"c\",\"event\":1}")
        );
        Expect.That(reason == WireReason.None && value is not null, reason.ToCode());
    }

    [Test]
    public void ConstructorParametersThatDifferOnlyByCaseAreBoundByName()
    {
        var run = Harness.Generate(
            "[DataContract] public sealed record R([property: DataMember] int AB, [property: DataMember] string Ab);"
        );
        Clean(run);
        var assembly = run.Load();
        var (reason, value) = Codecs.Read(
            assembly,
            "RCodec",
            "Json",
            Codecs.Utf8("{\"aB\":7,\"ab\":\"x\"}")
        );
        Expect.That(reason == WireReason.None && value is not null, reason.ToCode());
        var type = value!.GetType();
        Expect.That(
            (int)type.GetProperty("AB")!.GetValue(value)! == 7
                && (string)type.GetProperty("Ab")!.GetValue(value)! == "x",
            "each member got its own value"
        );
    }

    [Test]
    public void ARequiredMemberBoundByAConstructorStillCompiles()
    {
        var run = Harness.Generate(
            "[DataContract] public sealed record Q { public Q(int a) { A = a; } [DataMember] public required int A { get; init; } }"
        );
        Clean(run);
        var (reason, _) = Codecs.Read(run.Load(), "QCodec", "Json", Codecs.Utf8("{\"a\":5}"));
        Expect.That(reason == WireReason.None, reason.ToCode());
    }

    [Test]
    public void AUserTypeNamedLikeABclTypeDoesNotCaptureTheGeneratedCode()
    {
        var run = Harness.GenerateRaw(
            """
            using System.Collections.Generic;
            using System.Runtime.Serialization;
            [DataContract] public sealed record Array([property: DataMember] int X);
            [DataContract] public sealed record Guid([property: DataMember] int X);
            [DataContract] public sealed record List([property: DataMember] int X);
            [DataContract] public sealed record WireReason([property: DataMember] int X);
            [DataContract] public sealed record M(
                [property: DataMember] IReadOnlyDictionary<string, int> Map,
                [property: DataMember] IReadOnlyList<int> Items,
                [property: DataMember] Array A, [property: DataMember] Guid G, [property: DataMember] List L, [property: DataMember] WireReason W);
            """
        );
        Clean(run);
    }

    [Test]
    public void ABaseMemberAndADerivedMemberWithTheSameNameAndANegativeOrderAreReportedNotThrown()
    {
        var run = Harness.Generate(
            """
            [DataContract] public abstract record Base { [DataMember] public required int X { get; init; } }
            [DataContract] public sealed record A : Base { [DataMember(Order = -1)] public required int x { get; init; } }
            """
        );
        Expect.That(run.GeneratorDiagnostics.All(d => d.Id != "CS8785"), "the generator threw");
        Expect.That(
            run.OtsIds.Contains("OTS0017") && run.OtsIds.Contains("OTS0018"),
            string.Join(", ", run.OtsIds)
        );
    }

    [Test]
    public void ATypeTheGeneratedCodeCannotNameIsADiagnostic()
    {
        var hiddenEnum = Harness.Generate(
            """
            public static class Outer { [DataContract] private enum Hidden { [EnumMember] A = 1 } public static void Use() { } }
            [DataContract] public sealed record R { [DataMember] public required Hidden H { get; init; } }
            """
        );
        Expect.That(hiddenEnum.GeneratorDiagnostics.All(d => d.Id != "CS8785"), "threw");
        var privateRecord = Harness.Generate(
            """
            public static class Outer { [DataContract] private sealed record Hidden([property: DataMember] int X); public sealed record Holder([property: DataMember] int Y); }
            [DataContract] public sealed record R([property: DataMember] int Z);
            """
        );
        Expect.That(
            privateRecord.OtsIds.Contains("OTS0025"),
            "private record: " + Describe(privateRecord)
        );
        var fileLocal = Harness.GenerateRaw(
            """
            using System.Runtime.Serialization;
            [DataContract] file sealed record F([property: DataMember] int X);
            """
        );
        Expect.That(fileLocal.OtsIds.Contains("OTS0025"), "file-local: " + Describe(fileLocal));
        Expect.That(hiddenEnum.OtsIds.Contains("OTS0025"), "hidden enum: " + Describe(hiddenEnum));
    }

    [Test]
    public void APrivateGetterIsADiagnostic()
    {
        var run = Harness.Generate(
            "[DataContract] public sealed record A { [DataMember] public int X { private get; init; } }"
        );
        Expect.That(run.OtsIds.Contains("OTS0022"), Describe(run));
        Expect.That(
            run.Files.Keys.All(k => !k.EndsWith("Codec.g.cs", StringComparison.Ordinal)),
            "emitted code"
        );
    }

    // ---- B6: nothing generated is visible to another assembly ----

    [Test]
    public void TwoAssembliesWithInternalsVisibleToBothUseTheGeneratorWithoutAWarning()
    {
        var first = Harness.GenerateRaw(
            Harness.Prelude
                + """
                [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Second")]
                [DataContract] public sealed record One([property: DataMember] int X);
                public abstract class Roots { [global::OpenTransport.Serialization.Generated.WireRoots] public abstract void Of(IReadOnlyList<One> list); }
                """,
            "First"
        );
        Clean(first);
        var second = Harness.GenerateRaw(
            Harness.Prelude
                + """
                [DataContract] public sealed record Two([property: DataMember] int X);
                public abstract class Roots2 { [global::OpenTransport.Serialization.Generated.WireRoots] public abstract void Of(IReadOnlyList<Two> list); }
                """,
            "Second",
            [first.Reference()]
        );
        Expect.That(second.CompileProblems.Count == 0, Describe(second));
    }

    // ---- round 2: a generic that grows without bound is a diagnostic, not a stack overflow ----

    [Test]
    public void AnExpandingGenericIsADiagnosticAndTheWalkReturns()
    {
        var run = Harness.Generate(
            """
            [DataContract] public sealed record Box<T>([property: DataMember] T Value, [property: DataMember] Box<Box<T>>? Next);
            [DataContract] public sealed record Holder([property: DataMember] Box<int> B);
            """
        );
        Expect.That(run.OtsIds.Contains("OTS0028"), string.Join(", ", run.OtsIds));
        Expect.That(run.GeneratorDiagnostics.All(d => d.Id != "CS8785"), "the generator threw");
        Expect.That(
            run.Files.Keys.All(k => !k.EndsWith("Codec.g.cs", StringComparison.Ordinal)),
            "emitted code"
        );
    }

    [Test]
    public void ALegitimateNestingOfGenericsStillGenerates()
    {
        var run = Harness.Generate(
            PAGE
                + """
                [DataContract] public sealed record Holder([property: DataMember] Page<Page<Page<Page<Page<IReadOnlyList<Page<int>>>>>>> Deep);
                """
        );
        Clean(run);
        Expect.That(run.OtsIds.Count == 0, string.Join(", ", run.OtsIds));
    }
}
