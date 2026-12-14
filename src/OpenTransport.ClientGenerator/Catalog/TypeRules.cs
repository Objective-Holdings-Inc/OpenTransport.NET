// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// The rules of <c>catalog.md</c> sections 3 and 4 that a schema cannot express: declared types, type expressions,
/// member order and position, inheritance, enums, unions and finite values. The faults are findings with the codes of
/// section 12, at the JSON pointers the conformance file <c>refusals.json</c> states.
/// </summary>
internal sealed partial class TypeRules
{
    private static readonly Dictionary<string, (BigInteger Min, BigInteger Max)> _ranges = new(
        StringComparer.Ordinal
    )
    {
        ["int8"] = (sbyte.MinValue, sbyte.MaxValue),
        ["int16"] = (short.MinValue, short.MaxValue),
        ["int32"] = (int.MinValue, int.MaxValue),
        ["int64"] = (long.MinValue, long.MaxValue),
        ["uint8"] = (0, byte.MaxValue),
        ["uint16"] = (0, ushort.MaxValue),
        ["uint32"] = (0, uint.MaxValue),
        ["uint64"] = (0, ulong.MaxValue),
    };

    private readonly CatalogModel _model;
    private readonly List<Finding> _findings;
    private readonly Dictionary<string, ObjectDecl> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EnumDecl> _enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnionDecl> _unions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declared = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unionBases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _caseOwner = new(StringComparer.Ordinal);

    /// <summary>Creates the rules over a model; faults are added to <paramref name="findings"/>.</summary>
    public TypeRules(CatalogModel model, List<Finding> findings)
    {
        _model = model;
        _findings = findings;
    }

    /// <summary>The object entry named <paramref name="name"/>, or null.</summary>
    public ObjectDecl? FindObject(string name) => _objects.GetValueOrDefault(name);

    /// <summary>The names of the declared types.</summary>
    public IReadOnlySet<string> DeclaredNames => _declared;

    /// <summary>The case types of the union <paramref name="union"/>; empty when it names no union.</summary>
    public IEnumerable<string> CaseTypes(string union) =>
        _unions.TryGetValue(union, out var u) ? u.Cases.Select(c => c.Type) : [];

    /// <summary>True when <paramref name="name"/> names an enum entry.</summary>
    public bool IsEnum(string name) => _enums.ContainsKey(name);

    /// <summary>The root of the parent chain of <paramref name="o"/>, or null when the chain has a cycle or a parent that does not resolve.</summary>
    public ObjectDecl? RootOf(ObjectDecl o) =>
        Chain(o) is { } chain && chain[0].Parent is null ? chain[0] : null;

    /// <summary>Runs every type rule.</summary>
    public void Run()
    {
        Declare();
        CheckRegularGenerics();
        foreach (var o in _model.Objects)
        {
            CheckObject(o);
        }

        foreach (var e in _model.Enums)
        {
            CheckEnum(e);
        }

        foreach (var u in _model.Unions)
        {
            CheckUnion(u);
        }

        CheckFiniteValues();
    }

    private static string Ordinal(int index) => index.ToString(CultureInfo.InvariantCulture);

