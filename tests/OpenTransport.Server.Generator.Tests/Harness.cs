using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.OpenApi;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class CompiledLibrary(
    string assemblyName,
    byte[] peBytes,
    MetadataReference reference
)
{
    internal string AssemblyName { get; } = assemblyName;

    internal byte[] PeBytes { get; } = peBytes;

    internal MetadataReference Reference { get; } = reference;

    /// <summary>The reference behind an <c>extern alias</c> only: <c>global::</c> does not reach its types.</summary>
    internal MetadataReference Aliased(string alias) =>
        Reference.WithAliases(ImmutableArray.Create(alias));
}

internal sealed class ServerRun(
    Compilation output,
    ImmutableArray<Diagnostic> generatorDiagnostics,
    GeneratorDriverRunResult result
)
{
    internal Compilation Output { get; } = output;

    internal ImmutableArray<Diagnostic> GeneratorDiagnostics { get; } = generatorDiagnostics;

    internal IReadOnlyDictionary<string, string> Files { get; } =
        result
            .Results.SelectMany(r => r.GeneratedSources)
            .ToDictionary(s => s.HintName, s => s.SourceText.ToString());

    internal IReadOnlyList<Diagnostic> CompileProblems =>
        [.. Output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning)];

    internal IReadOnlyList<string> DiagnosticIds => [.. GeneratorDiagnostics.Select(d => d.Id)];

    internal Assembly Load() => Load([]);

    /// <summary>Emits this run, generated code included, as a library another compilation references.</summary>
    internal CompiledLibrary ToLibrary()
    {
        if (GeneratorDiagnostics.Length > 0)
        {
            throw new InvalidOperationException(string.Join("\n", GeneratorDiagnostics));
        }

        var bytes = Emit();
        return new CompiledLibrary(
            Output.AssemblyName!,
            bytes,
            MetadataReference.CreateFromImage(bytes)
        );
    }

    private byte[] Emit()
    {
        using var stream = new MemoryStream();
        var emit = Output.Emit(stream);
        if (!emit.Success)
        {
            throw new InvalidOperationException(
                string.Join(
                    "\n",
                    emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                )
            );
        }

        return stream.ToArray();
    }

    internal Assembly Load(IReadOnlyList<CompiledLibrary> dependencies)
    {
        using var stream = new MemoryStream(Emit());
        var context = new AssemblyLoadContext(
            "ServerCatalog-" + Guid.NewGuid().ToString("N"),
            isCollectible: true
        );
        foreach (var dep in dependencies)
        {
            using var depStream = new MemoryStream(dep.PeBytes);
            context.LoadFromStream(depStream);
        }

        return context.LoadFromStream(stream);
    }

    internal string ReadCatalogJson(IReadOnlyList<CompiledLibrary>? dependencies = null)
    {
        var assembly = dependencies is null ? Load() : Load(dependencies);
        var catalogType =
            assembly.GetType("OpenTransport.Serialization.Generated.OpenTransportCatalog")
            ?? throw new InvalidOperationException("OpenTransportCatalog was not generated.");
        var field =
            catalogType.GetField(
                "Json",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            ) ?? throw new InvalidOperationException("OpenTransportCatalog.Json was not found.");
        return (string)field.GetRawConstantValue()!;
    }
}

internal static class ServerHarness
{
    private const string PRELUDE = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Session;

