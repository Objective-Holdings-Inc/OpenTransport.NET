// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// OT-CAT-110 and OT-CAT-111. <c>clientDefault</c> is a constant on a member whose type is reachable from a
/// request and not from a read. The wire is unchanged: this check never makes a member optional.
/// </summary>
internal static class ClientDefaultRules
{
    private static readonly HashSet<string> IntegerKinds = new(StringComparer.Ordinal)
    {
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
    };

    private static readonly Dictionary<string, (BigInteger Min, BigInteger Max)> Ranges = new(
        StringComparer.Ordinal
    )
    {
        ["int8"] = (sbyte.MinValue, sbyte.MaxValue),
        ["int16"] = (short.MinValue, short.MaxValue),
        ["int32"] = (int.MinValue, int.MaxValue),
        ["int64"] = (long.MinValue, long.MaxValue),
        ["int128"] = (-(BigInteger.One << 127), (BigInteger.One << 127) - 1),
        ["uint8"] = (0, byte.MaxValue),
        ["uint16"] = (0, ushort.MaxValue),
        ["uint32"] = (0, uint.MaxValue),
        ["uint64"] = (0, ulong.MaxValue),
        ["uint128"] = (0, (BigInteger.One << 128) - 1),
    };

    /// <summary>Reports every <c>clientDefault</c> fault of a schema-valid catalog.</summary>
    public static void Check(
        CatalogModel model,
        JsonValue catalog,
        List<Finding> findings,
        TypeRules types
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(types);
        var marked = MarkedMembers(model);
        if (marked.Count == 0)
        {
            return;
        }

        var objects = new Dictionary<string, ObjectDecl>(StringComparer.Ordinal);
        var enums = new Dictionary<string, EnumDecl>(StringComparer.Ordinal);
        var unions = new Dictionary<string, UnionDecl>(StringComparer.Ordinal);
        foreach (var o in model.Objects)
        {
            objects.TryAdd(o.Name, o);
        }

        foreach (var e in model.Enums)
        {
            enums.TryAdd(e.Name, e);
        }

        foreach (var u in model.Unions)
        {
            unions.TryAdd(u.Name, u);
        }

        var unionNames = new HashSet<string>(unions.Keys, StringComparer.Ordinal);
        var caseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var union in unions.Values)
        {
            foreach (var one in union.Cases)
            {
                caseNames.Add(one.Type);
            }
        }

        foreach (var member in marked)
        {
            CheckValue(member, enums, unionNames, caseNames, findings);
        }

        var walk = new Walker(objects, enums, unions, types);
        walk.Run(catalog);
        if (walk.Limited)
        {
            // The walk reached a closed use that OT-CAT-022 refused or did not close: every clientDefault is treated as
            // reachable from a read (OT-CAT-111). The finding of the limit is that of OT-CAT-022, and the walk adds none.
            foreach (var name in objects.Keys)
            {
                walk.ReadNames.Add(name);
            }

            foreach (var name in unions.Keys)
            {
                walk.ReadNames.Add(name);
            }
        }

