using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

/// <summary>
/// Generated code names every type as <c>global::Namespace.Type</c>. Two references, a source type of the same name or an
/// assembly behind an extern alias make that name mean something else; each such type is one <c>OTSV0007</c>.
/// </summary>
internal sealed class EmittedTypeNames
{
    private readonly Compilation _compilation;
    private readonly SemanticModel _model;
    private readonly CancellationToken _cancellationToken;
    private readonly HashSet<ITypeSymbol> _types = new(SymbolEqualityComparer.Default);
    private readonly HashSet<WireObject> _objects = [];
    private readonly HashSet<WireUnion> _unions = [];
    private readonly SortedSet<string> _faults = new(StringComparer.Ordinal);

    private EmittedTypeNames(Compilation compilation, CancellationToken cancellationToken)
    {
        _compilation = compilation;
        _cancellationToken = cancellationToken;

        // A tree of the generator itself: it has no using directive that could change what a name means.
        _model = compilation.GetSemanticModel(
            compilation.SyntaxTrees.First(t =>
                t.FilePath.EndsWith("WireRootsAttribute.g.cs", StringComparison.Ordinal)
            )
        );
    }

    internal static IReadOnlyList<Diagnostic> Check(
        Compilation compilation,
        IReadOnlyList<CatalogServiceInput> composed,
        IReadOnlyList<CatalogServiceInput> contributors,
        GenerationResult result,
        CancellationToken cancellationToken
    )
    {
        var names = new EmittedTypeNames(compilation, cancellationToken);
        foreach (var root in result.Roots)
        {
            names.Visit(root.Node);
        }

        foreach (var service in composed)
        {
            foreach (var op in service.Operations)
            {
                names.Operation(op);
                names.Type(((IMethodSymbol)op.Symbol!).ContainingType);
            }

            foreach (var hub in service.Hubs)
            {
                names.Type(hub.Symbol as ITypeSymbol);
                if (hub.Record is { } record)
                {
                    names.Type(record.RecordType);
                    names.Type(record.PatchType);
                    names.RecordHandler((INamedTypeSymbol)hub.Symbol!);
                }

                foreach (var op in hub.Operations)
                {
                    names.Operation(op);
                    if (op.Symbol is IMethodSymbol method)
                    {
                        names.Type(ServerDispatchEmitter.InvocationTargetType(method));
                    }
                }
            }

            names.Planned(service);
        }

        foreach (var (hub, type) in ServerDispatchEmitter.PushHubs(contributors))
        {
            names.Type(type);
            foreach (var op in hub.Operations.Where(o => o.Shape == "push"))
            {
                names.Operation(op);
            }
        }

        return
        [
            .. names._faults.Select(message =>
                Diagnostic.Create(OtsvDiagnostics.AmbiguousTypeName, Location.None, message)
            ),
        ];
    }

    private void Operation(CatalogOperationInput op)
    {
        foreach (var parameter in op.Parameters)
        {
            Type(parameter.Type);
        }

        Type(op.Request);
        Type(op.Response);
    }

    private void RecordHandler(INamedTypeSymbol hub)
    {
        var definition = _compilation.GetTypeByMetadataName(
            "OpenTransport.Session.IRecordHubHandler`2"
        );
        foreach (var implemented in hub.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, definition))
            {
                Type(implemented);
            }
        }
    }

    private void Visit(WireNode? node)
    {
        if (node is null)
        {
            return;
        }

        _cancellationToken.ThrowIfCancellationRequested();
        Type(node.Type);
        Visit(node.Key);
        Visit(node.Item);
        Visit(node.Contract);
        Type(node.Enumeration?.Symbol);
        if (node.Union is { } union && _unions.Add(union))
        {
            Type(union.Symbol);
            foreach (var unionCase in union.Cases)
            {
                Visit(unionCase.Contract);
            }
        }
    }

    private void Visit(WireObject? contract)
    {
        if (contract is null || !_objects.Add(contract))
        {
            return;
        }

        Type(contract.Symbol);
        foreach (var member in contract.Members)
        {
            Visit(member.Node);
        }
    }

    private void Type(ITypeSymbol? type)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        while (type is IArrayTypeSymbol array)
        {
            type = array.ElementType;
        }

        if (
            type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
        )
        {
            type = nullable.TypeArguments[0];
        }

        if (
            type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } named
            || named.SpecialType != SpecialType.None
            || !_types.Add(named)
        )
        {
            return;
        }

        foreach (var argument in named.TypeArguments)
        {
            Type(argument);
        }

        var name = named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var info = _model.GetSpeculativeSymbolInfo(
            0,
            SyntaxFactory.ParseTypeName(name),
            SpeculativeBindingOption.BindAsTypeOrNamespace
        );
        if (SymbolEqualityComparer.Default.Equals(info.Symbol, named))
        {
            return;
        }

        string found;
        if (info.Symbol is { } resolved)
        {
            found = "the name resolves to the type in " + Assemblies([resolved]);
        }
        else if (info.CandidateSymbols.Length > 0)
        {
            found =
                "the name does not resolve; candidates are in " + Assemblies(info.CandidateSymbols);
        }
        else
        {
            found =
                "it is not reachable through 'global::' (referenced only through an extern alias)";
        }

        _faults.Add(
            "'"
                + name
                + "' of assembly '"
                + named.ContainingAssembly.Identity.GetDisplayName()
                + "' cannot be named by generated code: "
                + found
        );
    }

    private static string Assemblies(IEnumerable<ISymbol> symbols) =>
        string.Join(
            " and ",
            symbols
                .Select(s => s.ContainingAssembly?.Identity.GetDisplayName())
                .Where(n => n is not null)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .Select(n => "assembly '" + n + "'")
        );

    private void Planned(CatalogServiceInput service)
    {
        foreach (var name in ServerDispatchEmitter.PlannedTypes(_compilation, service))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            foreach (var hit in _compilation.GetTypesByMetadataName(name))
            {
                if (
                    !SymbolEqualityComparer.Default.Equals(
                        hit.ContainingAssembly,
                        _compilation.Assembly
                    ) && _compilation.IsSymbolAccessibleWithin(hit, _compilation.Assembly)
                )
                {
                    _faults.Add(
                        "generated class 'global::"
                            + name
                            + "' of service '"
                            + service.Id
                            + "' already exists in "
                            + Assemblies([hit])
                    );
                }
            }
        }
    }
}
