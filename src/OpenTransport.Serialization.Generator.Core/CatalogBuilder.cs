// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// Builds the document of a catalog from the walk: one entry per declared type (a template once, from its original
/// definition), every abstract base and union base of a chain included. The positions are the ones the walk computed, so no
/// rank is computed twice.
/// </summary>
internal static class CatalogBuilder
{
    private const string DESCRIPTION = "System.ComponentModel.DescriptionAttribute";

    /// <summary>Builds the entries; the faults that only the symbols can show (a union the format cannot express) are added to <paramref name="faults"/>.</summary>
    internal static CatalogDocument Build(
        TypeWalker walker,
        string title,
        string version,
        List<Diagnostic> faults,
        IReadOnlyList<CatalogServiceInput>? services = null
    )
    {
        var document = new CatalogDocument(title, version);
        var unions = new Dictionary<INamedTypeSymbol, WireUnion>(SymbolEqualityComparer.Default);
        foreach (var union in walker.Unions)
        {
            unions[union.Symbol.OriginalDefinition] = union;
        }

        var objects = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var nested = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var @object in walker.Objects)
        {
            var chain = TypeWalker.Chain(@object.Symbol);
            for (var level = 0; level < chain.Count; level++)
            {
                var definition = chain[level].OriginalDefinition;
                RefuseGenericContainer(definition, nested, faults);
                if (unions.ContainsKey(definition) || !objects.Add(definition))
                {
                    continue;
                }

                var parent = definition.BaseType
                    is { SpecialType: not SpecialType.System_Object } baseType
                    ? (NamedExpr)TypeExpressions.From(baseType)
                    : null;
                document.Types.Add(
                    new CatalogObject(
                        TypeExpressions.QualifiedName(definition),
                        definition,
                        Describe(definition),
                        [.. definition.TypeParameters.Select(p => p.Name)],
                        definition.IsAbstract,
                        parent,
                        MembersOf(walker, @object, level)
                    )
                );
            }

            CheckUnionLevels(@object, chain, unions, faults);
        }

        foreach (var union in walker.Unions)
        {
            RefuseGenericContainer(union.Symbol.OriginalDefinition, nested, faults);
            document.Types.Add(BuildUnion(walker, union, faults));
        }

        foreach (var enumeration in walker.Enums)
        {
            RefuseGenericContainer(enumeration.Symbol.OriginalDefinition, nested, faults);
            document.Types.Add(BuildEnum(enumeration));
        }

        if (services is not null)
        {
            foreach (var service in services)
            {
                document.Services.Add(BuildService(service));
            }
        }

