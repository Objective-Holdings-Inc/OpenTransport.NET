// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>The outcome of running the generator over one source text.</summary>
internal sealed class Run(
    Compilation output,
    ImmutableArray<Diagnostic> generatorDiagnostics,
    GeneratorDriverRunResult result
)
{
    /// <summary>The compilation with the generated trees added.</summary>
    internal Compilation Output { get; } = output;

    /// <summary>What the generator reported.</summary>
    internal ImmutableArray<Diagnostic> GeneratorDiagnostics { get; } = generatorDiagnostics;

    /// <summary>The text of every generated file, by its hint name.</summary>
    internal IReadOnlyDictionary<string, string> Files { get; } =
        result
            .Results.SelectMany(r => r.GeneratedSources)
            .ToDictionary(s => s.HintName, s => s.SourceText.ToString());

    /// <summary>The output compilation emitted and loaded, so the generated codecs can be run.</summary>
    internal Assembly Load()
    {
        using var stream = new MemoryStream();
        var result = Output.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                string.Join(
                    "\n",
                    result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                )
            );
        }

        stream.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(stream);
    }

    /// <summary>The output compilation as a reference for another compilation.</summary>
    internal MetadataReference Reference()
    {
        using var stream = new MemoryStream();
        var result = Output.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                string.Join(
                    "\n",
                    result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                )
            );
        }

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    /// <summary>The ids of the <c>OTS</c> diagnostics the generator reported, in order.</summary>
    internal IReadOnlyList<string> OtsIds =>
        [
            .. GeneratorDiagnostics
                .Where(d => d.Id.StartsWith("OTS", StringComparison.Ordinal))
                .Select(d => d.Id),
        ];

    /// <summary>Every warning and error of the output compilation: the contract source and the generated code together.</summary>
    internal IReadOnlyList<Diagnostic> CompileProblems =>
        [.. Output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning)];
}

/// <summary>Builds compilations from source text and runs the generator over them, with the Roslyn generator driver.</summary>
internal static class Harness
{
    private const string PRELUDE = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.Serialization;
        using OpenTransport.Serialization;

        """;

    private static readonly MetadataReference[] _references = References();

    /// <summary>Runs the generator over <paramref name="source"/> with the usual usings in front of it.</summary>
    internal static Run Generate(string source) => GenerateRaw(PRELUDE + source);

    /// <summary>The build properties that turn the catalog on, as the package's targets hand them to the generator.</summary>
    internal static IReadOnlyDictionary<string, string> CatalogProperties(
        string title = "Test API",
        string version = "1.0"
    ) =>
        new Dictionary<string, string>
        {
            ["build_property.OpenTransportCatalog"] = "true",
            ["build_property.OpenTransportCatalogTitle"] = title,
            ["build_property.OpenTransportCatalogVersion"] = version,
        };

    /// <summary>Runs the generator with the catalog on, over <paramref name="source"/> with the usual usings in front of it.</summary>
    internal static Run GenerateCatalog(
        string source,
        IReadOnlyDictionary<string, string>? properties = null
    ) => GenerateRaw(PRELUDE + source, buildProperties: properties ?? CatalogProperties());

    /// <summary>The usings that <see cref="Generate"/> puts in front of a source.</summary>
    internal static string Prelude => PRELUDE;

    /// <summary>Contract sources for a catalog: <see cref="CatalogDiagnosticCases.InNamespace"/> with the usual usings.</summary>
    internal static string Contracts(string source) =>
        CatalogDiagnosticCases.InNamespace(PRELUDE, source);

    /// <summary>Runs the generator over <paramref name="source"/> exactly as given.</summary>
    internal static Run GenerateRaw(
        string source,
        string? name = null,
        IEnumerable<MetadataReference>? extraReferences = null,
        IReadOnlyDictionary<string, string>? buildProperties = null,
        IEnumerable<(string Name, string Text)>? extraSources = null,
        string sourceFile = "source.cs"
    )
    {
        var compilation = Compile(source, name, extraReferences, extraSources, sourceFile);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SerializationGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions,
            optionsProvider: buildProperties is null ? null : new BuildProperties(buildProperties)
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var diagnostics
        );
        return new Run(output, diagnostics, driver.GetRunResult());
    }

    /// <summary>A compilation of <paramref name="source"/> that nothing has been generated for.</summary>
    internal static CSharpCompilation Compile(
        string source,
        string? name = null,
        IEnumerable<MetadataReference>? extraReferences = null,
        IEnumerable<(string Name, string Text)>? extraSources = null,
        string sourceFile = "source.cs"
    )
    {
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(source, ParseOptions, sourceFile),
        };
        if (extraSources is not null)
        {
            foreach (var (file, text) in extraSources)
            {
                trees.Add(CSharpSyntaxTree.ParseText(text, ParseOptions, file));
            }
        }

        return CSharpCompilation.Create(
            name ?? "Contracts" + Guid.NewGuid().ToString("N"),
            trees,
            [.. _references, .. extraReferences ?? []],
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    private static CSharpParseOptions ParseOptions { get; } = new(LanguageVersion.Latest);

    private static MetadataReference[] References()
    {
        var platform = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return
        [
            .. platform
                .Split(Path.PathSeparator)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p)),
        ];
    }
}