    private static string Lowered(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private void Report(string code, string path, string message) =>
        _findings.Add(new Finding(code, path, message));

    private void Declare()
    {
        var firstPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);

        void Add(string name, int index)
        {
            var path = "/types/" + Ordinal(index);
            if (!firstPath.TryAdd(name, path))
            {
                Report(
                    "duplicate-type-name",
                    path + "/name",
                    $"the type name '{name}' is already declared at {firstPath[name]}"
                );
                return;
            }

            if (!folded.TryAdd(name.ToLowerInvariant(), name))
            {
                Report(
                    "name-case-collision",
                    path + "/name",
                    $"the type name '{name}' differs from '{folded[name.ToLowerInvariant()]}' only in case: both would be one file or one identifier in generated code (OT-CAT-010)"
                );
            }

            if (ReservedNames.DartBuiltInTypeNames.Contains(name))
            {
                Report(
                    "reserved-word",
                    path + "/name",
                    $"'{name}' is a built-in identifier of Dart and cannot be declared as a type (OT-CAT-093)"
                );
            }

            if (
                ReservedNames.CoreTypeNames.Contains(name)
                || name == ReservedNames.CLOSED_USE_ROOTS
                || ReservedNames.DeviceNames.Contains(name.ToUpperInvariant())
            )
            {
                Report(
                    "reserved-type-name",
                    path + "/name",
                    $"'{name}' shadows a core type of C# or Dart in generated code, or is a Windows device name that a file <Name>.g.cs would open (OT-CAT-091)"
                );
            }

            _declared.Add(name);
        }

        foreach (var o in _model.Objects)
        {
            Add(o.Name, o.Index);
            _objects.TryAdd(o.Name, o);
        }

        foreach (var e in _model.Enums)
        {
            Add(e.Name, e.Index);
            _enums.TryAdd(e.Name, e);
        }

        foreach (var u in _model.Unions)
        {
            Add(u.Name, u.Index);
            if (_unions.TryAdd(u.Name, u) && _objects.TryAdd(u.Name, UnionBase(u)))
            {
                _unionBases.Add(u.Name);
            }
        }
    }

    /// <summary>A union is the abstract base of its cases (OT-CAT-040): its own members are the first level of every case.</summary>
    private static ObjectDecl UnionBase(UnionDecl u) =>
        new(u.Index, u.Name, null, [], true, u.Members, u.Description, u.Obsolete);

    private void CheckObject(ObjectDecl o)
    {
        var path = "/types/" + Ordinal(o.Index);
        var parameters = new HashSet<string>(o.Parameters, StringComparer.Ordinal);
        foreach (var parameter in o.Parameters.Where(_declared.Contains))
        {
            Report(
                "parameter-shadows-type",
                path + "/parameters",
                $"the type parameter '{parameter}' has the name of a declared type"
            );
        }

        for (var k = 0; k < o.Parameters.Count; k++)
        {
            if (
                ReservedNames.CoreTypeNames.Contains(o.Parameters[k])
                || ReservedNames.DartBuiltInTypeNames.Contains(o.Parameters[k])
            )
            {
                Report(
                    "reserved-type-parameter-name",
                    $"{path}/parameters/{Ordinal(k)}",
                    $"the type parameter '{o.Parameters[k]}' has the name of a type that generated code uses unqualified, so inside the generic it would stand for the parameter and not for that type (OT-CAT-094)"
                );
            }
        }

        foreach (var m in o.Members)
        {
            CheckExpression(m.Type, $"{path}/members/{Ordinal(m.Index)}/type", parameters);
        }

        if (o.Parent is not null)
        {
            CheckParent(o, path + "/parent", parameters);
        }

        CheckOwnMembers(o, path);
        var chain = Chain(o);
        if (chain is null)
        {
            Report(
                "parent-cycle",
                path + "/parent",
                $"the parent chain of '{o.Name}' loops: {string.Join(" > ", WalkNames(o))}"
            );
            return;
        }

        CheckChain(o, chain, path);
        if (!o.Abstract)
        {
            foreach (var level in chain.Where(l => l != o && _unionBases.Contains(l.Name)))
            {
                if (_unions[level.Name].Cases.All(c => c.Type != o.Name))
                {
                    Report(
                        "union-subtype-not-case",
                        path + "/parent",
                        $"'{o.Name}' derives from the union '{level.Name}' and is not one of its cases: a slot of the union that holds it has no tag to write (OT-CAT-040)"
                    );
                }
            }
        }
    }

