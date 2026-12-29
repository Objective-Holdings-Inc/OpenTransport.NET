using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

/// <summary>
/// The cross-assembly composition rules: a service declared here or named by <c>[assembly: OpenTransportImport]</c> is
/// composed, and only the imported assemblies are composed from.
/// </summary>
public sealed partial class ServerCatalogGenerator
{
    private const string IMPORT_ATTR = "OpenTransport.Session.OpenTransportImportAttribute";

    internal static List<Import> ReadImports(
        Compilation compilation,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken
    )
    {
        var declared = new List<Import>();
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attribute.AttributeClass?.ToDisplayString() != IMPORT_ATTR)
            {
                continue;
            }

            var location =
                attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
                ?? Location.None;
            if (
                attribute.ConstructorArguments.Length != 2
                || ImportedType(attribute.ConstructorArguments[0]) is not { } service
                || ImportedType(attribute.ConstructorArguments[1]) is not { } marker
            )
            {
                AddImport(
                    diagnostics,
                    OtsvDiagnostics.InvalidImport,
                    location,
                    "[assembly: OpenTransportImport] requires a service type and an assembly marker type; neither may be null, unresolved or an open generic"
                );
                continue;
            }

            if (FindAttribute(service, SERVICE_ATTR) is null)
            {
                AddImport(
                    diagnostics,
                    OtsvDiagnostics.InvalidImport,
                    location,
                    "'" + service.ToDisplayString() + "' is not marked [OpenTransportService]"
                );
                continue;
            }

            if (
                SymbolEqualityComparer.Default.Equals(
                    marker.ContainingAssembly,
                    compilation.Assembly
                )
            )
            {
                AddImport(
                    diagnostics,
                    OtsvDiagnostics.InvalidImport,
                    location,
                    "marker '"
                        + marker.ToDisplayString()
                        + "' is declared in this compilation; an import names a referenced assembly"
                );
                continue;
            }

