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
/// The rules of <c>spec/catalog.md</c> that a C# contract can break and S2 does not already refuse: names, enums, free text,
/// generics, unions and the finite-value rule. A fault is an <c>OTS</c> error that starts with the code of section 12, so a
/// catalog the format would refuse is never written. The rules the C# language cannot break (a repeated parameter, a parent
/// cycle, an unknown name, a wrong arity, a wrong position or tag) hold by construction.
/// </summary>
internal sealed partial class CatalogRules
{
    private const int MAX_NESTING = 64;
    private const int MAX_EXPRESSION_LENGTH = 4096;
    private const int MAX_CLOSED_USES = 1024;

    private readonly CatalogDocument _document;
    private readonly List<Diagnostic> _faults;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogObject> _templates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogObject> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogUnion> _unions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enums = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nonRegular = new(StringComparer.Ordinal);

    private CatalogRules(CatalogDocument document, List<Diagnostic> faults)
    {
        _document = document;
        _faults = faults;
        foreach (var type in document.Types)
        {
            switch (type)
            {
                case CatalogObject o:
                    _objects[o.Name] = o;
                    if (o.Parameters.Count > 0)
                    {
                        _templates[o.Name] = o;
                    }

                    break;
                case CatalogUnion u:
                    _unions[u.Name] = u;
                    break;
                case CatalogEnum e:
                    _enums.Add(e.Name);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>The title and the version of the catalog when both are valid; otherwise <see langword="null"/> with <c>OTS0029</c> reported.</summary>
    internal static (string Title, string Version)? CheckInfo(
        CatalogInfo info,
        List<Diagnostic> faults
    )
    {
        var ok = true;
        if (string.IsNullOrEmpty(info.Title))
        {
            faults.Add(
                Diagnostic.Create(
                    OtsDiagnostics.CatalogInfoFault,
                    Location.None,
                    "the title is missing; set the MSBuild property OpenTransportCatalogTitle"
                )
            );
            ok = false;
        }
        else if (
            CatalogText.Fault(info.Title!, CatalogText.MAX_TITLE_LENGTH, singleLine: true) is
            { } fault
        )
        {
            faults.Add(
                Diagnostic.Create(
                    OtsDiagnostics.CatalogInfoFault,
                    Location.None,
                    "the title " + fault
                )
            );
            ok = false;
        }

        if (string.IsNullOrEmpty(info.Version))
        {
            faults.Add(
                Diagnostic.Create(
                    OtsDiagnostics.CatalogInfoFault,
                    Location.None,
                    "the version is missing; set the MSBuild property OpenTransportCatalogVersion to <major>.<minor>"
                )
            );
            ok = false;
        }
        else if (!IsVersion(info.Version!))
        {
            faults.Add(
                Diagnostic.Create(
                    OtsDiagnostics.CatalogInfoFault,
                    Location.None,
                    "the version '"
                        + info.Version
                        + "' is not <major>.<minor> with decimal integers and no leading zero (OT-CAT-003)"
                )
            );
            ok = false;
        }

        return ok ? (info.Title!, info.Version!) : null;
    }

    /// <summary>
    /// Checks the document, reduces <paramref name="candidates"/> to the minimal <c>closedUses</c> (OT-CAT-004) and stores them
    /// in it. Every fault is added to <paramref name="faults"/>; the document is not to be written when there is one.
    /// </summary>
    internal static void Check(
        CatalogDocument document,
        IReadOnlyList<NamedExpr> candidates,
        List<Diagnostic> faults
    )
    {
        var rules = new CatalogRules(document, faults);
        rules.CheckNames();
        rules.CheckEnums();
        rules.CheckTexts();
        rules.CheckClientDefaults();
        rules.CheckExpressions();
        rules.CheckRegularGenerics();
        rules.CheckServices();
        // a fault of the builder (a union the format cannot express) counts too: the closing of generics and the finite values
        // are only worth computing on a document that has none
        if (faults.Count > 0)
        {
            return;
        }

        rules.ReduceClosedUses(candidates);
        if (faults.Count == 0)
        {
            rules.CheckFiniteValues();
        }

        if (faults.Count == 0)
        {
            rules.CheckClientDefaultReachability();
        }
    }

    private static bool IsVersion(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 2 && parts.All(IsCanonicalInteger);
    }

    private static bool IsCanonicalInteger(string text) =>
        text.Length > 0
        && text.All(c => c >= '0' && c <= '9')
        && (text.Length == 1 || text[0] != '0');

    private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || (c >= '0' && c <= '9');

    private static bool IsTypeName(string name) =>
        name.Length > 0 && name[0] >= 'A' && name[0] <= 'Z' && name.All(IsAsciiLetterOrDigit);

    private static bool IsEnumMemberName(string name) =>
        name.Length > 0 && IsAsciiLetter(name[0]) && name.All(IsAsciiLetterOrDigit);

    private static string Lowered(string name) =>
        char.ToLowerInvariant(name[0]) + name.Substring(1);

    private void Fault(DiagnosticDescriptor descriptor, ISymbol? at, string code, string message)
    {
        // one fault per element and code: an expression that is faulty in many places says so once
        var location = at?.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None;
        if (_reported.Add(code + "|" + at?.ToDisplayString() + "|" + message))
        {
            _faults.Add(
                Diagnostic.Create(
                    descriptor,
                    location,
                    code,
                    location == Location.None && at?.ContainingAssembly is { } assembly
                        ? message
                            + " (symbol '"
                            + at.ToDisplayString()
                            + "' in assembly '"
                            + assembly.Identity.GetDisplayName()
                            + "')"
                        : message
                )
            );
        }
    }

    private void CheckNames()
    {
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in _document.Types.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var name = type.Name;
            if (!IsTypeName(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "invalid-type-name",
                    "type name '"
                        + name
                        + "' does not match ^[A-Z][A-Za-z0-9]*$ (OT-CAT-010); rename the type"
                );
                continue;
            }

            if (!folded.ContainsKey(name.ToUpperInvariant()))
            {
                folded[name.ToUpperInvariant()] = name;
            }
            else if (folded[name.ToUpperInvariant()] == name)
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "duplicate-type-name",
                    "type name '"
                        + name
                        + "' is declared twice (OT-CAT-010): two contract types, or two closures of one, have the simple name '"
                        + name
                        + "'; a catalog type is named by its simple name, so rename one of them"
                );
                continue;
            }
            else
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "name-case-collision",
                    "type name '"
                        + name
                        + "' differs from '"
                        + folded[name.ToUpperInvariant()]
                        + "' only in case: both would be one file or one identifier in generated code (OT-CAT-010)"
                );
            }