    private void CheckParent(ObjectDecl o, string path, HashSet<string> parameters)
    {
        var parent = CheckExpression(o.Parent!, path, parameters, allowAbstract: true);
        switch (parent)
        {
            case null:
                return;
            case NamedExpr named when _objects.TryGetValue(named.Name, out var baseType):
                if (!baseType.Abstract)
                {
                    Report(
                        "parent-not-abstract",
                        path,
                        $"'{baseType.Name}' is named as the parent of '{o.Name}' and is not abstract: a slot of the base type would drop the members of the subtype (OT-CAT-021)"
                    );
                }

                return;
            case NamedExpr named
                when !_declared.Contains(named.Name) && !parameters.Contains(named.Name):
                // an undeclared name: CheckExpression has reported it as unknown-type
                return;
            default:
                Report("parent-not-object", path, $"'{parent.Text}' does not name an object type");
                return;
        }
    }

    /// <summary>The names of the chain from a type upward, stopping when a name repeats.</summary>
    private List<string> WalkNames(ObjectDecl o)
    {
        var names = new List<string>();
        for (var current = o; current is not null; current = ParentOf(current))
        {
            names.Add(current.Name);
            if (names.Count(n => n == current.Name) > 1)
            {
                break;
            }
        }

        return names;
    }

    private ObjectDecl? ParentOf(ObjectDecl o)
    {
        if (o.Parent is null)
        {
            return null;
        }

        return TypeExpressions.TryParse(o.Parent, out _) is NamedExpr named
            ? _objects.GetValueOrDefault(named.Name)
            : null;
    }

    /// <summary>The chain from the root down to <paramref name="o"/>, or null when it has a cycle.</summary>
    private List<ObjectDecl>? Chain(ObjectDecl o)
    {
        var chain = new List<ObjectDecl>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = o; current is not null; current = ParentOf(current))
        {
            if (!seen.Add(current.Name))
            {
                return null;
            }

            chain.Insert(0, current);
        }

