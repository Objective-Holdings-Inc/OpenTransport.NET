using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Generator;
using OpenTransport.Serialization.Generator.Tests;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Compiles generated contract types with the S2 serialization generator, as a consumer's build does: the output must
/// raise no <c>OTS</c> diagnostic and no compiler warning (the documentation is parsed too).
/// </summary>
internal static class S2Compiler
{
    private static readonly MetadataReference[] _references = References();

    /// <summary>The faults of the compilation: <c>OTS</c> diagnostics, then every compiler warning and error.</summary>
    internal static IReadOnlyList<string> Problems(
        IEnumerable<GeneratedFile> files,
        string extraSource = "",
        bool checkOverflow = false
    )
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose);
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Text, options, f.Name))
            .Append(CSharpSyntaxTree.ParseText(extraSource, options, "extra.cs"));
        var compilation = CSharpCompilation.Create(
            "Contracts" + Guid.NewGuid().ToString("N"),
            trees,
            _references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                checkOverflow: checkOverflow
            )
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SerializationGenerator().AsSourceGenerator()],
            parseOptions: options
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var generated
        );
        return
        [
            .. generated.Select(d => d.ToString()),
            .. output
                .GetDiagnostics()
                .Where(d => d.Severity >= DiagnosticSeverity.Warning)
                .Select(d => d.ToString()),
        ];
    }

    /// <summary>Compiles the generated sources and loads the assembly when there are no diagnostics.</summary>
    internal static (Assembly? Assembly, IReadOnlyList<string> Problems) Load(
        IEnumerable<GeneratedFile> files,
        string extraSource = ""
    )
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose);
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Text, options, f.Name))
            .Append(CSharpSyntaxTree.ParseText(extraSource, options, "extra.cs"));
        var compilation = CSharpCompilation.Create(
            "Loaded" + Guid.NewGuid().ToString("N"),
            trees,
            _references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SerializationGenerator().AsSourceGenerator()],
            parseOptions: options
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var generated
        );
        var problems = new List<string>();
        problems.AddRange(generated.Select(d => d.ToString()));
        problems.AddRange(
            output
                .GetDiagnostics()
                .Where(d => d.Severity >= DiagnosticSeverity.Warning)
                .Select(d => d.ToString())
        );
        if (problems.Count > 0)
        {
            return (null, problems);
        }

        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        if (!emit.Success)
        {
            return (
                null,
                [
                    .. emit
                        .Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning)
                        .Select(d => d.ToString()),
                ]
            );
        }

        return (System.Reflection.Assembly.Load(stream.ToArray()), []);
    }

    private static MetadataReference[] References()
    {
        var platform = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return
        [
            .. platform
                .Split(Path.PathSeparator)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p)),
            MetadataReference.CreateFromFile(
                typeof(OpenTransport.Serialization.WireReason).Assembly.Location
            ),
            MetadataReference.CreateFromFile(
                typeof(OpenTransport.Session.SessionClient).Assembly.Location
            ),
        ];
    }

    /// <summary>
    /// Compiles contract sources next to the serialization generator with the catalog on, as a build with the three
    /// <c>OpenTransportCatalog</c> properties does: the catalog the generator wrote (null when it wrote none), every diagnostic
    /// it reported and the output compilation.
    /// </summary>
    internal static (
        string? Catalog,
        IReadOnlyList<string> Diagnostics,
        Compilation Output
    ) Catalog(
        IEnumerable<(string Name, string Text)> sources,
        string title,
        string version,
        string? assemblyName = null
    )
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Diagnose);
        var compilation = CSharpCompilation.Create(
            assemblyName ?? "Contracts" + Guid.NewGuid().ToString("N"),
            sources.Select(f => CSharpSyntaxTree.ParseText(f.Text, options, f.Name)),
            _references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SerializationGenerator().AsSourceGenerator()],
            parseOptions: options,
            optionsProvider: new BuildProperties(
                new Dictionary<string, string>
                {
                    ["build_property.OpenTransportCatalog"] = "true",
                    ["build_property.OpenTransportCatalogTitle"] = title,
                    ["build_property.OpenTransportCatalogVersion"] = version,
                }
            )
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var generated
        );
        var catalog = driver
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Where(g => g.HintName == "OpenTransportCatalog.g.cs")
            .Select(g => ConstantText(g.SourceText.ToString()))
            .FirstOrDefault();
        return (
            catalog,
            [
                .. generated.Select(d => d.ToString()),
                .. output
                    .GetDiagnostics()
                    .Where(d => d.Severity >= DiagnosticSeverity.Warning)
                    .Select(d => d.ToString()),
            ],
            output
        );
    }

    /// <summary>A compilation of one source with the platform references and nothing generated.</summary>
    internal static Compilation Plain(string source) =>
        CSharpCompilation.Create(
            "Plain" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)],
            _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

    /// <summary>The text of the raw string constant of <c>OpenTransportCatalog.g.cs</c>.</summary>
    private static string ConstantText(string source)
    {
        var open = source.IndexOf("Json = \"\"\"", StringComparison.Ordinal);
        var start = source.IndexOf('\n', open, StringComparison.Ordinal) + 1;
        var end = source.LastIndexOf("\n\"\"\";", StringComparison.Ordinal);
        return source.Substring(start, end - start);
    }

    /// <summary>The file names of the codecs the serialization generator writes for these contract sources.</summary>
    internal static IReadOnlyList<string> CodecFiles(IEnumerable<GeneratedFile> files)
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "Codecs" + Guid.NewGuid().ToString("N"),
            files.Select(f => CSharpSyntaxTree.ParseText(f.Text, options, f.Name)),
            _references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SerializationGenerator().AsSourceGenerator()],
            parseOptions: options
        );
        driver = driver.RunGenerators(compilation);
        return
        [
            .. driver
                .GetRunResult()
                .Results.SelectMany(r => r.GeneratedSources)
                .Select(g => g.HintName)
                .Where(n => n.EndsWith("Codec.g.cs", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Every type and member the generated sources declare (the namespace of the contract types only), sorted: the set a
    /// catalog text must never change.
    /// </summary>
    internal static IReadOnlyList<string> Declarations(IEnumerable<GeneratedFile> files)
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "Declarations" + Guid.NewGuid().ToString("N"),
            files.Select(f => CSharpSyntaxTree.ParseText(f.Text, options, f.Name)),
            _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var found = new List<string>();
        Walk(compilation.GlobalNamespace, found);
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static void Walk(INamespaceOrTypeSymbol container, List<string> found)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceSymbol ns)
            {
                if (ns.Locations.Any(l => l.IsInSource))
                {
                    Walk(ns, found);
                }
            }
            else if (member is INamedTypeSymbol type && type.Locations.Any(l => l.IsInSource))
            {
                found.Add("type " + type.ToDisplayString());
                foreach (var inner in type.GetMembers().Where(m => !m.IsImplicitlyDeclared))
                {
                    found.Add($"  {type.Name}.{inner.Name} {inner.Kind}");
                }

                Walk(type, found);
            }
        }
    }
}