        """;

    private static readonly MetadataReference[] _references = BuildReferences();

    internal static IReadOnlyDictionary<string, string> CatalogProperties(
        string title = "Test Server API",
        string version = "1.0"
    ) =>
        new Dictionary<string, string>
        {
            ["build_property.OpenTransportCatalog"] = "true",
            ["build_property.OpenTransportCatalogTitle"] = title,
            ["build_property.OpenTransportCatalogVersion"] = version,
        };

    internal static ServerRun GenerateCatalog(
        string source,
        IReadOnlyDictionary<string, string>? properties = null,
        IEnumerable<MetadataReference>? extraReferences = null,
        bool includeSessionRest = true,
        bool includeDi = true,
        string? assemblyName = null,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary
    ) =>
        GenerateRaw(
            [PRELUDE + source],
            properties ?? CatalogProperties(),
            extraReferences,
            includeSessionRest,
            includeDi,
            assemblyName,
            outputKind
        );

    internal static ServerRun GenerateCatalogFiles(
        IReadOnlyList<string> sources,
        IReadOnlyDictionary<string, string>? properties = null,
        IEnumerable<MetadataReference>? extraReferences = null,
        bool includeSessionRest = true,
        bool includeDi = true,
        string? assemblyName = null
    ) =>
        GenerateRaw(
            [.. sources.Select(s => PRELUDE + s)],
            properties ?? CatalogProperties(),
            extraReferences,
            includeSessionRest,
            includeDi,
            assemblyName
        );

    internal static MetadataReference CompileLibrary(
        string source,
        string assemblyName,
        IEnumerable<MetadataReference>? extraReferences = null
    ) => CompileLibraryWithBytes(source, assemblyName, extraReferences).Reference;

    internal static CompiledLibrary CompileLibraryWithBytes(
        string source,
        string assemblyName,
        IEnumerable<MetadataReference>? extraReferences = null
    )
    {
        var tree = CSharpSyntaxTree.ParseText(
            PRELUDE + source,
            new CSharpParseOptions(LanguageVersion.Preview)
        );
        IEnumerable<MetadataReference> references = extraReferences is null
            ? _references
            : [.. _references, .. extraReferences];
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            throw new InvalidOperationException(
                string.Join(
                    "\n",
                    emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                )
            );
        }

        var bytes = stream.ToArray();
        return new CompiledLibrary(assemblyName, bytes, MetadataReference.CreateFromImage(bytes));
    }

    internal static (CatalogModel Model, string OpenApiJson) ValidateCatalogAndOpenApi(string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        var result = CatalogReader.Read(utf8, ServicesMode.Generate);
        if (result.Findings.Count > 0 || result.Model is null)
        {
            var details = string.Join(
                "\n",
                result.Findings.Select(f => $"{f.Code} @ {f.Path}: {f.Message}")
            );
            throw new InvalidOperationException(
                "CatalogReader refused generated catalog:\n" + details + "\n\nCatalog:\n" + json
            );
        }

        var openApiBytes = OpenApiEmitter.Emit(utf8);
        var openApiJson = Encoding.UTF8.GetString(openApiBytes);
        return (result.Model, openApiJson);
    }

    private static ServerRun GenerateRaw(
        IReadOnlyList<string> sources,
        IReadOnlyDictionary<string, string>? buildProperties,
        IEnumerable<MetadataReference>? extraReferences,
        bool includeSessionRest = true,
        bool includeDi = true,
        string? assemblyName = null,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary
    )
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s, parse)).ToArray();
        IEnumerable<MetadataReference> references = extraReferences is null
            ? _references
            : [.. _references, .. extraReferences];
        if (!includeSessionRest)
        {
            references = references.Where(static r =>
                r.Display is null
                || r.Display.IndexOf(
                    "OpenTransport.Session.Rest",
                    StringComparison.OrdinalIgnoreCase
                ) < 0
            );
        }

        if (!includeDi)
        {
            references = references.Where(static r =>
                r.Display is null
                || r.Display.IndexOf(
                    "Microsoft.Extensions.DependencyInjection",
                    StringComparison.OrdinalIgnoreCase
                ) < 0
            );
        }

        var compilation = CSharpCompilation.Create(
            assemblyName ?? ("ServerCatalogTestAssembly_" + Guid.NewGuid().ToString("N")),
            trees,
            references,
            new CSharpCompilationOptions(
                outputKind,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        var generator = new ServerCatalogGenerator().AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator],
            optionsProvider: buildProperties is null
                ? null
                : new TestOptionsProvider(buildProperties),
            parseOptions: parse
        );
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var diagnostics
        );
        return new ServerRun(output, diagnostics, driver.GetRunResult());
    }

    private static MetadataReference[] BuildReferences()
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(
            Path.PathSeparator
        );
        var refs = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in tpa)
        {
            refs[path] = MetadataReference.CreateFromFile(path);
        }

        foreach (
            var type in new[]
            {
                typeof(DataContractAttribute),
                typeof(WireReason),
                typeof(OpenTransportServiceAttribute),
            }
        )
        {
            var location = type.Assembly.Location;
            if (!string.IsNullOrEmpty(location))
            {
                refs[location] = MetadataReference.CreateFromFile(location);
            }
        }

        return [.. refs.Values];
    }

    private sealed class TestOptionsProvider(IReadOnlyDictionary<string, string> global)
        : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _global = new TestOptions(global);

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => TestOptions.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
            TestOptions.Empty;
    }

    private sealed class TestOptions(IReadOnlyDictionary<string, string> values)
        : AnalyzerConfigOptions
    {
        internal static readonly TestOptions Empty = new(new Dictionary<string, string>());

        public override bool TryGetValue(string key, out string value) =>
            values.TryGetValue(key, out value!);
    }
}
