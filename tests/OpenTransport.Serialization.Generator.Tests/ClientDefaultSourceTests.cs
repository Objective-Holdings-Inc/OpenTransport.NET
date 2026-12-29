// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;
using System.Text.Json;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>
/// OT-CAT-110 sources of a marked member: the property initializer and every non-implicit constructor parameter of the
/// same name. Unequal constants are refused; equal constants, including across partial files in either order, agree.
/// </summary>
internal sealed class ClientDefaultSourceTests
{
    private static string Messages(Run run) =>
        string.Join(
            "\n",
            run.GeneratorDiagnostics.Select(d =>
                d.Id + "|" + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            )
        );

    [Test]
    public void EqualPropertyAndConstructorDefaultsWriteTheConstant()
    {
        var catalog = Written(
            """
            [DataContract]
            public sealed record A
            {
                [DataMember, ClientDefault]
                public required int X { get; init; } = 7;
                public A(int X = 7) { }
            }
            """
        );
        Expect.That(MemberDefault(catalog, "A", "x") == "7", catalog);
    }

    [Test]
    public void EqualDefaultsOnTwoConstructorsWriteTheConstant()
    {
        var catalog = Written(
            """
            [DataContract]
            public sealed record A
            {
                [DataMember, ClientDefault]
                public required int X { get; init; }
                public A(int X = 7) { }
                public A(string name, int X = 7) { }
            }
            """
        );
        Expect.That(MemberDefault(catalog, "A", "x") == "7", catalog);
    }

    [Test]
    [Arguments("a.cs", "b.cs")]
    [Arguments("b.cs", "a.cs")]
    public void PartialFilesWithUnequalDefaultsAreRefusedInEitherOrder(string first, string second)
    {
        var files = PartialFiles(property: 7, parameter: 1);
        var run = GeneratePartials(files[first], files[second], first, second);
        Expect.That(
            Messages(run)
                == "OTS0036|client-default-not-constant: 'A.X' has more than one constant default (constructor parameter 1, property initializer 7) (OT-CAT-110)",
            Messages(run)
        );
        Expect.That(!run.Files.ContainsKey("OpenTransportCatalog.g.cs"), "a catalog was emitted");
    }

    [Test]
    [Arguments("a.cs", "b.cs")]
    [Arguments("b.cs", "a.cs")]
    public void PartialFilesWithEqualDefaultsWriteTheConstantInEitherOrder(
        string first,
        string second
    )
    {
        var files = PartialFiles(property: 7, parameter: 7);
        var run = GeneratePartials(files[first], files[second], first, second);
        Expect.That(run.GeneratorDiagnostics.Length == 0, Messages(run));
        Expect.That(
            MemberDefault(CatalogWriterTests.Extract(run), "A", "x") == "7",
            "the constant"
        );
    }

    private static Run GeneratePartials(
        string firstText,
        string secondText,
        string firstName,
        string secondName
    ) =>
        Harness.GenerateRaw(
            firstText,
            extraSources: [(secondName, secondText)],
            buildProperties: Harness.CatalogProperties(),
            sourceFile: firstName
        );

    private static System.Collections.Generic.Dictionary<string, string> PartialFiles(
        int property,
        int parameter
    )
    {
        var propertyText = property.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var parameterText = parameter.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new()
        {
            ["a.cs"] =
                Harness.Prelude
                + $$"""
                    [DataContract]
                    internal sealed partial record A
                    {
                        [DataMember, ClientDefault]
                        public required int X { get; init; } = {{propertyText}};
                    }
                    """,
            ["b.cs"] =
                Harness.Prelude
                + $$"""
                    internal sealed partial record A
                    {
                        public A(int X = {{parameterText}}) { }
                    }
                    """,
        };
    }

    private static string Written(string source)
    {
        var run = Harness.GenerateRaw(
            Harness.Prelude + source,
            buildProperties: Harness.CatalogProperties()
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics.Select(d => d.ToString()))
        );
        return CatalogWriterTests.Extract(run);
    }

    private static string MemberDefault(string catalog, string type, string member)
    {
        using var document = JsonDocument.Parse(catalog);
        var entry = document
            .RootElement.GetProperty("types")
            .EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == type);
        return entry
            .GetProperty("members")
            .EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == member)
            .GetProperty("clientDefault")
            .GetRawText();
    }
}