            declared.Add(new Import(service, marker.ContainingAssembly, location));
        }

        var imports = new List<Import>(declared.Count);
        foreach (
            var import in declared
                .OrderBy(
                    i => i.Service.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    StringComparer.Ordinal
                )
                .ThenBy(
                    i => i.Service.ContainingAssembly.Identity.GetDisplayName(),
                    StringComparer.Ordinal
                )
                .ThenBy(i => i.Assembly.Identity.GetDisplayName(), StringComparer.Ordinal)
        )
        {
            if (
                imports.Any(i =>
                    SymbolEqualityComparer.Default.Equals(i.Service, import.Service)
                    && SymbolEqualityComparer.Default.Equals(i.Assembly, import.Assembly)
                )
            )
            {
                AddImport(
                    diagnostics,
                    OtsvDiagnostics.DuplicateImport,
                    import.Location,
                    "service '"
                        + import.Service.ToDisplayString()
                        + "' already imports assembly '"
                        + import.Assembly.Identity.GetDisplayName()
                        + "'"
                );
                continue;
            }

            imports.Add(import);
        }

        return imports;
    }

    /// <summary>
    /// One message for each referenced assembly and service whose endpoints or hubs nothing composes: neither an import
    /// here nor a referenced assembly. Only a host is told: a compilation that imports, declares a service or is an
    /// executable. A contributor library is not.
    /// </summary>
    internal static ImmutableArray<string> FindUnimported(
        Compilation compilation,
        bool declaresService,
        CancellationToken cancellationToken
    )
    {
        // Invalid and duplicate imports are reported by the composition.
        var imports = ReadImports(compilation, [], cancellationToken);
        var isHost =
            declaresService
            || imports.Count > 0
            || compilation.Options.OutputKind
                is OutputKind.ConsoleApplication
                    or OutputKind.WindowsApplication
                    or OutputKind.WindowsRuntimeApplication;
        var session = compilation.GetTypeByMetadataName(ENDPOINT_ATTR)?.ContainingAssembly;
        if (!isHost || session is null)
        {
            return [];
        }

        // Only an assembly that references the attributes can carry one.
        var assemblies = compilation
            .SourceModule.ReferencedAssemblySymbols.Where(a =>
                a.Modules.Any(m =>
                    m.ReferencedAssemblySymbols.Contains(session, SymbolEqualityComparer.Default)
                )
            )
            .OrderBy(a => a.Identity.GetDisplayName(), StringComparer.Ordinal)
            .ToList();
        var messages = ImmutableArray.CreateBuilder<string>();
        foreach (var assembly in assemblies)
        {
            var types = new List<INamedTypeSymbol>();
            CollectTypes(assembly.GlobalNamespace, types, cancellationToken);
            // Each service with the first of its types that an import line can name, when there is one.
            var missing = new Dictionary<INamedTypeSymbol, INamedTypeSymbol?>(
                SymbolEqualityComparer.Default
            );
            foreach (var type in types)
            {
                if (
                    TargetService(type) is not { } service
                    || imports.Any(i =>
                        SymbolEqualityComparer.Default.Equals(i.Service, service)
                        && SymbolEqualityComparer.Default.Equals(i.Assembly, assembly)
                    )
                )
                {
                    continue;
                }

                if (!missing.TryGetValue(service, out var found) || found is null)
                {
                    missing[service] = CanName(compilation, type) ? type : null;
                }
            }

            foreach (
                var pair in missing
                    .Where(p => !IsComposedByReference(assemblies, p.Key, assembly))
                    .OrderBy(
                        p => p.Key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        StringComparer.Ordinal
                    )
            )
            {
                var composer = FindComposer(assemblies, pair.Key);
                string advice;
                if (composer is not null)
                {
                    if (ReferencesAssembly(assembly, composer))
                    {
                        var composerName = composer.Identity.GetDisplayName();
                        advice = SymbolEqualityComparer.Default.Equals(
                            pair.Key.ContainingAssembly,
                            composer
                        )
                            ? "service '"
                                + pair.Key.ToDisplayString()
                                + "' is already composed by '"
                                + composerName
                                + "', which this assembly references; move the endpoints and hubs of '"
                                + composerName
                                + "' to an assembly that does not declare the service so that only the host composes"
                            : "service '"
                                + pair.Key.ToDisplayString()
                                + "' is already composed by '"
                                + composerName
                                + "', which this assembly references; remove its imports of the service, move any endpoints and hubs of '"
                                + composerName
                                + "' out if it has them, and import from the host";
                    }
                    else if (pair.Value is { } marker && CanName(compilation, pair.Key))
                    {
                        advice =
                            "service '"
                            + pair.Key.ToDisplayString()
                            + "' is already composed by '"
                            + composer.Identity.GetDisplayName()
                            + "'; add [assembly: OpenTransportImport(typeof("
                            + pair.Key.ToDisplayString()
                            + "), typeof("
                            + marker.ToDisplayString()
                            + "))] in that library";
                    }
                    else
                    {
                        advice =
                            "service '"
                            + pair.Key.ToDisplayString()
                            + "' is already composed by '"
                            + composer.Identity.GetDisplayName()
                            + "'; this project cannot name both the service and a public endpoint or hub of it, so no import is suggested";
                    }
                }
                else
                {
                    advice =
                        pair.Value is { } marker && CanName(compilation, pair.Key)
                            ? "to compose them add [assembly: OpenTransportImport(typeof("
                                + pair.Key.ToDisplayString()
                                + "), typeof("
                                + marker.ToDisplayString()
                                + "))]"
                            : "this project cannot name both the service and a public endpoint or hub of it, so no import is suggested";
                }

                messages.Add(
                    "assembly '"
                        + assembly.Identity.GetDisplayName()
                        + "' declares endpoints or hubs of service '"
                        + pair.Key.ToDisplayString()
                        + "' that are not imported; "
                        + advice
                );
            }
        }

        return messages.ToImmutable();
    }

    // True when 'from' references 'target' directly or transitively, so 'target' cannot import 'from'.
    private static bool ReferencesAssembly(IAssemblySymbol from, IAssemblySymbol target)
    {
        var seen = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default) { from };
        var queue = new Queue<IAssemblySymbol>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var module in current.Modules)
            {
                foreach (var referenced in module.ReferencedAssemblySymbols)
                {
                    if (SymbolEqualityComparer.Default.Equals(referenced, target))
                    {
                        return true;
                    }

                    if (seen.Add(referenced))
                    {
                        queue.Enqueue(referenced);
                    }
                }
            }
        }

        return false;
    }

    // A referenced assembly that already holds the generated classes for a service, if any.
    private static IAssemblySymbol? FindComposer(
        IReadOnlyList<IAssemblySymbol> assemblies,
        INamedTypeSymbol service
    )
    {
        if (
            FindAttribute(service, SERVICE_ATTR)
                is not { ConstructorArguments.Length: > 0 } declared
            || declared.ConstructorArguments[0].Value is not string id
        )
        {
            return null;
        }

        var name = ServerDispatchEmitter.MetadataPrefix(service) + CatalogPath.Pascal(id);
        return assemblies.FirstOrDefault(a =>
            Declares(a, name + "Catalog") || Declares(a, name + "Rest")
        );
    }

    // A referenced assembly composes a service when it holds the classes generated for it: from its own endpoints and
    // hubs, and from the assemblies its imports name.
    private static bool IsComposedByReference(
        IReadOnlyList<IAssemblySymbol> assemblies,
        INamedTypeSymbol service,
        IAssemblySymbol contributor
    )
    {
        if (
            FindAttribute(service, SERVICE_ATTR)
                is not { ConstructorArguments.Length: > 0 } declared
            || declared.ConstructorArguments[0].Value is not string id
        )
        {
            return false;
        }

        var name = ServerDispatchEmitter.MetadataPrefix(service) + CatalogPath.Pascal(id);
        return assemblies.Any(a =>
            (Declares(a, name + "Catalog") || Declares(a, name + "Rest"))
            && (
                SymbolEqualityComparer.Default.Equals(a, contributor)
                || a.GetAttributes()
                    .Any(import =>
                        import.AttributeClass?.ToDisplayString() == IMPORT_ATTR
                        && import.ConstructorArguments.Length == 2
                        && SymbolEqualityComparer.Default.Equals(
                            ImportedType(import.ConstructorArguments[0]),
                            service
                        )
                        && SymbolEqualityComparer.Default.Equals(
                            ImportedType(import.ConstructorArguments[1])?.ContainingAssembly,
                            contributor
                        )
                    )
            )
        );
    }

    // GetTypeByMetadataName also follows type forwarders, so the type found must be the assembly's own.
    private static bool Declares(IAssemblySymbol assembly, string metadataName) =>
        SymbolEqualityComparer.Default.Equals(
            assembly.GetTypeByMetadataName(metadataName)?.ContainingAssembly,
            assembly
        );

    // Public all the way out, not inside a generic type, and the one type 'global::' finds by that name.
    private static bool CanName(Compilation compilation, INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public || current.IsGenericType)
            {
                return false;
            }
        }

        var aliases = compilation.GetMetadataReference(type.ContainingAssembly)?.Properties.Aliases;
        if (aliases is { IsDefaultOrEmpty: false } named && !named.Contains("global"))
        {
            return false;
        }

        var found = compilation.GetTypesByMetadataName(MetadataName(type));
        return found.Length == 1 && SymbolEqualityComparer.Default.Equals(found[0], type);
    }

    private static INamedTypeSymbol? TargetService(INamedTypeSymbol type) =>
        (FindAttribute(type, ENDPOINT_ATTR) ?? FindAttribute(type, HUB_ATTR))
            is { ConstructorArguments.Length: > 0 } attribute
        && attribute.ConstructorArguments[0].Value is INamedTypeSymbol service
        && FindAttribute(service, SERVICE_ATTR) is not null
            ? service
            : null;

    private static INamedTypeSymbol? ImportedType(TypedConstant constant) =>
        constant.Kind == TypedConstantKind.Type
        && constant.Value
            is INamedTypeSymbol { TypeKind: not TypeKind.Error, IsUnboundGenericType: false } type
            ? type
            : null;

    private static void AddImport(
        List<Diagnostic> diagnostics,
        DiagnosticDescriptor descriptor,
        Location location,
        string message
    ) => diagnostics.Add(Diagnostic.Create(descriptor, location, message));

    /// <summary>
    /// The endpoints and hubs of the imported assemblies that name their importing service, and the public operation and
    /// push methods of those hubs. An import that contributes nothing is reported.
    /// </summary>
    internal static AuthoringSymbols ReadReferenced(
        IReadOnlyList<Import> imports,
        AuthoringSymbols local,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken
    )
    {
        var result = new AuthoringSymbols();
        var assemblies = new Dictionary<IAssemblySymbol, List<INamedTypeSymbol>>(
            SymbolEqualityComparer.Default
        );
        var contributing = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var empty = new List<Import>();
        foreach (var import in imports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!assemblies.TryGetValue(import.Assembly, out var types))
            {
                types = [];
                CollectTypes(import.Assembly.GlobalNamespace, types, cancellationToken);
                assemblies.Add(import.Assembly, types);
            }

            if (ReadContributions(types, import.Service, result, cancellationToken))
            {
                contributing.Add(import.Service);
            }
            else
            {
                empty.Add(import);
            }
        }

        foreach (var import in empty)
        {
            // An import of the service's own assembly is how a host composes its local endpoints on a contracts service.
            if (
                SymbolEqualityComparer.Default.Equals(
                    import.Assembly,
                    import.Service.ContainingAssembly
                )
                && (
                    contributing.Contains(import.Service)
                    || local.Endpoints.Any(t => Targets(t, ENDPOINT_ATTR, import.Service))
                    || local.Hubs.Any(t => Targets(t, HUB_ATTR, import.Service))
                )
            )
            {
                continue;
            }

            AddImport(
                diagnostics,
                OtsvDiagnostics.DeadImport,
                import.Location,
                "assembly '"
                    + import.Assembly.Identity.GetDisplayName()
                    + "' contributes no endpoint or hub to service '"
                    + import.Service.ToDisplayString()
                    + "'"
            );
        }

        return result;
    }

    /// <summary>Adds what the types of one imported assembly contribute to the service; false when nothing.</summary>
    internal static bool ReadContributions(
        IReadOnlyList<INamedTypeSymbol> types,
        INamedTypeSymbol service,
        AuthoringSymbols result,
        CancellationToken cancellationToken
    )
    {
        var contributes = false;
        foreach (var type in types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Targets(type, ENDPOINT_ATTR, service))
            {
                result.Endpoints.Add(type);
                contributes = true;
            }

            if (!Targets(type, HUB_ATTR, service))
            {
                continue;
            }

            contributes = true;
            result.Hubs.Add(type);
            if (FindAttribute(type, RECORD_HUB_ATTR) is not null)
            {
                result.RecordHubs.Add(type);
            }

            // Non-public attributed methods are reported by ReportHiddenMethods, which sees all of them.
            foreach (var method in AuthoredMethods(type))
            {
                if (method.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                if (FindAttribute(method, OPERATION_ATTR) is not null)
                {
                    result.Operations.Add(method);
                }

                if (FindAttribute(method, PUSH_ATTR) is not null)
                {
                    result.Pushes.Add(method);
                }
            }
        }

        return contributes;
    }

    internal static void CollectTypes(
        INamespaceSymbol ns,
        List<INamedTypeSymbol> types,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (
            var type in ns.GetTypeMembers().OrderBy(t => t.MetadataName, StringComparer.Ordinal)
        )
        {
            CollectType(type, types, cancellationToken);
        }

        foreach (
            var child in ns.GetNamespaceMembers()
                .OrderBy(n => n.MetadataName, StringComparer.Ordinal)
        )
        {
            CollectTypes(child, types, cancellationToken);
        }
    }

    internal static void CollectType(
        INamedTypeSymbol type,
        List<INamedTypeSymbol> types,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        types.Add(type);
        foreach (
            var nested in type.GetTypeMembers().OrderBy(t => t.MetadataName, StringComparer.Ordinal)
        )
        {
            CollectType(nested, types, cancellationToken);
        }
    }

    private static bool Targets(
        INamedTypeSymbol type,
        string attributeName,
        INamedTypeSymbol service
    ) =>
        FindAttribute(type, attributeName) is { ConstructorArguments.Length: > 0 } attribute
        && attribute.ConstructorArguments[0].Value is INamedTypeSymbol owner
        && SymbolEqualityComparer.Default.Equals(owner, service);

    private static IEnumerable<IMethodSymbol> AuthoredMethods(INamedTypeSymbol hub) =>
        hub.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(m => m.MethodKind == MethodKind.Ordinary && !m.IsImplicitlyDeclared);

    /// <summary>
    /// A referenced assembly is read without its non-public members. This reads the imported hubs once more with all of
    /// them, so that an attributed method the composition would drop is an error.
    /// </summary>
    internal static void ReportHiddenMethods(
        Compilation compilation,
        IEnumerable<INamedTypeSymbol> hubs,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken
    )
    {
        var externalTypes = new List<INamedTypeSymbol>();
        var seenExternal = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var hub in DistinctSorted(hubs))
        {
            for (
                INamedTypeSymbol? current = hub;
                current is not null && current.SpecialType != SpecialType.System_Object;
                current = current.BaseType
            )
            {
                var def = current.OriginalDefinition;
                if (
                    !SymbolEqualityComparer.Default.Equals(
                        def.ContainingAssembly,
                        compilation.Assembly
                    ) && seenExternal.Add(def)
                )
                {
                    externalTypes.Add(def);
                }
            }
        }

        if (externalTypes.Count == 0)
        {
            return;
        }

        var probe = compilation.WithOptions(
            ((CSharpCompilationOptions)compilation.Options).WithMetadataImportOptions(
                MetadataImportOptions.All
            )
        );
        foreach (var external in DistinctSorted(externalTypes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference =
                compilation.GetMetadataReference(external.ContainingAssembly)
                ?? throw new InvalidOperationException(
                    "no reference for " + external.ContainingAssembly.Identity.GetDisplayName()
                );
            var assembly =
                probe.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol
                ?? throw new InvalidOperationException("no assembly " + reference.Display);
            var type =
                assembly.GetTypeByMetadataName(MetadataName(external))
                ?? throw new InvalidOperationException("no type " + MetadataName(external));

            foreach (
                var method in AuthoredMethods(type)
                    .Where(m => m.DeclaredAccessibility != Accessibility.Public)
                    .OrderBy(
                        m => m.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                        StringComparer.Ordinal
                    )
            )
            {
                var label =
                    FindAttribute(method, OPERATION_ATTR) is not null ? "[OpenTransportOperation]"
                    : FindAttribute(method, PUSH_ATTR) is not null ? "[OpenTransportPush]"
                    : null;
                if (label is not null)
                {
                    Add(
                        diagnostics,
                        OtsvDiagnostics.InvalidAttribute,
                        method,
                        label
                            + " on '"
                            + type.Name
                            + "."
                            + method.Name
                            + "' is only valid on a public method"
                    );
                }
            }
        }
    }

    internal static string MetadataName(INamedTypeSymbol type)
    {
        if (type.ContainingType is { } outer)
        {
            return MetadataName(outer) + "+" + type.MetadataName;
        }

        var name = type.MetadataName;
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; )
        {
            name = ns.MetadataName + "." + name;
            ns = ns.ContainingNamespace;
        }

        return name;
    }

    /// <summary>The services of other assemblies that local endpoints and hubs name without an import.</summary>
    private static IEnumerable<INamedTypeSymbol> ContributorTargets(
        Compilation compilation,
        AuthoringSymbols local,
        HashSet<INamedTypeSymbol> composed
    )
    {
        var targets = local
            .Endpoints.Select(t => FindAttribute(t, ENDPOINT_ATTR))
            .Concat(local.Hubs.Select(t => FindAttribute(t, HUB_ATTR)));
        foreach (var attribute in targets)
        {
            if (
                attribute is { ConstructorArguments.Length: > 0 }
                && attribute.ConstructorArguments[0].Value is INamedTypeSymbol service
                && !SymbolEqualityComparer.Default.Equals(
                    service.ContainingAssembly,
                    compilation.Assembly
                )
                && !composed.Contains(service)
                && FindAttribute(service, SERVICE_ATTR) is not null
            )
            {
                yield return service;
            }
        }
    }

    private static void CheckPushHubs(
        Compilation compilation,
        IReadOnlyList<CatalogServiceInput> composed,
        IReadOnlyList<CatalogServiceInput> contributors,
        List<Diagnostic> diagnostics
    )
    {
        foreach (var hub in composed.Concat(contributors).SelectMany(s => s.Hubs))
        {
            if (hub.Symbol is INamedTypeSymbol type && PushHubBase(type) is { } pushBase)
            {
                Add(
                    diagnostics,
                    OtsvDiagnostics.UnboundPushHub,
                    type,
                    "hub '"
                        + type.ToDisplayString()
                        + "' ("
                        + hub.Id
                        + ") derives from the push hub or partial push base '"
                        + pushBase.ToDisplayString()
                        + "'; inheriting from a push hub or a base class with partial pushes is not supported"
                );
            }
        }

        foreach (var (hub, type) in ServerDispatchEmitter.PushHubs(composed))
        {
            if (
                !SymbolEqualityComparer.Default.Equals(
                    type.ContainingAssembly,
                    compilation.Assembly
                ) && !ServerDispatchEmitter.ImplementsPushHub(type)
            )
            {
                Add(
                    diagnostics,
                    OtsvDiagnostics.UnboundPushHub,
                    type,
                    "imported hub '"
                        + type.ToDisplayString()
                        + "' ("
                        + hub.Id
                        + ") declares pushes but does not implement IOpenTransportPushHub; declare it partial and build its assembly with OpenTransport.Server.Generator"
                );
            }
        }

        foreach (var (hub, type) in ServerDispatchEmitter.PushHubs(contributors))
        {
            if (
                !ServerDispatchEmitter.ImplementsPushHub(type)
                && !ServerDispatchEmitter.IsPartialType(type, compilation)
            )
            {
                Add(
                    diagnostics,
                    OtsvDiagnostics.UnboundPushHub,
                    type,
                    "hub '"
                        + type.ToDisplayString()
                        + "' ("
                        + hub.Id
                        + ") of an unimported service declares pushes; a host can bind it only when it (and every containing type) is partial or it implements IOpenTransportPushHub"
                );
            }
        }
    }

    // A base class that is itself a push hub (marked [OpenTransportHub] with pushes or IOpenTransportPushHub),
    // declares a partial [OpenTransportPush] method, or implements IOpenTransportPushHub while the derived hub
    // declares its own partial [OpenTransportPush] method cannot be inherited cleanly.
    private static INamedTypeSymbol? PushHubBase(INamedTypeSymbol type)
    {
        var derivedHasPartialPush = AuthoredMethods(type)
            .Any(m =>
                FindAttribute(m, PUSH_ATTR) is not null
                && (m.IsPartialDefinition || m.PartialDefinitionPart is not null)
            );
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            var basePushMethods = AuthoredMethods(current)
                .Where(m => FindAttribute(m, PUSH_ATTR) is not null)
                .ToList();
            var baseIsHub = FindAttribute(current, HUB_ATTR) is not null;
            var baseImplementsPushHub = ServerDispatchEmitter.ImplementsPushHub(current);
            if (
                (baseIsHub && (baseImplementsPushHub || basePushMethods.Count > 0))
                || basePushMethods.Any(static m =>
                    m.IsPartialDefinition || m.PartialDefinitionPart is not null
                )
                || (baseImplementsPushHub && derivedHasPartialPush)
            )
            {
                return current;
            }
        }

        return null;
    }

    internal sealed class Import(
        INamedTypeSymbol service,
        IAssemblySymbol assembly,
        Location location
    )
    {
        internal INamedTypeSymbol Service { get; } = service;

        internal IAssemblySymbol Assembly { get; } = assembly;

        internal Location Location { get; } = location;
    }
}
