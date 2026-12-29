// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// The one walk over the contract types: classifies every type it meets into a slot kind of <c>spec/slots.json</c>,
/// applies the attribute policy and the immutability rule, ranks the members (OT-WIRE-523), and reports every refusal
/// as an <c>OTS</c> diagnostic. Objects, unions and enums are cached by symbol, which is also what lets a recursive
/// type terminate.
/// </summary>
internal sealed class TypeWalker
{
    private const string DATA_CONTRACT = "System.Runtime.Serialization.DataContractAttribute";
    private const string DATA_MEMBER = "System.Runtime.Serialization.DataMemberAttribute";
    private const string IGNORE_DATA_MEMBER =
        "System.Runtime.Serialization.IgnoreDataMemberAttribute";
    private const string KNOWN_TYPE = "System.Runtime.Serialization.KnownTypeAttribute";
    private const string ENUM_MEMBER = "System.Runtime.Serialization.EnumMemberAttribute";
    private const string COLLECTION_DATA_CONTRACT =
        "System.Runtime.Serialization.CollectionDataContractAttribute";
    private const string FLAGS = "System.FlagsAttribute";
    private const string LIST_REPLACEMENT = "IReadOnlyList<T> (or IReadOnlyCollection<T>)";
    private const string MAP_REPLACEMENT = "IReadOnlyDictionary<string, V>";

    private static readonly Dictionary<string, WireKind> _scalars = new(StringComparer.Ordinal)
    {
        ["System.Boolean"] = WireKind.Boolean,
        ["System.SByte"] = WireKind.Integer8,
        ["System.Int16"] = WireKind.Integer16,
        ["System.Int32"] = WireKind.Integer32,
        ["System.Int64"] = WireKind.Integer64,
        ["System.Int128"] = WireKind.Integer128,
        ["System.Byte"] = WireKind.Unsigned8,
        ["System.UInt16"] = WireKind.Unsigned16,
        ["System.UInt32"] = WireKind.Unsigned32,
        ["System.UInt64"] = WireKind.Unsigned64,
        ["System.UInt128"] = WireKind.Unsigned128,
        ["System.Half"] = WireKind.Binary16,
        ["System.Single"] = WireKind.Binary32,
        ["System.Double"] = WireKind.Binary64,
        ["OpenTransport.Serialization.Binary128"] = WireKind.Binary128,
        ["System.Numerics.Decimal32"] = WireKind.Decimal32,
        ["System.Numerics.Decimal64"] = WireKind.Decimal64,
        ["System.Numerics.Decimal128"] = WireKind.Decimal128,
        // D11: money is decimal128, and a C# decimal is that slot. The runtime converts at the edge: a write is
        // exact, and a read of a value no decimal holds is refused with range (OT-WIRE-700 fixed96, OpenTransport.NET-archive#180).
        ["System.Decimal"] = WireKind.Decimal128,
        ["System.String"] = WireKind.Text,
        ["System.Guid"] = WireKind.Uuid,
        ["System.Uri"] = WireKind.Uri,
        ["System.DateTimeOffset"] = WireKind.DateTime,
        ["System.DateOnly"] = WireKind.Date,
        ["System.TimeOnly"] = WireKind.Time,
        ["System.TimeSpan"] = WireKind.Duration,
        ["OpenTransport.Serialization.JsonNode"] = WireKind.Json,
    };

    private static readonly Dictionary<string, string> _banned = new(StringComparer.Ordinal)
    {
        ["System.DateTime"] = "use DateTimeOffset, or DateOnly for a date",
        ["System.Char"] = "use string",
        ["System.Numerics.BigInteger"] = "use Int128 or UInt128, or Decimal128 for wider values",
        ["System.Object"] = "use JsonNode, or a union",
        ["System.IntPtr"] = "use long",
        ["System.UIntPtr"] = "use ulong",
        ["System.Memory`1"] = "use byte[]",
        ["System.ReadOnlyMemory`1"] = "use byte[]",
        ["System.Span`1"] = "use byte[]",
        ["System.ReadOnlySpan`1"] = "use byte[]",
        ["System.IO.Stream"] = "use a bytes body (byte[])",
        ["System.Collections.Generic.HashSet`1"] = "a set is not a kind; use " + LIST_REPLACEMENT,
        ["System.Collections.Generic.ISet`1"] = "a set is not a kind; use " + LIST_REPLACEMENT,
        ["System.Collections.Generic.IReadOnlySet`1"] =
            "a set is not a kind; use " + LIST_REPLACEMENT,
        ["System.Collections.Generic.IEnumerable`1"] = "use " + LIST_REPLACEMENT,
        ["System.Collections.Immutable.ImmutableArray`1"] = "use " + LIST_REPLACEMENT,
        ["System.Collections.Immutable.ImmutableList`1"] = "use " + LIST_REPLACEMENT,
        ["System.Collections.ObjectModel.ReadOnlyCollection`1"] = "use " + LIST_REPLACEMENT,
    };