            if (CatalogNames.DartBuiltInTypeNames.Contains(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "reserved-word",
                    "'"
                        + name
                        + "' is a built-in identifier of Dart and cannot be declared as a type (OT-CAT-093)"
                );
            }

            if (name == CatalogNames.CLOSED_USE_ROOTS)
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "reserved-type-name",
                    "'"
                        + name
                        + "' is the name of a type that the C# contract-type generator writes for closed uses; rename the type"
                );
            }

            if (CatalogNames.DeviceNames.Contains(name.ToUpperInvariant()))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "reserved-type-name",
                    "'"
                        + name
                        + "' is a Windows device name that a file <Name>.g.cs would open, which the C# contract-type generator refuses; rename the type"
                );
            }

            if (CatalogNames.CoreTypeNames.Contains(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "reserved-type-name",
                    "'"
                        + name
                        + "' shadows a core type of C# or Dart in generated code (OT-CAT-091); rename the type"
                );
            }

            switch (type)
            {
                case CatalogObject o:
                    CheckParameters(o);
                    CheckMemberNames(o.Name, o.Parameters, o.Members);
                    break;
                case CatalogUnion u:
                    CheckMemberNames(u.Name, [], u.Members);
                    break;
                default:
                    break;
            }
        }
    }

    private void CheckParameters(CatalogObject type)
    {
        foreach (var parameter in type.Parameters)
        {
            if (!IsTypeName(parameter))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "invalid-name",
                    "type parameter '"
                        + parameter
                        + "' of '"
                        + type.Name
                        + "' does not match ^[A-Z][A-Za-z0-9]*$ (OT-CAT-010)"
                );
                continue;
            }

            if (
                _objects.ContainsKey(parameter)
                || _unions.ContainsKey(parameter)
                || _enums.Contains(parameter)
            )
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "parameter-shadows-type",
                    "type parameter '"
                        + parameter
                        + "' of '"
                        + type.Name
                        + "' has the name of a declared type (OT-CAT-010); name it T, TValue or similar"
                );
            }

            if (
                CatalogNames.CoreTypeNames.Contains(parameter)
                || CatalogNames.DartBuiltInTypeNames.Contains(parameter)
            )
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    type.Symbol,
                    "reserved-type-parameter-name",
                    "type parameter '"
                        + parameter
                        + "' of '"
                        + type.Name
                        + "' has the name of a type that generated code uses unqualified (OT-CAT-094)"
                );
            }
        }
    }

    private void CheckMemberNames(
        string owner,
        IReadOnlyList<string> parameters,
        IReadOnlyList<CatalogMember> members
    )
    {
        foreach (var member in members)
        {
            var name = member.Name;
            var at = member.Symbol;
            var label = "'" + owner + "." + member.Symbol.Name + "' (wire name '" + name + "')";
            if (CatalogNames.DartReservedWords.Contains(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "reserved-word",
                    label
                        + " is a reserved word of Dart, which has no escape (OT-CAT-093); rename the member"
                );
            }
            else if (CatalogNames.DartCoreTypeIdentifiers.Contains(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "reserved-word",
                    label
                        + " has the name of a core type of Dart, which a field of that name hides inside its class (OT-CAT-093); rename the member"
                );
            }
            else if (parameters.Any(p => Lowered(p) == name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "member-named-as-type-parameter",
                    label
                        + " has the name of a type parameter of '"
                        + owner
                        + "' in another first-letter case (OT-CAT-092); rename the member"
                );
            }
            else if (CatalogNames.ReservedMemberNames.Contains(name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "reserved-member-name",
                    label
                        + " is a member that C# or Dart defines on every object (OT-CAT-092); rename the member"
                );
            }
            else if (name == Lowered(owner))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "member-named-as-its-type",
                    label
                        + " has the name of its enclosing type in another first-letter case (OT-CAT-092); rename the member"
                );
            }
        }
    }

    private void CheckEnums()
    {
        foreach (
            var enumeration in _document
                .Types.OfType<CatalogEnum>()
                .OrderBy(e => e.Name, StringComparer.Ordinal)
        )
        {
            if (enumeration.Members.Count == 0)
            {
                Fault(
                    OtsDiagnostics.CatalogEnum,
                    enumeration.Symbol,
                    "schema",
                    "enum '"
                        + enumeration.Name
                        + "' has no member; an enum entry needs at least one"
                );
            }

            var folded = new Dictionary<string, string>(StringComparer.Ordinal);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in enumeration.Members)
            {
                var label = "'" + enumeration.Name + "." + member.Symbol.Name + "'";
                if (!IsEnumMemberName(member.Name))
                {
                    Fault(
                        OtsDiagnostics.CatalogName,
                        member.Symbol,
                        "invalid-name",
                        label
                            + " does not match ^[A-Za-z][A-Za-z0-9]*$ (OT-CAT-010); rename the constant"
                    );
                }
                else if (CatalogNames.DartReservedWords.Contains(member.Name))
                {
                    Fault(
                        OtsDiagnostics.CatalogName,
                        member.Symbol,
                        "reserved-word",
                        label
                            + " is, with its first letter lowered, a reserved word of Dart (OT-CAT-093); rename the constant"
                    );
                }
                else if (CatalogNames.DartCoreTypeIdentifiers.Contains(member.Name))
                {
                    Fault(
                        OtsDiagnostics.CatalogName,
                        member.Symbol,
                        "reserved-word",
                        label
                            + " is, with its first letter lowered, the name of a core type of Dart (OT-CAT-093); rename the constant"
                    );
                }
                else if (CatalogNames.ReservedEnumMemberNames.Contains(member.Name))
                {
                    Fault(
                        OtsDiagnostics.CatalogName,
                        member.Symbol,
                        "reserved-member-name",
                        label
                            + " is a member that a Dart enum defines itself (OT-CAT-092); rename the constant"
                    );
                }
                else if (folded.ContainsKey(member.Name.ToUpperInvariant()))
                {
                    Fault(
                        OtsDiagnostics.CatalogName,
                        member.Symbol,
                        "name-case-collision",
                        label
                            + " differs from '"
                            + folded[member.Name.ToUpperInvariant()]
                            + "' only in case: both would be one identifier in generated code (OT-CAT-010)"
                    );
                }
                else
                {
                    folded[member.Name.ToUpperInvariant()] = member.Symbol.Name;
                }

                if (values.TryGetValue(member.Value, out var other))
                {
                    Fault(
                        OtsDiagnostics.CatalogEnum,
                        member.Symbol,
                        "duplicate-enum-value",
                        label
                            + " has the value "
                            + member.Value
                            + " of '"
                            + enumeration.Name
                            + "."
                            + other
                            + "'; an alias is a second name for one value"
                    );
                }
                else
                {
                    values[member.Value] = member.Symbol.Name;
                }

                if (enumeration.IsFlags && member.Value.StartsWith("-", StringComparison.Ordinal))
                {
                    Fault(
                        OtsDiagnostics.CatalogEnum,
                        member.Symbol,
                        "flags-negative-value",
                        label
                            + " = "
                            + member.Value
                            + " is negative: a flags value is a set of bits"
                    );
                }
            }
        }
    }

    private void CheckClientDefaults()
    {
        var caseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var union in _unions.Values)
        {
            foreach (var c in union.Cases)
            {
                caseNames.Add(c.Type);
            }
        }

        var enums = _document
            .Types.OfType<CatalogEnum>()
            .ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var type in _document.Types)
        {
            var unionOrCase = type is CatalogUnion || caseNames.Contains(type.Name);
            var parameters = type is CatalogObject o ? o.Parameters : Array.Empty<string>();
            foreach (var member in OwnMembers(type))
            {
                if (member.ClientDefaultState == ClientDefaultState.None)
                {
                    continue;
                }

                var label = type.Name + "." + member.Symbol.Name;
                if (unionOrCase)
                {
                    Fault(
                        OtsDiagnostics.ClientDefault,
                        member.Symbol,
                        "client-default-ineligible",
                        "'"
                            + label
                            + "' is a member of a union or of a union case, and a client default stops at the case constructor, so it is not eligible in v1 (OT-CAT-110)"
                    );
                    continue;
                }

                if (member.ClientDefaultFault is { } fault)
                {
                    Fault(
                        OtsDiagnostics.ClientDefault,
                        member.Symbol,
                        "client-default-not-constant",
                        fault
                    );
                    continue;
                }

                if (
                    CatalogClientDefault.TryWrite(
                        member.Type,
                        parameters,
                        enums,
                        member.ClientDefaultState,
                        member.ClientDefaultValue,
                        label,
                        out var json,
                        out var code,
                        out var message
                    )
                )
                {
                    member.ClientDefaultJson = json;
                    continue;
                }

                Fault(
                    code == "invalid-text"
                        ? OtsDiagnostics.InvalidText
                        : OtsDiagnostics.ClientDefault,
                    member.Symbol,
                    code,
                    message
                );
            }
        }
    }

    private void CheckTexts()
    {
        foreach (var type in _document.Types)
        {
            CheckDescription(type.Symbol, type.Name, type.Description);
            foreach (var member in OwnMembers(type))
            {
                CheckDescription(
                    member.Symbol,
                    type.Name + "." + member.Symbol.Name,
                    member.Description
                );
            }

            if (type is CatalogEnum enumeration)
            {
                foreach (var member in enumeration.Members)
                {
                    CheckDescription(
                        member.Symbol,
                        enumeration.Name + "." + member.Symbol.Name,
                        member.Description
                    );
                }
            }
        }
    }

    private void CheckDescription(ISymbol symbol, string label, string? description)
    {
        if (description is null)
        {
            return;
        }

        var fault =
            description.Length == 0
                ? "is empty: a description is a non-empty string"
                : CatalogText.Fault(
                    description,
                    CatalogText.MAX_DESCRIPTION_LENGTH,
                    singleLine: false
                );
        if (fault is not null)
        {
            Fault(
                OtsDiagnostics.InvalidText,
                symbol,
                "invalid-text",
                "the [Description] of '" + label + "' " + fault
            );
        }
    }

    private static IReadOnlyList<CatalogMember> OwnMembers(CatalogType type) =>
        type switch
        {
            CatalogObject o => o.Members,
            CatalogUnion u => u.Members,
            _ => [],
        };

    /// <summary>A fault of the generics family (<c>OTS0033</c>).</summary>
    private void Generic(ISymbol? at, string code, string message) =>
        Fault(OtsDiagnostics.CatalogGeneric, at, code, message);

    /// <summary>Checks one expression (OT-CAT-052, 053, 054, 055); <paramref name="parameters"/> are the type parameters in scope.</summary>
    private void CheckExpression(
        TypeExpr expression,
        ISymbol? at,
        string label,
        List<string> parameters
    )
    {
        if (expression.Text.Length > MAX_EXPRESSION_LENGTH)
        {
            Generic(
                at,
                "schema",
                "the type expression of "
                    + label
                    + " is "
                    + expression.Text.Length.ToString(CultureInfo.InvariantCulture)
                    + " characters long and the most is "
                    + MAX_EXPRESSION_LENGTH.ToString(CultureInfo.InvariantCulture)
                    + " (OT-CAT-052)"
            );
        }
        else if (expression.Depth > MAX_NESTING)
        {
            Generic(
                at,
                "type-nesting-too-deep",
                "the type of "
                    + label
                    + " nests "
                    + expression.Depth.ToString(CultureInfo.InvariantCulture)
                    + " levels and the most is "
                    + MAX_NESTING.ToString(CultureInfo.InvariantCulture)
                    + ", the depth limit of a value (OT-CAT-053)"
            );
        }

        foreach (var node in expression.Nodes())
        {
            if (node is MapExpr { BadKey: { } key })
            {
                Generic(
                    at,
                    "invalid-map-key",
                    "map key '"
                        + key
                        + "' in the type of "
                        + label
                        + " is not a string or a uuid; a type parameter is refused as a key too, because a template is written once (OT-CAT-051, OT-WIRE-514); use a string or System.Guid key, or wrap the map in a contract type"
                );
            }
            else if (node is InvalidExpr)
            {
                Generic(
                    at,
                    "invalid-type-expression",
                    "the type '"
                        + node.Text
                        + "' of "
                        + label
                        + " has no type expression in the catalog (OT-CAT-050)"
                );
            }
            else if (node is NamedExpr { Arguments.Count: > 0 } use)
            {
                foreach (var argument in use.Arguments.Where(a => a.IsCollection))
                {
                    Generic(
                        at,
                        "generic-argument-is-collection",
                        "'"
                            + argument.Text
                            + "' in the type of "
                            + label
                            + " is a collection and cannot be an argument of '"
                            + use.Name
                            + "': a generated DTO owns and freezes its collections, which it cannot do for a member typed by a type parameter; wrap the collection in a contract type (OT-CAT-054)"
                    );
                }
            }
            else if (
                node is NullableExpr { Inner: NamedExpr { Arguments.Count: 0 } bare }
                && parameters.Contains(bare.Name)
            )
            {
                Generic(
                    at,
                    "nullable-type-parameter",
                    "the type of "
                        + label
                        + " makes the type parameter '"
                        + bare.Name
                        + "' nullable; in C# 'T?' on an unconstrained type parameter is no Nullable<T>, so the argument itself must say it is nullable, as in Box<int?> (OT-CAT-055)"
                );
            }
        }
    }

    private void CheckExpressions()
    {
        foreach (var type in _document.Types)
        {
            IReadOnlyList<string> parameters = type is CatalogObject o ? o.Parameters : [];
            foreach (var member in OwnMembers(type))
            {
                CheckExpression(
                    member.Type,
                    member.Symbol,
                    "'" + type.Name + "." + member.Symbol.Name + "'",
                    parameters.ToList()
                );
            }

            if (type is CatalogObject { Parent: { } parent } owner)
            {
                CheckExpression(
                    parent,
                    owner.Symbol,
                    "the parent of '" + owner.Name + "'",
                    parameters.ToList()
                );
            }
        }
    }

    /// <summary>The member types and the parent of a template, as expressions.</summary>
    private static IEnumerable<TypeExpr> Expressions(CatalogObject type) =>
        type.Members.Select(m => m.Type).Concat(type.Parent is null ? [] : [type.Parent]);

    private void CheckRegularGenerics()
    {
        var uses = _templates.Values.ToDictionary(
            t => t.Name,
            t =>
                Expressions(t)
                    .SelectMany(e => e.Nodes())
                    .OfType<NamedExpr>()
                    .Where(n => n.Arguments.Count > 0 && _templates.ContainsKey(n.Name))
                    .ToList(),
            StringComparer.Ordinal
        );

        bool Reaches(string from, string to)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push(from);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current == to)
                {
                    return true;
                }

                if (seen.Add(current))
                {
                    foreach (var next in uses[current])
                    {
                        stack.Push(next.Name);
                    }
                }
            }

            return false;
        }

        foreach (var template in _templates.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var own = string.Join(",", template.Parameters);
            foreach (var use in uses[template.Name])
            {
                if (
                    Reaches(use.Name, template.Name)
                    && string.Join(",", use.Arguments.Select(a => a.Text)) != own
                )
                {
                    _nonRegular.Add(template.Name);
                    Generic(
                        template.Symbol,
                        "non-regular-generic",
                        "'"
                            + template.Name
                            + "' names '"
                            + use.Text
                            + "' on a path back to itself with arguments other than its own parameters <"
                            + own
                            + ">: closing it would never end (OT-CAT-022)"
                    );
                }
            }
        }
    }
}