        foreach (var member in marked)
        {
            CheckReach(member, walk, findings);
        }
    }

    private static List<Marked> MarkedMembers(CatalogModel model)
    {
        var marked = new List<Marked>();
        foreach (var o in model.Objects)
        {
            foreach (var member in o.Members)
            {
                if (member.HasClientDefault)
                {
                    marked.Add(new Marked(o.Index, o.Name, o.Parameters, member));
                }
            }
        }

        foreach (var u in model.Unions)
        {
            foreach (var member in u.Members)
            {
                if (member.HasClientDefault)
                {
                    marked.Add(new Marked(u.Index, u.Name, [], member));
                }
            }
        }

        return marked;
    }

    private static void CheckValue(
        Marked marked,
        Dictionary<string, EnumDecl> enums,
        HashSet<string> unionNames,
        HashSet<string> caseNames,
        List<Finding> findings
    )
    {
        if (unionNames.Contains(marked.TypeName) || caseNames.Contains(marked.TypeName))
        {
            findings.Add(
                new Finding(
                    "client-default-ineligible",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' is a member of a union or of a union case, and a client default stops at the case constructor, so it is not eligible in v1 (OT-CAT-110)"
                )
            );
            return;
        }

        var slot = Classify(marked.Member.Type, marked.Parameters, enums);
        if (slot is IneligibleSlot)
        {
            findings.Add(
                new Finding(
                    "client-default-ineligible",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)"
                )
            );
            return;
        }

        var core = slot;
        var nullAllowed = false;
        if (slot is NullableSlot nullable)
        {
            nullAllowed = true;
            core = nullable.Inner;
        }

        var node = marked.Member.ClientDefault!;
        if (node.Kind is JsonValueKind.Array or JsonValueKind.Object)
        {
            findings.Add(
                new Finding(
                    "client-default-not-constant",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' clientDefault is a collection or an object, not a constant of the slot (OT-CAT-110)"
                )
            );
            return;
        }

        if (node.Kind == JsonValueKind.Null)
        {
            if (!nullAllowed)
            {
                findings.Add(
                    new Finding(
                        "client-default-missing",
                        PathOf(marked),
                        $"'{marked.TypeName}.{marked.Member.Name}' is marked with clientDefault and the value is null, and the member is not nullable, so there is no constant default (OT-CAT-110)"
                    )
                );
            }

            return;
        }

        switch (core)
        {
            case BoolSlot:
                if (node.Kind != JsonValueKind.Boolean)
                {
                    Kind(marked, node, "a boolean", findings);
                }

                return;
            case IntSlot integer:
                CheckInteger(marked, integer.Kind, node, findings);
                return;
            case StringSlot:
                if (node.Kind != JsonValueKind.String)
                {
                    Kind(marked, node, "a string", findings);
                }

                return;
            case EnumSlot enumerated:
                CheckEnum(marked, enumerated.Decl, node, findings);
                return;
            default:
                return;
        }
    }

    private static void CheckInteger(
        Marked marked,
        string kind,
        JsonValue node,
        List<Finding> findings
    )
    {
        if (node.Kind != JsonValueKind.Integer)
        {
            Kind(marked, node, Article(kind) + " " + kind, findings);
            return;
        }

        var value = node.Integer;
        var (min, max) = Ranges[kind];
        if (value < min || value > max)
        {
            findings.Add(
                new Finding(
                    "client-default-range",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' clientDefault {Text(value)} is outside the range of {kind} ({Text(min)} to {Text(max)}) (OT-CAT-110)"
                )
            );
        }
    }

    private static void CheckEnum(
        Marked marked,
        EnumDecl decl,
        JsonValue node,
        List<Finding> findings
    )
    {
        if (node.Kind != JsonValueKind.Integer)
        {
            Kind(marked, node, "an integer of " + decl.Name, findings);
            return;
        }

        var value = node.Integer;
        var (min, max) = Ranges[decl.Underlying];
        if (value < min || value > max)
        {
            findings.Add(
                new Finding(
                    "client-default-range",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' clientDefault {Text(value)} is outside the range of {decl.Underlying} ({Text(min)} to {Text(max)}) (OT-CAT-110)"
                )
            );
            return;
        }

        foreach (var member in decl.Members)
        {
            if (member.Value == value)
            {
                return;
            }
        }

        findings.Add(
            new Finding(
                "client-default-undeclared",
                PathOf(marked),
                $"'{marked.TypeName}.{marked.Member.Name}' clientDefault {Text(value)} is not a declared value of {decl.Name} (OT-CAT-110)"
            )
        );
    }

    private static void CheckReach(Marked marked, Walker walk, List<Finding> findings)
    {
        if (walk.ReadNames.Contains(marked.TypeName))
        {
            findings.Add(
                new Finding(
                    "client-default-on-read",
                    PathOf(marked),
                    $"'{marked.TypeName}.{marked.Member.Name}' has a clientDefault and '{marked.TypeName}' is reachable from a response, a push, a record, or a closed use, so a generated client would hide a missing member (OT-CAT-111)"
                )
            );
            return;
        }

        if (walk.RequestNames.Contains(marked.TypeName))
        {
            return;
        }

        findings.Add(
            new Finding(
                "client-default-not-request",
                PathOf(marked),
                $"'{marked.TypeName}.{marked.Member.Name}' has a clientDefault and '{marked.TypeName}' is not reachable from a request or a parameter (OT-CAT-111)"
            )
        );
    }

    private static Slot Classify(
        string typeText,
        IReadOnlyList<string> parameters,
        Dictionary<string, EnumDecl> enums
    )
    {
        var expression = TypeExpressions.TryParse(typeText, out _);
        if (expression is null)
        {
            return IneligibleSlot.Instance;
        }

        return Classify(expression, parameters, enums);
    }

    private static Slot Classify(
        TypeExpr expression,
        IReadOnlyList<string> parameters,
        Dictionary<string, EnumDecl> enums
    )
    {
        switch (expression)
        {
            case NullableExpr nullable:
                if (nullable.Inner is NullableExpr)
                {
                    return IneligibleSlot.Instance;
                }

                var inner = Classify(nullable.Inner, parameters, enums);
                return inner is IneligibleSlot ? inner : new NullableSlot(inner);
            case KindExpr kind when kind.Kind == "boolean":
                return BoolSlot.Instance;
            case KindExpr kind when IntegerKinds.Contains(kind.Kind):
                return new IntSlot(kind.Kind);
            case KindExpr kind when kind.Kind == "string":
                return StringSlot.Instance;
            case NamedExpr named when named.Args.Count == 0 && Contains(parameters, named.Name):
                return IneligibleSlot.Instance;
            case NamedExpr named
                when named.Args.Count == 0 && enums.TryGetValue(named.Name, out var decl):
                return decl.Flags ? IneligibleSlot.Instance : new EnumSlot(decl);
            default:
                return IneligibleSlot.Instance;
        }
    }

    private static bool Contains(IReadOnlyList<string> parameters, string name)
    {
        foreach (var parameter in parameters)
        {
            if (parameter == name)
            {
                return true;
            }
        }

        return false;
    }

    private static void Kind(
        Marked marked,
        JsonValue node,
        string expected,
        List<Finding> findings
    ) =>
        findings.Add(
            new Finding(
                "client-default-kind",
                PathOf(marked),
                $"'{marked.TypeName}.{marked.Member.Name}' clientDefault is a {Shape(node)}, not {expected} (OT-CAT-110)"
            )
        );

    private static string Shape(JsonValue node) =>
        node.Kind switch
        {
            JsonValueKind.Boolean => "boolean",
            JsonValueKind.Integer or JsonValueKind.Number => "number",
            JsonValueKind.String => "string",
            _ => "value",
        };

    private static string Text(BigInteger value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Article(string word) => "aeiouAEIOU".Contains(word[0]) ? "an" : "a";

    private static string PathOf(Marked marked) =>
        "/types/"
        + marked.TypeIndex.ToString(CultureInfo.InvariantCulture)
        + "/members/"
        + marked.Member.Index.ToString(CultureInfo.InvariantCulture)
        + "/clientDefault";

    private readonly record struct Marked(
        int TypeIndex,
        string TypeName,
        IReadOnlyList<string> Parameters,
        MemberDecl Member
    );

    private abstract record Slot;

    private sealed record IneligibleSlot : Slot
    {
        public static readonly IneligibleSlot Instance = new();
    }

    private sealed record BoolSlot : Slot
    {
        public static readonly BoolSlot Instance = new();
    }

    private sealed record IntSlot(string Kind) : Slot;

    private sealed record StringSlot : Slot
    {
        public static readonly StringSlot Instance = new();
    }

    private sealed record EnumSlot(EnumDecl Decl) : Slot;

    private sealed record NullableSlot(Slot Inner) : Slot;

    private sealed class Walker
    {
        private readonly Dictionary<string, ObjectDecl> _objects;
        private readonly Dictionary<string, EnumDecl> _enums;
        private readonly Dictionary<string, UnionDecl> _unions;
        private readonly TypeRules _types;
        private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
        private readonly Stack<(TypeExpr Expression, bool AsValue, bool Request)> _pending = new();

        public Walker(
            Dictionary<string, ObjectDecl> objects,
            Dictionary<string, EnumDecl> enums,
            Dictionary<string, UnionDecl> unions,
            TypeRules types
        )
        {
            _objects = objects;
            _enums = enums;
            _unions = unions;
            _types = types;
        }

        public HashSet<string> RequestNames { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ReadNames { get; } = new(StringComparer.Ordinal);

        /// <summary>True when the walk reached a closed use that OT-CAT-022 refused or did not close, and stopped.</summary>
        public bool Limited { get; private set; }

        public void Run(JsonValue catalog)
        {
            foreach (var service in catalog.Get("services")!.Items)
            {
                var serviceObject = service;
                foreach (var operation in serviceObject.Get("operations")!.Items)
                {
                    Consider(operation);
                }

                foreach (var hub in serviceObject.Get("hubs")!.Items)
                {
                    var hubObject = hub;
                    if (hubObject.Get("record") is { } record)
                    {
                        Root(record.Get("patch")?.Text, request: true);
                        Root(record.Get("type")?.Text, request: false);
                    }

                    foreach (var operation in hubObject.Get("operations")!.Items)
                    {
                        Consider(operation);
                    }
                }
            }

            if (catalog.Get("closedUses") is { } uses)
            {
                foreach (var use in uses.Items)
                {
                    Root(use.Text, request: false);
                }
            }
        }

        private void Consider(JsonValue operation)
        {
            var push = operation.Get("shape")!.Text == "push";
            Root(operation.Get("response")!.Text, request: false);
            Root(operation.Get("request")?.Text, request: !push);
            foreach (var parameter in operation.Get("parameters")!.Items)
            {
                Root(parameter.Get("type")!.Text, request: !push);
            }
        }

        private void Root(string? text, bool request)
        {
            if (text is null || Limited)
            {
                return;
            }

            var expression = TypeExpressions.TryParse(text, out _);
            if (expression is not null)
            {
                _pending.Push((expression, true, request));
                Drain();
            }
        }

        // The walk has no count of steps and no depth: every declared type and every closed use is expanded once per set, so its
        // work is bounded by the types, their members and the closed uses OT-CAT-022 counted, and the depth to which types name
        // types costs no stack (an explicit one).
        private void Drain()
        {
            while (_pending.Count > 0 && !Limited)
            {
                var (expression, asValue, request) = _pending.Pop();
                switch (expression)
                {
                    case ListExpr list:
                        _pending.Push((list.Item, true, request));
                        break;
                    case MapExpr map:
                        _pending.Push((map.Value, true, request));
                        break;
                    case NullableExpr nullable:
                        _pending.Push((nullable.Inner, true, request));
                        break;
                    case NamedExpr named:
                        WalkNamed(named, asValue, request);
                        break;
                    default:
                        break;
                }
            }

            _pending.Clear();
        }

        private void WalkNamed(NamedExpr named, bool asValue, bool request)
        {
            if (_enums.ContainsKey(named.Name))
            {
                return;
            }

            if (_unions.TryGetValue(named.Name, out var union))
            {
                if (named.Args.Count == 0)
                {
                    WalkUnion(union, asValue, request);
                }

                return;
            }

            if (_objects.TryGetValue(named.Name, out var obj))
            {
                WalkObject(obj, named, request);
            }
        }

        private void WalkObject(ObjectDecl obj, NamedExpr named, bool request)
        {
            if (!_expanded.Add(Side(request) + "obj:" + KeyOf(named)))
            {
                return;
            }

            Names(request).Add(obj.Name);
            var subst = Bind(obj.Parameters, named.Args);
            if (subst is null)
            {
                return;
            }

            // a use that names a type that is not declared is no closed use, as an unknown name: another rule reports it
            if (obj.Parameters.Count > 0 && _types.HasFreeName(named))
            {
                return;
            }

            if (obj.Parameters.Count > 0 && !_types.WasClosed(named))
            {
                Limited = true;
                return;
            }

            foreach (var member in obj.Members)
            {
                var parsed = TypeExpressions.TryParse(member.Type, out _);
                if (parsed is not null)
                {
                    _pending.Push((Apply(parsed, subst), true, request));
                }
            }

            if (obj.Parent is null)
            {
                return;
            }

            var parent = TypeExpressions.TryParse(obj.Parent, out _);
            if (parent is not null)
            {
                _pending.Push((Apply(parent, subst), false, request));
            }
        }

        private void WalkUnion(UnionDecl union, bool asValue, bool request)
        {
            var side = Side(request);
            if (asValue)
            {
                if (!_expanded.Add(side + "uval:" + union.Name))
                {
                    return;
                }

                Names(request).Add(union.Name);
                WalkUnionMembers(union, request);
                foreach (var c in union.Cases)
                {
                    _pending.Push((new NamedExpr(c.Type, []), true, request));
                }

                return;
            }

            if (!_expanded.Add(side + "upar:" + union.Name))
            {
                return;
            }

            Names(request).Add(union.Name);
            WalkUnionMembers(union, request);
        }

        private void WalkUnionMembers(UnionDecl union, bool request)
        {
            if (!_expanded.Add(Side(request) + "umem:" + union.Name))
            {
                return;
            }

            foreach (var member in union.Members)
            {
                var parsed = TypeExpressions.TryParse(member.Type, out _);
                if (parsed is not null)
                {
                    _pending.Push((parsed, true, request));
                }
            }
        }

        // A closed use is expanded once per set, by structure: its key is its index in this dictionary of structures, never
        // its text (which can be millions of characters long).
        private readonly Dictionary<TypeExpr, int> _keys = new(StructuralComparer.Instance);

        private string KeyOf(NamedExpr named)
        {
            if (named.Args.Count == 0)
            {
                return named.Name;
            }

            if (!_keys.TryGetValue(named, out var key))
            {
                _keys[named] = key = _keys.Count;
            }

            return named.Name + "#" + key.ToString(CultureInfo.InvariantCulture);
        }

        private HashSet<string> Names(bool request) => request ? RequestNames : ReadNames;

        private static string Side(bool request) => request ? "req:" : "read:";

        private static Dictionary<string, TypeExpr>? Bind(
            IReadOnlyList<string> parameters,
            IReadOnlyList<TypeExpr> args
        )
        {
            if (parameters.Count != args.Count)
            {
                return null;
            }

            var subst = new Dictionary<string, TypeExpr>(StringComparer.Ordinal);
            for (var i = 0; i < parameters.Count; i++)
            {
                subst[parameters[i]] = args[i];
            }

            return subst;
        }

        private static TypeExpr Apply(TypeExpr expression, Dictionary<string, TypeExpr> subst) =>
            expression switch
            {
                NamedExpr named
                    when named.Args.Count == 0
                        && subst.TryGetValue(named.Name, out var replacement) => replacement,
                NamedExpr named => new NamedExpr(named.Name, [.. Map(named.Args, subst)]),
                ListExpr list => new ListExpr(Apply(list.Item, subst)),
                MapExpr map => new MapExpr(map.UuidKeys, Apply(map.Value, subst)),
                NullableExpr nullable => new NullableExpr(Apply(nullable.Inner, subst)),
                _ => expression,
            };

        private static List<TypeExpr> Map(
            IReadOnlyList<TypeExpr> args,
            Dictionary<string, TypeExpr> subst
        )
        {
            var mapped = new List<TypeExpr>(args.Count);
            foreach (var arg in args)
            {
                mapped.Add(Apply(arg, subst));
            }

            return mapped;
        }
    }
}