        return chain;
    }

    private void CheckOwnMembers(ObjectDecl o, string path)
    {
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var orders = new Dictionary<int, string>();
        foreach (var m in o.Members)
        {
            var memberPath = $"{path}/members/{Ordinal(m.Index)}";
            if (!names.TryAdd(m.Name, m.Index))
            {
                Report(
                    "duplicate-member-name",
                    memberPath + "/name",
                    $"'{o.Name}' declares the wire name '{m.Name}' twice"
                );
            }

            if (ReservedNames.DartReservedWords.Contains(m.Name))
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' is a reserved word of Dart, which has no escape (C# writes @{m.Name}) (OT-CAT-093)"
                );
            }
            else if (ReservedNames.DartCoreTypeIdentifiers.Contains(m.Name))
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' has the name of a core type of Dart, which a field of that name hides inside its class: final {m.Name} {m.Name}; does not compile, and Dart has no escape (OT-CAT-093)"
                );
            }
            else if (o.Parameters.Any(p => Lowered(p) == m.Name))
            {
                Report(
                    "member-named-as-type-parameter",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' has the name of a type parameter of '{o.Name}' in another first-letter case: a C# member cannot (CS0102) (OT-CAT-092)"
                );
            }
            else if (ReservedNames.ReservedMemberNames.Contains(m.Name))
            {
                Report(
                    "reserved-member-name",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' is a member that C# or Dart defines on every object: a generated member of that name would not compile (OT-CAT-092)"
                );
            }
            else if (m.Name == Lowered(o.Name))
            {
                Report(
                    "member-named-as-its-type",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' has the name of its enclosing type in another first-letter case: a C# member cannot (CS0542) (OT-CAT-092)"
                );
            }

            if (m.Order is { } order && !orders.TryAdd(order, m.Name))
            {
                Report(
                    "duplicate-order",
                    memberPath + "/order",
                    $"'{o.Name}.{m.Name}' has the order {order} of '{orders[order]}' in one level (OT-WIRE-523)"
                );
            }
        }
    }

    private void CheckChain(ObjectDecl o, List<ObjectDecl> chain, string path)
    {
        var inherited = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var level in chain.Take(chain.Count - 1))
        {
            foreach (var m in level.Members)
            {
                inherited.TryAdd(m.Name, level.Name);
            }
        }

        var hidden = false;
        foreach (var m in o.Members.Where(m => inherited.ContainsKey(m.Name)))
        {
            hidden = true;
            Report(
                "duplicate-member-name",
                $"{path}/members/{Ordinal(m.Index)}/name",
                $"'{o.Name}.{m.Name}' hides the member of '{inherited[m.Name]}': a wire name occurs once in a chain (OT-WIRE-523)"
            );
        }

        if (hidden || chain[0].Parent is not null || chain.Any(HasLocalFault))
        {
            // a fault is already reported, or the chain ends at a parent that does not resolve
            return;
        }

        var ranked = MemberOrder.Rank([
            .. chain.Select(level =>
                (IReadOnlyList<(string, int?)>)[.. level.Members.Select(m => (m.Name, m.Order))]
            ),
        ]);
        var ownLevel = chain.Count - 1;
        foreach (var m in o.Members)
        {
            var rank = ranked.ToList().IndexOf((ownLevel, m.Index));
            if (m.Position != rank)
            {
                Report(
                    "invalid-position",
                    $"{path}/members/{Ordinal(m.Index)}/position",
                    $"'{o.Name}.{m.Name}' has the position {m.Position}, its rank under OT-WIRE-523 is {rank}"
                );
            }
        }
    }

    private static bool HasLocalFault(ObjectDecl level) =>
        level.Members.GroupBy(m => m.Name, StringComparer.Ordinal).Any(g => g.Count() > 1)
        || level
            .Members.Where(m => m.Order is not null)
            .GroupBy(m => m.Order)
            .Any(g => g.Count() > 1);

    private void CheckEnum(EnumDecl e)
    {
        var path = "/types/" + Ordinal(e.Index);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<BigInteger, string>();
        var (min, max) = _ranges[e.Underlying];
        foreach (var m in e.Members)
        {
            var memberPath = $"{path}/members/{Ordinal(m.Index)}";
            if (!names.Add(m.Name))
            {
                Report(
                    "duplicate-enum-name",
                    memberPath + "/name",
                    $"'{e.Name}' declares the member '{m.Name}' twice"
                );
            }
            else if (ReservedNames.DartReservedWords.Contains(Lowered(m.Name)))
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' is, with its first letter lowered, a reserved word of Dart (OT-CAT-093)"
                );
            }
            else if (ReservedNames.DartCoreTypeIdentifiers.Contains(Lowered(m.Name)))
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' is, with its first letter lowered, the name of a core type of Dart, which a constant of that name hides inside the enum (OT-CAT-093)"
                );
            }
            else if (ReservedNames.ReservedEnumMemberNames.Contains(Lowered(m.Name)))
            {
                Report(
                    "reserved-member-name",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' is a member that a Dart enum defines itself (values, index, name, hashCode, toString, runtimeType, noSuchMethod) (OT-CAT-092)"
                );
            }
            else if (!folded.TryAdd(m.Name.ToLowerInvariant(), m.Name))
            {
                Report(
                    "name-case-collision",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' differs from '{folded[m.Name.ToLowerInvariant()]}' only in case: both would be one identifier in generated code (OT-CAT-010)"
                );
            }

            if (!values.TryAdd(m.Value, m.Name))
            {
                Report(
                    "duplicate-enum-value",
                    memberPath + "/value",
                    $"'{e.Name}.{m.Name}' has the value {m.Value} of '{values[m.Value]}'"
                );
            }

            if (m.Value < min || m.Value > max)
            {
                Report(
                    "enum-value-range",
                    memberPath + "/value",
                    $"'{e.Name}.{m.Name}' = {m.Value} is outside the range of {e.Underlying} ({min} to {max})"
                );
            }
            else if (e.Flags && m.Value < 0)
            {
                Report(
                    "flags-negative-value",
                    memberPath + "/value",
                    $"'{e.Name}.{m.Name}' = {m.Value} is negative: a flags value is a set of bits"
                );
            }
        }
    }

    private void CheckUnion(UnionDecl u)
    {
        var path = "/types/" + Ordinal(u.Index);
        if (_unionBases.Contains(u.Name) && _objects[u.Name].Index == u.Index)
        {
            CheckObject(_objects[u.Name]);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var caseTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicated = false;
        foreach (var c in u.Cases)
        {
            var casePath = $"{path}/cases/{Ordinal(c.Index)}";
            if (!ids.Add(c.Id))
            {
                duplicated = true;
                Report(
                    "duplicate-case-id",
                    casePath + "/id",
                    $"'{u.Name}' declares the case id '{c.Id}' twice"
                );
            }

            if (_caseOwner.TryGetValue(c.Type, out var owner) && owner != u.Name)
            {
                Report(
                    "case-of-two-unions",
                    casePath + "/type",
                    $"'{c.Type}' is a case of '{owner}' and of '{u.Name}': a type has one parent, so it derives from one union only (OT-CAT-040)"
                );
            }
            else
            {
                _caseOwner[c.Type] = u.Name;
            }

            if (!caseTypes.TryAdd(c.Type, c.Id))
            {
                Report(
                    "duplicate-case-type",
                    casePath + "/type",
                    $"'{u.Name}' has the case type '{c.Type}' for '{c.Id}' and '{caseTypes[c.Type]}'"
                );
            }

            if (c.Id != Lowered(c.Type))
            {
                Report(
                    "case-id-not-type-name",
                    casePath + "/id",
                    $"the case id '{c.Id}' of '{u.Name}' is not its case type '{c.Type}' with the first letter lowered: a C# generator derives the id from the type (OT-CAT-040)"
                );
            }

            CheckCaseType(u, c, casePath + "/type");
        }

        if (duplicated)
        {
            return;
        }

        var byRank = u
            .Cases.Select(c => c.Id)
            .OrderBy(id => id, Comparer<string>.Create(MemberOrder.CompareBytes))
            .ToList();
        foreach (var c in u.Cases.Where(c => c.Tag != byRank.IndexOf(c.Id)))
        {
            Report(
                "union-tag",
                $"{path}/cases/{Ordinal(c.Index)}/tag",
                $"'{u.Name}.{c.Id}' has the tag {c.Tag}, the rank of its id by UTF-8 bytes is {byRank.IndexOf(c.Id)} (OT-WIRE-530)"
            );
        }

        if (u.Cases.Zip(u.Cases.Skip(1)).Any(p => p.First.Tag > p.Second.Tag))
        {
            Report(
                "case-order",
                path + "/cases",
                $"the cases of '{u.Name}' are not listed ascending by tag"
            );
        }
    }

    private void CheckCaseType(UnionDecl u, CaseDecl c, string path)
    {
        if (_objects.TryGetValue(c.Type, out var obj) && !_unionBases.Contains(c.Type))
        {
            if (obj.Abstract || obj.Parameters.Count > 0)
            {
                Report(
                    "case-not-object",
                    path,
                    $"the case type '{c.Type}' of '{u.Name}.{c.Id}' must be a concrete, non-generic object type"
                );
            }
            else if (Chain(obj) is { } chain && chain.All(l => l.Name != u.Name))
            {
                Report(
                    "union-case-not-derived",
                    path,
                    $"the case type '{c.Type}' of '{u.Name}.{c.Id}' must have the union '{u.Name}' in its parent chain: a union is the abstract base of its cases (OT-CAT-040)"
                );
            }
        }
        else if (_enums.ContainsKey(c.Type) || _unions.ContainsKey(c.Type))
        {
            Report(
                "case-not-object",
                path,
                $"the case type '{c.Type}' of '{u.Name}.{c.Id}' is not an object type"
            );
        }
        else
        {
            Report(
                "unknown-type",
                path,
                $"the case type '{c.Type}' of '{u.Name}.{c.Id}' is not declared"
            );
        }
    }
}
