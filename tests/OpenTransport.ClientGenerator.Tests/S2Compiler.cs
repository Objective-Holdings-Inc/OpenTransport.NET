using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Generator;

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
        string extraSource = ""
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
        return
        [
            .. generated.Select(d => d.ToString()),
            .. output
                .GetDiagnostics()
                .Where(d => d.Severity >= DiagnosticSeverity.Warning)
                .Select(d => d.ToString()),
        ];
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
        ];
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