    private static readonly Dictionary<string, string> _mutable = new(StringComparer.Ordinal)
    {
        ["System.Collections.Generic.List`1"] = LIST_REPLACEMENT,
        ["System.Collections.Generic.IList`1"] = LIST_REPLACEMENT,
        ["System.Collections.Generic.ICollection`1"] = LIST_REPLACEMENT,
        ["System.Collections.Generic.Dictionary`2"] = MAP_REPLACEMENT,
        ["System.Collections.Generic.IDictionary`2"] = MAP_REPLACEMENT,
    };

    private static readonly SymbolDisplayFormat _identity =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
                | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
                | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
        );

    /// <summary>How deep the type arguments of a closed generic may nest, and how many closures of one generic definition a walk may make.</summary>
    private const int MAX_GENERIC_DEPTH = 16;
    private const int MAX_CLOSURES = 256;

    private readonly Dictionary<string, int> _closures = new(StringComparer.Ordinal);
    private readonly Compilation _compilation;
    private readonly List<Diagnostic> _diagnostics = [];

    // Keyed by identity, which includes the nullable annotations of type arguments: Page<string> and Page<string?> are
    // two types with two codecs, whichever the walk meets first.
    private readonly Dictionary<string, WireObject?> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WireUnion?> _unions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WireEnumeration?> _enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ISymbol> _typeNames = new(StringComparer.Ordinal);
    private readonly List<WireObject> _objectList = [];
    private readonly List<WireUnion> _unionList = [];
    private readonly List<WireEnumeration> _enumList = [];

    internal TypeWalker(Compilation compilation) => _compilation = compilation;

    internal Compilation Compilation => _compilation;

    internal List<Diagnostic> Diagnostics => _diagnostics;

    internal List<WireObject> Objects => _objectList;

    internal List<WireUnion> Unions => _unionList;

    internal List<WireEnumeration> Enums => _enumList;

    /// <summary>The identity of a type: its full name with namespaces, containing types and type arguments, nullable annotations included.</summary>
    internal static string Identity(ITypeSymbol type) => type.ToDisplayString(_identity);

    private static bool NestsTooDeep(ITypeSymbol type, int depth)
    {
        if (depth > MAX_GENERIC_DEPTH)
        {
            return true;
        }

        switch (type)
        {
            case INamedTypeSymbol named:
                return named.TypeArguments.Any(a => NestsTooDeep(a, depth + 1));
            case IArrayTypeSymbol array:
                return NestsTooDeep(array.ElementType, depth + 1);
            default:
                return false;
        }
    }

    /// <summary>The types of the inheritance chain of <paramref name="type"/>, the root first and <paramref name="type"/> last; <see cref="object"/> is not part of it.</summary>
    internal static List<INamedTypeSymbol> Chain(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (
            var current = type;
            current is not null && current.SpecialType != SpecialType.System_Object;
            current = current.BaseType
        )
        {
            chain.Insert(0, current);
        }

        return chain;
    }

    /// <summary>The scalar kind of a type of the slot table (<c>int32</c>, <c>uuid</c>, <c>json</c>), or <see langword="null"/> when the type is not one.</summary>
    internal static WireKind? ScalarKind(INamedTypeSymbol type) =>
        _scalars.TryGetValue(QualifiedMetadataName(type), out var kind) ? kind : null;

    /// <summary>Whether the type, or a type that contains it, still has a type parameter.</summary>
    internal static bool IsOpen(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeArguments.Any(a => a is ITypeParameterSymbol))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Walks one root; <see langword="null"/> when an error was reported for it.</summary>
    internal WireNode? Walk(ITypeSymbol root) =>
        Visit(root, root.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), null);

    private WireNode? Visit(ITypeSymbol type, string path, ISymbol? origin)
    {
        if (type.TypeKind == TypeKind.Error)
        {
            return null;
        }

        if (
            type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
        )
        {
            var inner = Visit(nullable.TypeArguments[0], path, origin);
            return inner is null ? null : Wrap(type, inner);
        }

        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            var inner = Visit(
                type.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                path,
                origin
            );
            return inner is null ? null
                : inner.Kind == WireKind.Json ? inner
                : Wrap(type, inner);
        }

        switch (type)
        {
            case IArrayTypeSymbol array:
                return VisitArray(array, path, origin);
            case INamedTypeSymbol named:
                return VisitNamed(named, path, origin);
            default:
                return Refuse(
                    type,
                    path,
                    origin,
                    type.TypeKind == TypeKind.Dynamic
                        ? "use JsonNode, or a union"
                        : "use a sealed [DataContract] record"
                );
        }
    }

    private static WireNode Wrap(ITypeSymbol type, WireNode inner) =>
        new(WireKind.Nullable, type) { Item = inner };

    private WireNode? VisitArray(IArrayTypeSymbol array, string path, ISymbol? origin)
    {
        if (array.Rank == 1 && array.ElementType.SpecialType == SpecialType.System_Byte)
        {
            return new WireNode(WireKind.Bytes, array);
        }

        ReportMutable(array, path, origin, LIST_REPLACEMENT);
        return null;
    }

    private WireNode? VisitNamed(INamedTypeSymbol type, string path, ISymbol? origin)
    {
        if (type.IsTupleType)
        {
            return Refuse(type, path, origin, "use a [DataContract] record");
        }

        var key = QualifiedMetadataName(type);
        if (_scalars.TryGetValue(key, out var kind))
        {
            return new WireNode(kind, type);
        }

        if (_banned.TryGetValue(key, out var replacement))
        {
            return Refuse(type, path, origin, replacement);
        }

        if (_mutable.TryGetValue(key, out var mutableReplacement))
        {
            if (type.TypeArguments.Length == 2 && MapKey(type, path, origin) is null)
            {
                return null;
            }

            ReportMutable(type, path, origin, mutableReplacement);
            return null;
        }

        if (
            key == "System.Collections.Generic.IReadOnlyList`1"
            || key == "System.Collections.Generic.IReadOnlyCollection`1"
        )
        {
            var item = Visit(type.TypeArguments[0], path + "[]", origin);
            return item is null ? null : new WireNode(WireKind.List, type) { Item = item };
        }

        if (key == "System.Collections.Generic.IReadOnlyDictionary`2")
        {
            var mapKey = MapKey(type, path, origin);
            if (mapKey is null)
            {
                return null;
            }

            var value = Visit(type.TypeArguments[1], path + "{}", origin);
            return value is null
                ? null
                : new WireNode(WireKind.Map, type) { Key = mapKey, Item = value };
        }

        switch (type.TypeKind)
        {
            case TypeKind.Enum:
                return VisitEnum(type, path, origin);
            case TypeKind.Class:
                return VisitClass(type, path, origin);
            case TypeKind.Struct:
                return Refuse(type, path, origin, "use a sealed record");
            default:
                return Refuse(type, path, origin, "use a sealed [DataContract] record");
        }
    }

    private WireNode? VisitClass(INamedTypeSymbol type, string path, ISymbol? origin)
    {
        if (type.SpecialType == SpecialType.System_Object)
        {
            return Refuse(type, path, origin, "use JsonNode, or a union");
        }

        if (type.IsAbstract)
        {
            var union = VisitUnion(type, path);
            return union is null ? null : new WireNode(WireKind.Union, type) { Union = union };
        }

        var @object = VisitObject(type, path);
        if (@object is null)
        {
            return null;
        }

        return new WireNode(type.IsGenericType ? WireKind.Generic : WireKind.Ref, type)
        {
            Contract = @object,
        };
    }

    private WireNode? VisitEnum(INamedTypeSymbol type, string path, ISymbol? origin)
    {
        var key = Identity(type);
        if (!_enums.TryGetValue(key, out var known))
        {
            known = BuildEnum(type, path);
            _enums[key] = known;
        }

        return known is null
            ? null
            : new WireNode(known.IsFlags ? WireKind.Flags : WireKind.Enum, type)
            {
                Enumeration = known,
            };
    }

    private WireEnumeration? BuildEnum(INamedTypeSymbol type, string path)
    {
        if (!HasAttribute(type, DATA_CONTRACT))
        {
            Report(OtsDiagnostics.ContractMissing, type, type.Name, path);
            return null;
        }

        var accessible = CheckAccessible(type);
        CheckContractArguments(type);
        CheckForeignAttributes(type, type.Name);
        if (!ClaimName(type) || !accessible)
        {
            return null;
        }

        var underlying = _scalars[QualifiedMetadataName(type.EnumUnderlyingType!)];
        var members = new List<WireEnumerationMember>();
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsConst || !field.HasConstantValue)
            {
                continue;
            }

            foreach (var attribute in field.GetAttributes())
            {
                if (
                    IsAttribute(attribute, ENUM_MEMBER)
                    && attribute.NamedArguments.Any(a => a.Key == "Value")
                )
                {
                    Report(OtsDiagnostics.EnumMemberValue, field, type.Name, field.Name);
                }
            }

            members.Add(
                new WireEnumerationMember(
                    field.Name,
                    Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture)!
                )
            );
        }

        var result = new WireEnumeration(
            type,
            type.Name,
            underlying,
            HasAttribute(type, FLAGS),
            members
        )
        {
            CodecName = type.Name + "Codec",
            Identity = Identity(type),
        };
        _enumList.Add(result);
        return result;
    }

    private WireUnion? VisitUnion(INamedTypeSymbol type, string path)
    {
        var key = Identity(type);
        if (_unions.TryGetValue(key, out var known))
        {
            return known;
        }

        _unions[key] = null;
        var knownTypes = type.GetAttributes()
            .Where(a => IsAttribute(a, KNOWN_TYPE))
            .Select(a =>
                a.ConstructorArguments.Length == 1
                    ? a.ConstructorArguments[0].Value as INamedTypeSymbol
                    : null
            )
            .ToList();
        if (!HasAttribute(type, DATA_CONTRACT))
        {
            Report(OtsDiagnostics.ContractMissing, type, type.Name, path);
            return null;
        }

        if (knownTypes.Count == 0)
        {
            Report(
                OtsDiagnostics.KnownType,
                type,
                type.Name,
                "an abstract contract is a union and declares its cases with [KnownType]; none is declared"
            );
            return null;
        }

        var failed = !CheckAccessible(type);
        CheckContractArguments(type);
        CheckForeignAttributes(type, type.Name);
        if (!type.IsRecord)
        {
            Report(OtsDiagnostics.NotARecord, type, type.Name);
            failed = true;
        }

        if (!ClaimName(type))
        {
            return null;
        }

        // The union is registered before its cases are walked: a case may refer back to the union (an expression
        // tree), and a member that reaches the union meanwhile finds it, whichever type the walk met first.
        var union = new WireUnion(type, type.Name)
        {
            CodecName = type.Name + "Codec",
            Identity = key,
        };
        _unions[key] = union;
        var cases = new List<(string Id, WireObject Contract)>();
        foreach (var caseType in knownTypes)
        {
            if (caseType is null)
            {
                Report(OtsDiagnostics.KnownType, type, type.Name, "a [KnownType] must name a type");
                failed = true;
                continue;
            }

            if (caseType.IsAbstract || !InheritsFrom(caseType, type))
            {
                Report(
                    OtsDiagnostics.KnownType,
                    type,
                    type.Name,
                    "case '"
                        + caseType.Name
                        + "' must be a sealed record that derives from the union base"
                );
                failed = true;
                continue;
            }

            var @object = VisitObject(caseType, path + "." + caseType.Name);
            if (@object is null)
            {
                failed = true;
                continue;
            }

            @object.IsUnionCase = true;
            cases.Add((MemberOrdering.ToWireName(caseType.Name), @object));
        }

        var ids = cases.Select(c => c.Id).ToList();
        foreach (var problem in MemberOrdering.CheckCaseIds(ids))
        {
            Report(OtsDiagnostics.InvalidCaseId, type, type.Name, problem.Names[0]);
            failed = true;
        }

        if (failed)
        {
            _unions[key] = null;
            return null;
        }

        cases.Sort((a, b) => MemberOrdering.CompareUtf8(a.Id, b.Id));
        for (var tag = 0; tag < cases.Count; tag++)
        {
            union.CaseList.Add(new WireUnionCase(cases[tag].Id, tag, cases[tag].Contract));
        }

        _unionList.Add(union);
        return union;
    }

    private WireObject? VisitObject(INamedTypeSymbol type, string path)
    {
        // A generic whose member uses a larger version of itself (Box<Box<T>>) has a new closure at every step: stop
        // before the type is even named, because naming a deep type is itself a deep recursion.
        if (NestsTooDeep(type, 0))
        {
            Report(
                OtsDiagnostics.GenericTooDeep,
                type,
                type.OriginalDefinition.Name,
                MAX_GENERIC_DEPTH,
                MAX_CLOSURES
            );
            return null;
        }

        var key = Identity(type);
        if (_objects.TryGetValue(key, out var known))
        {
            return known;
        }

        if (IsOpen(type))
        {
            return null;
        }

        _objects[key] = null;
        if (type.IsGenericType)
        {
            var definition = Identity(type.OriginalDefinition);
            _closures.TryGetValue(definition, out var closures);
            _closures[definition] = ++closures;
            if (closures > MAX_CLOSURES)
            {
                Report(
                    OtsDiagnostics.GenericTooDeep,
                    type,
                    type.OriginalDefinition.Name,
                    MAX_GENERIC_DEPTH,
                    MAX_CLOSURES
                );
                return null;
            }
        }

        if (!HasAttribute(type, DATA_CONTRACT))
        {
            Report(OtsDiagnostics.ContractMissing, type, type.Name, path);
            return null;
        }

        var failed = !CheckAccessible(type);
        CheckContractArguments(type);
        CheckForeignAttributes(type, type.Name);
        if (!type.IsRecord)
        {
            Report(OtsDiagnostics.NotARecord, type, type.Name);
            failed = true;
        }

        if (!type.IsSealed)
        {
            Report(OtsDiagnostics.NotSealed, type, type.Name);
            failed = true;
        }

        if (HasAttribute(type, KNOWN_TYPE))
        {
            Report(
                OtsDiagnostics.KnownType,
                type,
                type.Name,
                "[KnownType] is only for an abstract union base"
            );
            failed = true;
        }

        if (!ClaimName(type))
        {
            return null;
        }

        var @object = new WireObject(type, type.OriginalDefinition.Name, key);
        _objects[key] = @object;
        foreach (var argument in type.TypeArguments)
        {
            var node = Visit(argument, path, null);
            if (node is null)
            {
                failed = true;
            }
            else
            {
                @object.ArgumentList.Add(node);
            }
        }

        @object.CodecName = BaseName(@object);
        var chain = Chain(type);
        var declared = new List<DeclaredMember>();
        var found = new List<WireMember>();
        for (var level = 0; level < chain.Count; level++)
        {
            var levelType = chain[level];
            if (level < chain.Count - 1)
            {
                if (!HasAttribute(levelType, DATA_CONTRACT))
                {
                    Report(
                        OtsDiagnostics.ContractMissing,
                        levelType,
                        levelType.Name,
                        path + " (base of " + type.Name + ")"
                    );
                    failed = true;
                    continue;
                }

                if (!levelType.IsRecord)
                {
                    Report(OtsDiagnostics.NotARecord, levelType, levelType.Name);
                    failed = true;
                }
            }

            if (!CollectMembers(levelType, level, type, found, declared))
            {
                failed = true;
            }
        }

        var ranked = MemberOrdering.Rank(declared);
        failed |= ReportOrderingProblems(ranked, type, found);
        if (failed)
        {
            _objects[key] = null;
            return null;
        }

        for (var position = 0; position < ranked.Sequence.Count; position++)
        {
            var member = found[ranked.Sequence[position]];
            member.Position = position;
            @object.MemberList.Add(member);
        }

        if (!ChooseConstructor(@object))
        {
            _objects[key] = null;
            return null;
        }

        _objectList.Add(@object);
        return @object;
    }

    /// <summary>The members one inheritance level declares; <see langword="false"/> when a fault was reported.</summary>
    private bool CollectMembers(
        INamedTypeSymbol levelType,
        int level,
        INamedTypeSymbol owner,
        List<WireMember> found,
        List<DeclaredMember> declared
    )
    {
        var ok = true;
        foreach (var field in levelType.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic || field.IsConst || field.IsImplicitlyDeclared)
            {
                continue;
            }

            if (HasAttribute(field, DATA_MEMBER))
            {
                Report(
                    OtsDiagnostics.NotImmutableMember,
                    field,
                    levelType.Name,
                    field.Name,
                    "is a field"
                );
                ok = false;
            }
            else if (field.DeclaredAccessibility != Accessibility.Private && !field.IsReadOnly)
            {
                Report(
                    OtsDiagnostics.NotImmutableMember,
                    field,
                    levelType.Name,
                    field.Name,
                    "is a mutable field"
                );
                ok = false;
            }
        }

        foreach (var property in levelType.GetMembers().OfType<IPropertySymbol>())
        {
            if (
                property.IsStatic
                || property.IsIndexer
                || property.IsOverride
                || (
                    property.IsImplicitlyDeclared
                    && property.DeclaredAccessibility != Accessibility.Public
                )
            )
            {
                continue;
            }

            if (HasAttribute(property, IGNORE_DATA_MEMBER))
            {
                continue;
            }

            var marker = property.GetAttributes().FirstOrDefault(a => IsAttribute(a, DATA_MEMBER));
            if (marker is null)
            {
                if (property.DeclaredAccessibility == Accessibility.Public)
                {
                    Report(OtsDiagnostics.MemberUnmarked, property, levelType.Name, property.Name);
                    ok = false;
                }

                continue;
            }

            ok &= CheckDataMember(property, marker, levelType, out var order);
            var node = Visit(property.Type, levelType.Name + "." + property.Name, property);
            if (node is null)
            {
                ok = false;
                continue;
            }

            if (!_compilation.IsSymbolAccessibleWithin(property, _compilation.Assembly))
            {
                Report(
                    OtsDiagnostics.NotConstructible,
                    property,
                    levelType.Name,
                    "member '" + property.Name + "' is not accessible to the generated code"
                );
                ok = false;
                continue;
            }

            var wireName = MemberOrdering.ToWireName(property.Name);
            found.Add(new WireMember(property, wireName, level, order, node));
            declared.Add(new DeclaredMember(wireName, level, order));
        }

        return ok;
    }

    private bool CheckDataMember(
        IPropertySymbol property,
        AttributeData marker,
        INamedTypeSymbol levelType,
        out int? order
    )
    {
        var ok = true;
        order = null;
        foreach (var argument in marker.NamedArguments)
        {
            switch (argument.Key)
            {
                case "Order":
                    order = argument.Value.Value is int value ? value : null;
                    break;
                case "Name":
                    Report(
                        OtsDiagnostics.MemberName,
                        property,
                        levelType.Name,
                        property.Name,
                        MemberOrdering.ToWireName(property.Name)
                    );
                    ok = false;
                    break;
                default:
                    Report(
                        OtsDiagnostics.MemberArgument,
                        property,
                        levelType.Name,
                        property.Name,
                        argument.Key
                    );
                    ok = false;
                    break;
            }
        }

        if (
            property.GetMethod is not { } getter
            || !_compilation.IsSymbolAccessibleWithin(getter, _compilation.Assembly)
        )
        {
            Report(
                OtsDiagnostics.NotImmutableMember,
                property,
                levelType.Name,
                property.Name,
                "has no accessible get accessor"
            );
            ok = false;
        }

        if (
            property.SetMethod is { IsInitOnly: false } setter
            && setter.DeclaredAccessibility != Accessibility.Private
        )
        {
            Report(
                OtsDiagnostics.NotImmutableMember,
                property,
                levelType.Name,
                property.Name,
                "has a set accessor"
            );
            ok = false;
        }

        CheckForeignAttributes(property, levelType.Name + "." + property.Name);
        return ok;
    }

    private bool ReportOrderingProblems(
        OrderingResult ranked,
        INamedTypeSymbol type,
        List<WireMember> found
    )
    {
        foreach (var problem in ranked.Problems)
        {
            var first = found[problem.Indexes[0]];
            ISymbol at = first.Property;
            switch (problem.Fault)
            {
                case OrderingFault.NegativeOrder:
                    Report(
                        OtsDiagnostics.NegativeOrder,
                        at,
                        type.Name,
                        first.WireName,
                        first.Order!.Value
                    );
                    break;
                case OrderingFault.DuplicateOrder:
                    Report(
                        OtsDiagnostics.DuplicateOrder,
                        at,
                        type.Name,
                        string.Join(", ", problem.Names.Select(n => "'" + n + "'")),
                        first.Order!.Value,
                        problem.Level
                    );
                    break;
                case OrderingFault.DuplicateMemberName:
                    Report(
                        OtsDiagnostics.DuplicateMemberName,
                        at,
                        type.Name,
                        first.WireName,
                        string.Join(
                            ", ",
                            problem.Indexes.Select(i =>
                                found[i].Property.ContainingType.Name + "." + found[i].Property.Name
                            )
                        )
                    );
                    break;
                default:
                    Report(OtsDiagnostics.InvalidMemberName, at, type.Name, first.WireName);
                    break;
            }
        }

        return ranked.Problems.Count > 0;
    }

    /// <summary>Chooses how the generated read builds the value: an object initializer, or the one constructor that names data members.</summary>
    private bool ChooseConstructor(WireObject @object)
    {
        var type = @object.Symbol;
        var accessible = type
            .InstanceConstructors.Where(c =>
                _compilation.IsSymbolAccessibleWithin(c, _compilation.Assembly)
            )
            .ToList();
        bool Initializable(IPropertySymbol property) =>
            property.SetMethod is { IsInitOnly: true } setter
            && (
                setter.DeclaredAccessibility == Accessibility.Public
                || _compilation.IsSymbolAccessibleWithin(setter, _compilation.Assembly)
            );

        var members = @object.Members;
        if (
            accessible.Any(c => c.Parameters.Length == 0)
            && members.All(m => Initializable(m.Property))
        )
        {
            return true;
        }

        IMethodSymbol? best = null;
        List<WireMember>? bestBound = null;
        foreach (var constructor in accessible.Where(c => c.Parameters.Length > 0))
        {
            var bound = new List<WireMember>();
            var matches = true;
            foreach (var parameter in constructor.Parameters)
            {
                var member = BindParameter(parameter, members);
                if (member is null || bound.Contains(member))
                {
                    matches = false;
                    break;
                }

                bound.Add(member);
            }

            // a required member is set in the object initializer too, so it needs an init accessor even when a parameter binds it
            if (
                matches
                && members.All(m =>
                    (bound.Contains(m) && !m.Property.IsRequired) || Initializable(m.Property)
                )
                && (best is null || constructor.Parameters.Length > best.Parameters.Length)
            )
            {
                best = constructor;
                bestBound = bound;
            }
        }

        if (best is null)
        {
            Report(
                OtsDiagnostics.NotConstructible,
                type,
                type.Name,
                "has no accessible constructor whose parameters name data members, and init accessors, that cover every data member; give each member an init accessor, or write a positional record"
            );
            return false;
        }

        @object.Constructor = best;
        @object.ConstructorMembers.AddRange(bestBound!);
        return true;
    }

    /// <summary>The data member a constructor parameter stands for: the same name and type, the exact spelling first; <see langword="null"/> when it is none or ambiguous.</summary>
    private static WireMember? BindParameter(
        IParameterSymbol parameter,
        IReadOnlyList<WireMember> members
    )
    {
        var named = members
            .Where(m =>
                string.Equals(m.PropertyName, parameter.Name, StringComparison.OrdinalIgnoreCase)
                && SymbolEqualityComparer.Default.Equals(m.Property.Type, parameter.Type)
            )
            .ToList();
        var exact = named
            .Where(m => string.Equals(m.PropertyName, parameter.Name, StringComparison.Ordinal))
            .ToList();
        return exact.Count == 1 ? exact[0]
            : exact.Count == 0 && named.Count == 1 ? named[0]
            : null;
    }

    /// <summary>Whether the generated code can name the type: not private or protected, not file-local, visible to this assembly.</summary>
    private bool CheckAccessible(INamedTypeSymbol type)
    {
        if (type.IsFileLocal || !_compilation.IsSymbolAccessibleWithin(type, _compilation.Assembly))
        {
            Report(
                OtsDiagnostics.NotConstructible,
                type,
                type.Name,
                "is not accessible to the generated code (it is private, protected or file-local, or internal to another assembly)"
            );
            return false;
        }

        return true;
    }

    private bool ClaimName(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        var name = TypeExpressions.QualifiedName(original);
        if (_typeNames.TryGetValue(name, out var other))
        {
            if (SymbolEqualityComparer.Default.Equals(other, original))
            {
                return true;
            }

            Report(
                OtsDiagnostics.DuplicateTypeName,
                type,
                original.ToDisplayString(),
                other.ToDisplayString(),
                name
            );
            return false;
        }

        _typeNames[name] = original;
        return true;
    }

    private void CheckContractArguments(INamedTypeSymbol type)
    {
        var contract = type.GetAttributes().FirstOrDefault(a => IsAttribute(a, DATA_CONTRACT));
        if (contract is null)
        {
            return;
        }

        foreach (var argument in contract.NamedArguments)
        {
            Report(OtsDiagnostics.ContractArgument, type, type.Name, argument.Key);
        }
    }

    private void CheckForeignAttributes(ISymbol symbol, string displayName)
    {
        if (symbol is INamedTypeSymbol { IsSerializable: true })
        {
            Report(OtsDiagnostics.ForeignAttribute, symbol, displayName, "[Serializable]");
        }

        if (symbol is INamedTypeSymbol named)
        {
            foreach (var @interface in named.AllInterfaces)
            {
                var interfaceName = @interface.ToDisplayString();
                if (
                    interfaceName == "System.Runtime.Serialization.ISerializable"
                    || interfaceName == "System.Xml.Serialization.IXmlSerializable"
                )
                {
                    Report(OtsDiagnostics.ForeignAttribute, symbol, displayName, @interface.Name);
                }
            }
        }

        foreach (var attribute in symbol.GetAttributes())
        {
            var name = attribute.AttributeClass?.ToDisplayString() ?? string.Empty;
            if (name == COLLECTION_DATA_CONTRACT)
            {
                Report(OtsDiagnostics.CollectionContract, symbol, displayName);
            }
            else if (
                name.StartsWith("System.Text.Json.", StringComparison.Ordinal)
                || name.StartsWith("MessagePack.", StringComparison.Ordinal)
                || name.StartsWith("Newtonsoft.Json.", StringComparison.Ordinal)
                || name.StartsWith("System.Xml.Serialization.", StringComparison.Ordinal)
            )
            {
                Report(
                    OtsDiagnostics.ForeignAttribute,
                    symbol,
                    displayName,
                    "[" + attribute.AttributeClass!.Name.Replace("Attribute", string.Empty) + "]"
                );
            }
        }
    }

    /// <summary>The key slot of a map: a <c>string</c> or a <c>uuid</c> (OT-WIRE-511, 513, 514); anything else is <c>invalid-map-key</c>.</summary>
    private WireNode? MapKey(INamedTypeSymbol map, string path, ISymbol? origin)
    {
        var key = map.TypeArguments[0];
        if (
            key.SpecialType == SpecialType.System_String
            && key.NullableAnnotation != NullableAnnotation.Annotated
        )
        {
            return new WireNode(WireKind.Text, key);
        }

        if (key is INamedTypeSymbol named && QualifiedMetadataName(named) == "System.Guid")
        {
            return new WireNode(WireKind.Uuid, key);
        }

        Report(
            OtsDiagnostics.InvalidMapKey,
            origin,
            key.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            path
        );
        return null;
    }

    private WireNode? Refuse(ITypeSymbol type, string path, ISymbol? origin, string replacement)
    {
        Report(
            OtsDiagnostics.NoSlot,
            origin,
            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            path,
            replacement
        );
        return null;
    }

    private void ReportMutable(
        ITypeSymbol type,
        string path,
        ISymbol? origin,
        string replacement
    ) =>
        Report(
            OtsDiagnostics.MutableCollection,
            origin,
            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            path,
            replacement
        );

    private void Report(DiagnosticDescriptor descriptor, ISymbol? at, params object[] arguments)
    {
        var location = at?.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None;
        _diagnostics.Add(Diagnostic.Create(descriptor, location, arguments));
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAttribute(AttributeData attribute, string fullName) =>
        attribute.AttributeClass is { } attributeClass
        && string.Equals(attributeClass.ToDisplayString(), fullName, StringComparison.Ordinal);

    private static bool HasAttribute(ISymbol symbol, string fullName) =>
        symbol.GetAttributes().Any(a => IsAttribute(a, fullName));

    /// <summary>The namespace and metadata name of a type (<c>System.Collections.Generic.List`1</c>).</summary>
    internal static string QualifiedMetadataName(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        return original.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString() + "." + original.MetadataName
            : original.MetadataName;
    }

    /// <summary>The readable name of the codec class of an object: the type id, then <c>Of</c> and the arguments for a closed generic. Two types can still share it; <see cref="NameResolver"/> keeps them apart.</summary>
    internal static string BaseName(WireObject @object) =>
        @object.Arguments.Count == 0
            ? @object.Stem + "Codec"
            : @object.Stem + "Of" + string.Join("And", @object.Arguments.Select(Mangle)) + "Codec";

    /// <summary>
    /// Renames the codec classes of the types that share their simple name with a type of another namespace (OT-CAT-097): the
    /// name then carries the namespace, so it is the same whatever else is compiled beside the two types and code that is
    /// generated before the compilation can write it. Returns the qualified names of those types.
    /// </summary>
    internal HashSet<string> QualifySharedNames()
    {
        var shared = new HashSet<string>(
            _objectList
                .Select(o => o.Symbol.OriginalDefinition)
                .Concat(_unionList.Select(u => u.Symbol.OriginalDefinition))
                .Concat(_enumList.Select(e => e.Symbol.OriginalDefinition))
                .Select(s => (s.Name, Qualified: TypeExpressions.QualifiedName(s)))
                .Distinct()
                .GroupBy(s => s.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .SelectMany(g => g.Select(s => s.Qualified)),
            StringComparer.Ordinal
        );
        if (shared.Count == 0)
        {
            return shared;
        }

        foreach (var union in _unionList)
        {
            union.Stem = Stem(union.Symbol, shared);
            union.CodecName = union.Stem + "Codec";
        }

        foreach (var enumeration in _enumList)
        {
            enumeration.Stem = Stem(enumeration.Symbol, shared);
            enumeration.CodecName = enumeration.Stem + "Codec";
        }

        foreach (var @object in _objectList)
        {
            @object.Stem = Stem(@object.Symbol, shared);
        }

        // a closed generic is named from its arguments, so those are named first
        var named = new HashSet<WireObject>();
        void Name(WireObject @object)
        {
            if (named.Add(@object))
            {
                foreach (var argument in @object.Arguments)
                {
                    for (var node = argument; node is not null; node = node.Item)
                    {
                        if (node.Contract is { } contract)
                        {
                            Name(contract);
                        }
                    }
                }

                @object.CodecName = BaseName(@object);
            }
        }

        foreach (var @object in _objectList)
        {
            Name(@object);
        }

        return shared;
    }

    /// <summary>The start of the codec class name of a declared type: its name, with its namespace when the name is shared.</summary>
    internal static string Stem(INamedTypeSymbol type, ICollection<string> shared)
    {
        var name = TypeExpressions.QualifiedName(type);
        return shared.Contains(name) ? name.Replace('.', '_') : type.OriginalDefinition.Name;
    }

    private static string Trim(string codecName) =>
        codecName.Substring(0, codecName.Length - "Codec".Length);

    private static string Label(WireNode node) =>
        node.Kind == WireKind.List
            ? (node.Type.Name == "IReadOnlyCollection" ? "Collection" : "List")
        : node.Kind == WireKind.Map ? (node.Key!.Kind == WireKind.Uuid ? "UuidMap" : "Map")
        : "Nullable";

    /// <summary>A name for a slot that is safe in an identifier: the kind for a scalar, the type id for a type, <c>ListOf</c> for a list.</summary>
    internal static string Mangle(WireNode node)
    {
        switch (node.Kind)
        {
            case WireKind.Ref:
            case WireKind.Generic:
                return Trim(node.Contract!.CodecName);
            case WireKind.Union:
                return Trim(node.Union!.CodecName);
            case WireKind.Enum:
            case WireKind.Flags:
                return Trim(node.Enumeration!.CodecName);
            case WireKind.List:
            case WireKind.Map:
            case WireKind.Nullable:
                var depth = 1;
                var label = Label(node);
                var inner = node.Item!;
                while (inner.Kind == node.Kind && Label(inner) == label)
                {
                    depth++;
                    inner = inner.Item!;
                }

                return label
                    + (depth > 1 ? depth.ToString(CultureInfo.InvariantCulture) : string.Empty)
                    + "Of"
                    + Mangle(inner);
            default:
                return node.Kind.RuntimeName();
        }
    }
}