        return document;
    }

    private static CatalogService BuildService(CatalogServiceInput input)
    {
        var hubs = input.Hubs.Select(h => BuildHub(input.Pattern, h)).ToList();
        var operations = input
            .Operations.Select(o => BuildOperation(input.Pattern, hubPattern: null, o))
            .ToList();
        return new CatalogService(
            input.Id,
            input.Pattern,
            input.Mount,
            BuildSecurity(input.Security),
            hubs,
            operations,
            input.Description,
            input.Obsolete,
            input.Symbol
        );
    }

    private static CatalogHub BuildHub(string? servicePattern, CatalogHubInput input)
    {
        var record = input.Record is null
            ? null
            : new CatalogRecordHub(
                TypeExpressions.From(input.Record.RecordType),
                TypeExpressions.From(input.Record.PatchType),
                input.Record.Symbol
            );
        var operations = input
            .Operations.Select(o => BuildOperation(servicePattern, input.Pattern, o))
            .ToList();
        return new CatalogHub(
            input.Id,
            input.Pattern,
            BuildSecurity(input.Security),
            record,
            operations,
            input.Description,
            input.Obsolete,
            input.Symbol
        );
    }

    private static CatalogOperation BuildOperation(
        string? servicePattern,
        string? hubPattern,
        CatalogOperationInput input
    )
    {
        var composed = CatalogPath.Join(servicePattern, hubPattern, input.Pattern);
        var parameters = input
            .Parameters.Select(p => new CatalogPathParameter(
                p.Name,
                TypeExpressions.From(p.Type),
                p.Description,
                p.Symbol
            ))
            .ToList();
        return new CatalogOperation(
            input.Name,
            input.Pattern,
            composed,
            input.Shape,
            input.Method,
            input.Transports,
            parameters,
            input.Request is null ? null : TypeExpressions.From(input.Request),
            input.Response is null ? null : TypeExpressions.From(input.Response),
            input.Problems,
            BuildSecurity(input.Security),
            input.Summary,
            input.Description,
            input.Obsolete,
            input.Symbol,
            input.File is null
                ? null
                : new CatalogFileSpec(
                    input.File.MediaTypes,
                    input.File.MaxFileBytes,
                    input.File.MaxTotalBytes,
                    input.File.MinFiles,
                    input.File.MaxFiles,
                    input.File.Disposition
                )
        );
    }

    private static CatalogSecurity? BuildSecurity(CatalogSecurityInput? input) =>
        input is null ? null : new CatalogSecurity(input.Roles);

    /// <summary>
    /// A type nested in a generic type has the type parameters of its container in its members and base types, and the catalog has
    /// no way to carry them (a closed <c>Outer&lt;int&gt;.Inner</c> is written as <c>Inner</c>): it is refused, once per type.
    /// </summary>
    private static void RefuseGenericContainer(
        INamedTypeSymbol definition,
        HashSet<INamedTypeSymbol> refused,
        List<Diagnostic> faults
    )
    {
        for (
            var container = definition.ContainingType;
            container is not null;
            container = container.ContainingType
        )
        {
            if (container.IsGenericType && refused.Add(definition))
            {
                Add(
                    faults,
                    OtsDiagnostics.CatalogGeneric,
                    definition,
                    "schema",
                    "'"
                        + definition.Name
                        + "' is nested in the generic type '"
                        + container.OriginalDefinition.ToDisplayString(
                            SymbolDisplayFormat.MinimallyQualifiedFormat
                        )
                        + "', and a catalog type has no containing type arguments (a closed '"
                        + container.Name
                        + "<...>."
                        + definition.Name
                        + "' would be written as '"
                        + definition.Name
                        + "' and lose them); move '"
                        + definition.Name
                        + "' out of the generic type"
                );
                return;
            }
        }
    }

    /// <summary>The closed generic uses inside the roots of the walk: the candidates for <c>closedUses</c> (OT-CAT-004), by text.</summary>
    internal static IReadOnlyList<NamedExpr> Candidates(IEnumerable<ITypeSymbol> roots)
    {
        var found = new Dictionary<string, NamedExpr>(System.StringComparer.Ordinal);
        foreach (var root in roots)
        {
            foreach (var node in TypeExpressions.From(root).Nodes())
            {
                if (node is NamedExpr { Arguments.Count: > 0 } use)
                {
                    found[use.Text] = use;
                }
            }
        }

        return [.. found.Values];
    }

    private static List<CatalogMember> MembersOf(
        TypeWalker walker,
        WireObject @object,
        int level
    ) =>
        [
            .. @object
                .Members.Where(m => m.Level == level)
                .Select(m =>
                {
                    var property = m.Property.OriginalDefinition;
                    var state = ClientDefaultState.None;
                    object? value = null;
                    string? fault = null;
                    if (CatalogClientDefault.HasMarker(property))
                    {
                        (state, value, fault) = CatalogClientDefault.Lookup(
                            property,
                            walker.Compilation
                        );
                    }

                    return new CatalogMember(
                        m.WireName,
                        TypeExpressions.From(property.Type),
                        m.Order,
                        m.Position,
                        Describe(property),
                        property,
                        state,
                        value,
                        fault
                    );
                }),
        ];

    private static CatalogUnion BuildUnion(
        TypeWalker walker,
        WireUnion union,
        List<Diagnostic> faults
    )
    {
        var symbol = union.Symbol;
        if (
            symbol.IsGenericType
            || symbol.BaseType is { SpecialType: not SpecialType.System_Object }
        )
        {
            Add(
                faults,
                OtsDiagnostics.CatalogUnion,
                symbol,
                "schema",
                "union '"
                    + union.Id
                    + "' cannot be written: a union entry has no type parameters and no parent, so a generic union and a union that derives from another contract are refused; declare the shared members in the union itself"
            );
        }

        var first = union.Cases[0].Contract;
        var level = TypeWalker
            .Chain(first.Symbol)
            .FindIndex(t =>
                SymbolEqualityComparer.Default.Equals(
                    t.OriginalDefinition,
                    symbol.OriginalDefinition
                )
            );
        foreach (var @case in union.Cases.Where(c => c.Contract.Symbol.IsGenericType))
        {
            Add(
                faults,
                OtsDiagnostics.CatalogUnion,
                @case.Contract.Symbol,
                "case-not-object",
                "case type '"
                    + @case.Contract.Symbol.Name
                    + "' of union '"
                    + union.Id
                    + "' is a closed generic; a case is a concrete, non-generic object type"
            );
        }

        return new CatalogUnion(
            TypeExpressions.QualifiedName(symbol),
            symbol,
            Describe(symbol.OriginalDefinition),
            MembersOf(walker, first, level),
            [
                .. union.Cases.Select(c => new CatalogCase(
                    c.Id,
                    TypeExpressions.QualifiedName(c.Contract.Symbol),
                    c.Tag
                )),
            ]
        );
    }

    private static CatalogEnum BuildEnum(WireEnumeration enumeration) =>
        new(
            TypeExpressions.QualifiedName(enumeration.Symbol),
            enumeration.Symbol,
            Describe(enumeration.Symbol),
            enumeration.Underlying.SlotName(),
            enumeration.IsFlags,
            [
                .. enumeration.Members.Select(m =>
                {
                    var field = enumeration
                        .Symbol.GetMembers(m.Name)
                        .OfType<IFieldSymbol>()
                        .Single();
                    return new CatalogEnumMember(
                        MemberOrdering.ToWireName(m.Name),
                        m.Literal,
                        Describe(field),
                        field
                    );
                }),
            ]
        );

    /// <summary>A concrete type that derives from a union and is not one of its cases, or from two unions (OT-CAT-040).</summary>
    private static void CheckUnionLevels(
        WireObject @object,
        List<INamedTypeSymbol> chain,
        Dictionary<INamedTypeSymbol, WireUnion> unions,
        List<Diagnostic> faults
    )
    {
        var levels = chain
            .Select(t => t.OriginalDefinition)
            .Where(unions.ContainsKey)
            .Select(d => unions[d])
            .ToList();
        if (levels.Count > 1)
        {
            Add(
                faults,
                OtsDiagnostics.CatalogUnion,
                @object.Symbol,
                "case-of-two-unions",
                "'"
                    + @object.Id
                    + "' derives from the unions "
                    + string.Join(" and ", levels.Select(u => "'" + u.Id + "'"))
                    + "; a type has one parent, so it is a case of one union only"
            );
        }

        foreach (var union in levels.Where(u => u.Cases.All(c => c.Contract != @object)))
        {
            Add(
                faults,
                OtsDiagnostics.CatalogUnion,
                @object.Symbol,
                "union-subtype-not-case",
                "'"
                    + @object.Id
                    + "' derives from the union '"
                    + union.Id
                    + "' and is not one of its [KnownType] cases; a slot of the union that holds it would have no tag to write"
            );
        }
    }

    private static string? Describe(ISymbol symbol)
    {
        var attribute = symbol
            .GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == DESCRIPTION);
        return
            attribute is { ConstructorArguments.Length: 1 }
            && attribute.ConstructorArguments[0].Value is string text
            ? text
            : null;
    }

    private static void Add(
        List<Diagnostic> faults,
        DiagnosticDescriptor descriptor,
        ISymbol at,
        string code,
        string message
    ) =>
        faults.Add(
            Diagnostic.Create(
                descriptor,
                at.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None,
                code,
                message
            )
        );
}
