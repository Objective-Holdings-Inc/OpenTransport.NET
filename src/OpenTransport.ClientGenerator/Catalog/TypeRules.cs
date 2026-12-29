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
    private readonly HashSet<string> _declaredSimple = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unionBases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _caseOwner = new(StringComparer.Ordinal);

    /// <summary>Creates the rules over a model; faults are added to <paramref name="findings"/>.</summary>
    public TypeRules(CatalogModel model, List<Finding> findings)
    {
        _model = model;
        _findings = findings;
    }

    /// <summary>Whether the catalog is of format 1.1 (OT-CAT-097).</summary>
    public bool Namespaced => _model.Namespaced;

    /// <summary>The object entry named <paramref name="name"/>, or null.</summary>
    public ObjectDecl? FindObject(string name) => _objects.GetValueOrDefault(name);

    /// <summary>The names of the declared types, without their namespaces.</summary>
    public IReadOnlySet<string> DeclaredSimpleNames => _declaredSimple;

    /// <summary>The case types of the union <paramref name="union"/>; empty when it names no union.</summary>
    public IEnumerable<string> CaseTypes(string union) =>
        _unions.TryGetValue(union, out var u) ? u.Cases.Select(c => c.Type) : [];

    /// <summary>True when <paramref name="name"/> names an enum entry.</summary>
    public bool IsEnum(string name) => _enums.ContainsKey(name);

    /// <summary>The root of the parent chain of <paramref name="o"/>, or null when the chain has a cycle or a parent that does not resolve.</summary>
    public ObjectDecl? RootOf(ObjectDecl o) =>
        ChainInfoOf(o) is { Depth: >= 0 } info && info.Root.Parent is null ? info.Root : null;

    /// <summary>Runs every type rule.</summary>
    public void Run()
    {
        Declare();
        CheckRegularGenerics();
        BuildChainDetails();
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

            var simple = TypeNames.Simple(name);
            var scoped = TypeNames.Namespace(name) + " " + simple.ToLowerInvariant();
            if (!folded.TryAdd(scoped, name))
            {
                Report(
                    "name-case-collision",
                    path + "/name",
                    $"the type name '{name}' differs from '{folded[scoped]}' only in case: both would be one file or one identifier in generated code (OT-CAT-010)"
                );
            }

            if (ReservedNames.DartBuiltInTypeNames.Contains(simple))
            {
                Report(
                    "reserved-word",
                    path + "/name",
                    $"'{name}' is a built-in identifier of Dart and cannot be declared as a type (OT-CAT-093)"
                );
            }

            if (
                ReservedNames.CoreTypeNames.Contains(simple)
                || simple == ReservedNames.CLOSED_USE_ROOTS
                || ReservedNames.DeviceNames.Contains(simple.ToUpperInvariant())
            )
            {
                Report(
                    "reserved-type-name",
                    path + "/name",
                    $"'{name}' shadows a core type of C# or Dart in generated code, or is a Windows device name that a file <Name>.g.cs would open (OT-CAT-091)"
                );
            }

            _declared.Add(name);
            _declaredSimple.Add(simple);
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

        if (_model.Namespaced)
        {
            CheckNamespaces();
        }
    }

    /// <summary>
    /// The namespaces and namespace prefixes of types, found without regard to case (OT-CAT-097). Flat dictionaries keyed
    /// by parent id and segment keep memory linear in the text of the namespaces, matching the reference check's
    /// <c>NamespaceTrie</c>.
    /// </summary>
    private sealed class NamespaceTrie
    {
        private const int ROOT = 0;

        private readonly Dictionary<(int Parent, string Segment), int> _folded = new(
            new FoldedSegment()
        );

        private readonly Dictionary<(int Parent, string Segment), int> _exact = [];
        private readonly List<(int Spelling, string Source, int Length)> _nodes = [];
        private readonly HashSet<int> _clashing = [];

        public (string Prefix, string First)? Add(string space)
        {
            (string Prefix, string First)? clash = null;
            var folded = ROOT;
            var exact = ROOT;
            var start = 0;
            while (true)
            {
                var dot = space.IndexOf('.', start);
                var end = dot < 0 ? space.Length : dot;
                var segment = space[start..end];
                if (!_exact.TryGetValue((exact, segment), out var spelling))
                {
                    spelling = _exact.Count + 1;
                    _exact.Add((exact, segment), spelling);
                }

                if (_folded.TryGetValue((folded, segment), out var node))
                {
                    var (firstSpelling, firstSource, firstLength) = _nodes[node - 1];
                    if (firstSpelling != spelling && _clashing.Add(spelling))
                    {
                        clash ??= (space[..end], firstSource[..firstLength]);
                    }
                }
                else
                {
                    _nodes.Add((spelling, space, end));
                    node = _nodes.Count;
                    _folded.Add((folded, segment), node);
                }

                if (dot < 0)
                {
                    return clash;
                }

                folded = node;
                exact = spelling;
                start = dot + 1;
            }
        }

        public bool Contains(string name)
        {
            var node = ROOT;
            var start = 0;
            while (true)
            {
                var dot = name.IndexOf('.', start);
                var end = dot < 0 ? name.Length : dot;
                if (!_folded.TryGetValue((node, name[start..end]), out node))
                {
                    return false;
                }

                if (dot < 0)
                {
                    return true;
                }

                start = dot + 1;
            }
        }

        private sealed class FoldedSegment : IEqualityComparer<(int Parent, string Segment)>
        {
            public bool Equals((int Parent, string Segment) x, (int Parent, string Segment) y) =>
                x.Parent == y.Parent
                && string.Equals(x.Segment, y.Segment, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((int Parent, string Segment) obj) =>
                HashCode.Combine(
                    obj.Parent,
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Segment)
                );
        }
    }

    /// <summary>
    /// OT-CAT-097, over the entries in document order: two namespaces or prefixes of namespaces that differ only in case
    /// (each spelling once, an entry once, at its shortest clashing prefix), and a type that is also a namespace.
    /// </summary>
    private void CheckNamespaces()
    {
        var entries = _model
            .Objects.Select(o => (o.Index, o.Name))
            .Concat(_model.Enums.Select(e => (e.Index, e.Name)))
            .Concat(_model.Unions.Select(u => (u.Index, u.Name)))
            .OrderBy(e => e.Index)
            .ToList();
        var trie = new NamespaceTrie();
        foreach (var (index, name) in entries)
        {
            if (trie.Add(TypeNames.Namespace(name)) is { } clash)
            {
                Report(
                    "name-case-collision",
                    "/types/" + Ordinal(index) + "/namespace",
                    $"the namespace '{clash.Prefix}' differs from '{clash.First}' only in case (OT-CAT-097)"
                );
            }
        }

        foreach (var (index, name) in entries)
        {
            if (trie.Contains(name))
            {
                Report(
                    "generated-name-collision",
                    "/types/" + Ordinal(index) + "/name",
                    $"'{name}' is a type and also a namespace of the catalog, ignoring case (OT-CAT-097)"
                );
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
        foreach (var parameter in o.Parameters.Where(_declaredSimple.Contains))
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
        var depth = ChainInfoOf(o).Depth;
        if (depth < 0)
        {
            Report(
                "parent-cycle",
                path + "/parent",
                $"the parent chain of '{o.Name}' loops: {string.Join(" > ", WalkNames(o))}"
            );
            return;
        }

        // OT-CAT-021: a type has at most 64 ancestors. The first type over the limit of its chain is the one reported, at its
        // parent, so a chain is reported once, however deep it goes.
        if (depth == MAX_PARENT_CHAIN + 1)
        {
            Report(
                "parent-chain-too-deep",
                path + "/parent",
                $"'{o.Name}' has {MAX_PARENT_CHAIN + 1} ancestors and the most is {MAX_PARENT_CHAIN}: a generator writes the members of the whole chain into each leaf type, and a value nests at most {MAX_PARENT_CHAIN} levels (OT-CAT-021, OT-CAT-053)"
            );
        }

        CheckChain(o, path);
        if (depth > MAX_PARENT_CHAIN + 1)
        {
            // refused with the type that first passed the limit; the levels of a chain that deep are not walked again for each
            // type, so only the root of the chain is asked for the union it may be
            if (
                !o.Abstract
                && ChainInfoOf(o).Root is { } root
                && !ReferenceEquals(root, o)
                && _unionBases.Contains(root.Name)
                && !CaseTypesOf(root.Name).Contains(o.Name)
            )
            {
                ReportUnionSubtype(o, root, path);
            }

            return;
        }

        var chain = Chain(o)!;
        if (!o.Abstract)
        {
            foreach (var level in chain.Where(l => l != o && _unionBases.Contains(l.Name)))
            {
                if (!CaseTypesOf(level.Name).Contains(o.Name))
                {
                    ReportUnionSubtype(o, level, path);
                }
            }
        }
    }

    private void ReportUnionSubtype(ObjectDecl o, ObjectDecl union, string path) =>
        Report(
            "union-subtype-not-case",
            path + "/parent",
            $"'{o.Name}' derives from the union '{union.Name}' and is not one of its cases: a slot of the union that holds it has no tag to write (OT-CAT-040)"
        );

    private readonly Dictionary<string, HashSet<string>> _caseTypeSets = new(
        StringComparer.Ordinal
    );

    /// <summary>The case types of the union <paramref name="union"/>, as a set built once.</summary>
    private HashSet<string> CaseTypesOf(string union)
    {
        if (!_caseTypeSets.TryGetValue(union, out var set))
        {
            _caseTypeSets[union] = set = [.. _unions[union].Cases.Select(c => c.Type)];
        }

        return set;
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

    /// <summary>The most names a message about a loop of parents lists.</summary>
    private const int MAX_LOOP_NAMES = 16;

    /// <summary>The names of the chain from a type upward, stopping when a name repeats, and never more than 16 of them.</summary>
    private List<string> WalkNames(ObjectDecl o)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = o; current is not null; current = ParentOf(current))
        {
            names.Add(current.Name);
            if (!seen.Add(current.Name))
            {
                break;
            }

            if (names.Count == MAX_LOOP_NAMES)
            {
                names.Add("...");
                break;
            }
        }

        return names;
    }

    private readonly Dictionary<ObjectDecl, ObjectDecl?> _parents = new(
        ReferenceEqualityComparer.Instance
    );

    /// <summary>The object type that <paramref name="o"/> names as its parent, or null; parsed once.</summary>
    private ObjectDecl? ParentOf(ObjectDecl o)
    {
        if (o.Parent is null)
        {
            return null;
        }

        if (!_parents.TryGetValue(o, out var parent))
        {
            parent = TypeExpressions.TryParse(o.Parent, out _) is NamedExpr named
                ? _objects.GetValueOrDefault(named.Name)
                : null;
            _parents[o] = parent;
        }

        return parent;
    }

    /// <summary>The most ancestors a type has (OT-CAT-021): the depth limit of OT-CAT-053 and of a value.</summary>
    private const int MAX_PARENT_CHAIN = 64;

    private readonly Dictionary<ObjectDecl, (int Depth, ObjectDecl Root)> _chains = new(
        ReferenceEqualityComparer.Instance
    );

    /// <summary>
    /// The number of ancestors of <paramref name="o"/> (0 for a root, -1 for a chain that has a cycle, or leads into one) and
    /// the first class of its chain. Judged once per type, with the answers of the types above it, so that all the chains of
    /// a catalog cost the sum of their lengths once and no stack.
    /// </summary>
    private (int Depth, ObjectDecl Root) ChainInfoOf(ObjectDecl o)
    {
        if (_chains.TryGetValue(o, out var known))
        {
            return known;
        }

        if (_objects.TryGetValue(o.Name, out var declared) && !ReferenceEquals(declared, o))
        {
            return ChainInfoOfDuplicate(o);
        }

        var path = new List<ObjectDecl>();
        var onPath = new HashSet<string>(StringComparer.Ordinal);
        var cyclic = false;
        var depth = -1;
        ObjectDecl? root = null;
        for (var current = o; ; current = ParentOf(current))
        {
            if (current is null)
            {
                root = path[^1];
                break;
            }

            if (_chains.TryGetValue(current, out var above))
            {
                cyclic = above.Depth < 0;
                depth = above.Depth;
                root = above.Root;
                break;
            }

            if (!onPath.Add(current.Name))
            {
                cyclic = true;
                break;
            }

            path.Add(current);
        }

        for (var i = path.Count - 1; i >= 0; i--)
        {
            depth = cyclic ? -1 : depth + 1;
            _chains[path[i]] = (depth, cyclic ? path[0] : root!);
        }

        return _chains[o];
    }

    /// <summary>
    /// The chain of a type that repeats the name of another declaration (refused as <c>duplicate-type-name</c>): a walk of its
    /// own, by name, that is not remembered, as its parent may name its own name, which is a cycle. It stops after 66 steps,
    /// which is over the limit of the chain whatever comes next.
    /// </summary>
    private (int Depth, ObjectDecl Root) ChainInfoOfDuplicate(ObjectDecl o)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { o.Name };
        var depth = 0;
        var root = o;
        for (var current = ParentOf(o); current is not null; current = ParentOf(current))
        {
            if (!names.Add(current.Name))
            {
                return (-1, o);
            }

            depth++;
            root = current;
            if (depth > MAX_PARENT_CHAIN + 1)
            {
                break;
            }
        }

        return (depth, root);
    }

    /// <summary>The chain from the root down to <paramref name="o"/>, or null when it has a cycle or is over the limit of 65 ancestors.</summary>
    private List<ObjectDecl>? Chain(ObjectDecl o)
    {
        if (ChainInfoOf(o).Depth is var depth && (depth < 0 || depth > MAX_PARENT_CHAIN + 1))
        {
            return null;
        }

        var chain = new List<ObjectDecl>(depth + 1);
        for (var current = o; current is not null; current = ParentOf(current))
        {
            chain.Add(current);
        }

        chain.Reverse();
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

            if (!_model.Namespaced && ReservedNames.DartReservedWords.Contains(m.Name))
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{o.Name}.{m.Name}' is a reserved word of Dart, which has no escape (C# writes @{m.Name}) (OT-CAT-093)"
                );
            }
            else if (!_model.Namespaced && ReservedNames.DartCoreTypeIdentifiers.Contains(m.Name))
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
            else if (m.Name == Lowered(TypeNames.Simple(o.Name)))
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

    /// <summary>What the levels above a type declare, for the members of the type (OT-WIRE-523).</summary>
    private sealed record ChainDetails(
        int AncestorMembers,
        int LevelMembers,
        bool FaultAtOrAbove,
        bool RootHasParent,
        List<(MemberDecl Member, string Level)> Hidden
    );

    private readonly Dictionary<ObjectDecl, ChainDetails> _details = new(
        ReferenceEqualityComparer.Instance
    );

    /// <summary>
    /// Walks the forest of the parent links once, from each root down with an explicit stack, so that the members of all the
    /// levels above a type are never gathered again for each type: for each type, the members of the levels above it, the
    /// members of its own that hide one of them, and whether a level declares a wire name or an order twice. A type that
    /// no walk from a root reaches is in a loop of parents, or below one, and is refused as such.
    /// </summary>
    private void BuildChainDetails()
    {
        var universe = new List<ObjectDecl>(_model.Objects);
        universe.AddRange(_unionBases.Select(name => _objects[name]));
        var seen = new HashSet<ObjectDecl>(ReferenceEqualityComparer.Instance);
        var children = new Dictionary<ObjectDecl, List<ObjectDecl>>(
            ReferenceEqualityComparer.Instance
        );
        var roots = new List<ObjectDecl>();
        foreach (var o in universe.Where(seen.Add))
        {
            if (ParentOf(o) is { } parent)
            {
                if (!children.TryGetValue(parent, out var list))
                {
                    children[parent] = list = [];
                }

                list.Add(o);
            }
            else
            {
                roots.Add(o);
            }
        }

        var declarers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var stack = new Stack<(ObjectDecl Node, ChainDetails? Above, bool Leaving)>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push((roots[i], null, false));
        }

        while (stack.Count > 0)
        {
            var (node, above, leaving) = stack.Pop();
            if (leaving)
            {
                foreach (var m in node.Members)
                {
                    var levels = declarers[m.Name];
                    levels.RemoveAt(levels.Count - 1);
                }

                continue;
            }

            var hidden = new List<(MemberDecl, string)>();
            foreach (var m in node.Members)
            {
                if (declarers.TryGetValue(m.Name, out var levels) && levels.Count > 0)
                {
                    hidden.Add((m, levels[0]));
                }
            }

            var details = new ChainDetails(
                above is null ? 0 : above.AncestorMembers + above.LevelMembers,
                node.Members.Count,
                (above?.FaultAtOrAbove ?? false) || HasLocalFault(node),
                above?.RootHasParent ?? node.Parent is not null,
                hidden
            );
            _details[node] = details;
            foreach (var m in node.Members)
            {
                if (!declarers.TryGetValue(m.Name, out var levels))
                {
                    declarers[m.Name] = levels = [];
                }

                levels.Add(node.Name);
            }

            stack.Push((node, details, true));
            if (children.TryGetValue(node, out var below))
            {
                for (var i = below.Count - 1; i >= 0; i--)
                {
                    stack.Push((below[i], details, false));
                }
            }
        }
    }

    private void CheckChain(ObjectDecl o, string path)
    {
        if (!_details.TryGetValue(o, out var details))
        {
            return;
        }

        foreach (var (m, level) in details.Hidden)
        {
            Report(
                "duplicate-member-name",
                $"{path}/members/{Ordinal(m.Index)}/name",
                $"'{o.Name}.{m.Name}' hides the member of '{level}': a wire name occurs once in a chain (OT-WIRE-523)"
            );
        }

        if (details.Hidden.Count > 0 || details.RootHasParent || details.FaultAtOrAbove)
        {
            // a fault is already reported, or the chain ends at a parent that does not resolve
            return;
        }

        // the key puts the level first, so the rank of a member is the members of the levels above plus its rank in its own level
        var ranked = MemberOrder.Rank([
            (IReadOnlyList<(string, int?)>)[.. o.Members.Select(m => (m.Name, m.Order))],
        ]);
        var rankOf = new int[o.Members.Count];
        for (var k = 0; k < ranked.Count; k++)
        {
            rankOf[ranked[k].Index] = details.AncestorMembers + k;
        }

        for (var i = 0; i < o.Members.Count; i++)
        {
            var m = o.Members[i];
            if (m.Position != rankOf[i])
            {
                Report(
                    "invalid-position",
                    $"{path}/members/{Ordinal(m.Index)}/position",
                    $"'{o.Name}.{m.Name}' has the position {m.Position}, its rank under OT-WIRE-523 is {rankOf[i]}"
                );
            }
        }
    }

    private static bool HasLocalFault(ObjectDecl level)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var orders = new HashSet<int>();
        foreach (var m in level.Members)
        {
            if (!names.Add(m.Name) || (m.Order is { } order && !orders.Add(order)))
            {
                return true;
            }
        }

        return false;
    }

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
            else if (
                !_model.Namespaced && ReservedNames.DartReservedWords.Contains(Lowered(m.Name))
            )
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' is, with its first letter lowered, a reserved word of Dart (OT-CAT-093)"
                );
            }
            else if (
                !_model.Namespaced
                && ReservedNames.DartCoreTypeIdentifiers.Contains(Lowered(m.Name))
            )
            {
                Report(
                    "reserved-word",
                    memberPath + "/name",
                    $"'{e.Name}.{m.Name}' is, with its first letter lowered, the name of a core type of Dart, which a constant of that name hides inside the enum (OT-CAT-093)"
                );
            }
            else if (
                !_model.Namespaced
                && ReservedNames.ReservedEnumMemberNames.Contains(Lowered(m.Name))
            )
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

            if (c.Id != Lowered(TypeNames.Simple(c.Type)))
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
        var rankOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var rank = 0; rank < byRank.Count; rank++)
        {
            rankOf[byRank[rank]] = rank;
        }

        foreach (var c in u.Cases.Where(c => c.Tag != rankOf[c.Id]))
        {
            Report(
                "union-tag",
                $"{path}/cases/{Ordinal(c.Index)}/tag",
                $"'{u.Name}.{c.Id}' has the tag {c.Tag}, the rank of its id by UTF-8 bytes is {rankOf[c.Id]} (OT-WIRE-530)"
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
