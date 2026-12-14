// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>Type expressions, closed generics and the finite-value check (OT-CAT-022, 023, 050, 051).</summary>
internal sealed partial class TypeRules
{
    /// <summary>The most distinct closed uses one use site may lead to, and the most nodes one closed expression may have.</summary>
    private const int MAX_INSTANTIATIONS = 512;
    private const int MAX_NODES = 1024;

    /// <summary>The most levels a type expression may nest: the depth limit of a value, OT-WIRE-600 (OT-CAT-053).</summary>
    public const int MAX_NESTING = 64;

    /// <summary>The most closed uses the finite-value pass visits in one catalog, all roots together (OT-CAT-022).</summary>
    private const int MAX_WORK = 100_000;

    private readonly HashSet<string> _nonRegular = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closureRefused = new(StringComparer.Ordinal);
    private bool _limitReported;
    private bool _workReported;
    private int _workUnits;

    /// <summary>
    /// Checks one type expression (OT-CAT-050, 051): its grammar, its names and arities, the abstract types it names,
    /// nullability, and the closure of every generic it uses. Returns the parsed expression, or null.
    /// </summary>
    internal TypeExpr? CheckExpression(
        string text,
        string path,
        IReadOnlySet<string> parameters,
        bool allowAbstract = false
    )
    {
        var expression = TypeExpressions.TryParse(text, out var fault);
        if (expression is null)
        {
            Report(fault!.Code, path, fault.Message);
            return null;
        }

        var depth = TypeExpressions.Depth(expression);
        if (depth > MAX_NESTING)
        {
            Report(
                "type-nesting-too-deep",
                path,
                $"the type expression nests {depth} levels and the most is {MAX_NESTING}, the depth limit of a value (OT-CAT-053, OT-WIRE-600)"
            );
        }

        Resolve(expression, path, parameters, allowAbstract);
        return expression;
    }

    private void CheckRegularGenerics()
    {
        var templates = _model
            .Objects.Where(o => o.Parameters.Count > 0)
            .ToDictionary(o => o.Name, StringComparer.Ordinal);
        var uses = templates.Values.ToDictionary(
            t => t.Name,
            t =>
                TemplateExpressions(t)
                    .SelectMany(e =>
                        NamedUses(e.Expression)
                            .Where(u => templates.ContainsKey(u.Name) && u.Args.Count > 0)
                            .Select(u => (e.Path, Use: u))
                    )
                    .ToList(),
            StringComparer.Ordinal
        );

        bool Reaches(string from, string to)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>([from]);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current == to)
                {
                    return true;
                }

                if (seen.Add(current))
                {
                    foreach (var next in uses[current].Select(u => u.Use.Name))
                    {
                        stack.Push(next);
                    }
                }
            }

            return false;
        }

        foreach (var template in templates.Values)
        {
            foreach (var (path, use) in uses[template.Name])
            {
                var own = string.Join(",", template.Parameters);
                if (
                    Reaches(use.Name, template.Name)
                    && string.Join(",", use.Args.Select(a => a.Text)) != own
                )
                {
                    _nonRegular.Add(template.Name);
                    Report(
                        "non-regular-generic",
                        $"/types/{Ordinal(template.Index)}{path}",
                        $"'{template.Name}' names '{use.Text}' on a path back to itself with arguments other than its own parameters <{own}>: closing it would never end (OT-CAT-022)"
                    );
                }
            }
        }
    }

    /// <summary>The parsed member types and parent of an object with their JSON paths relative to the entry.</summary>
    private static IEnumerable<(string Path, TypeExpr Expression)> TemplateExpressions(ObjectDecl o)
    {
        foreach (var m in o.Members)
        {
            if (TypeExpressions.TryParse(m.Type, out _) is { } expression)
            {
                yield return ($"/members/{Ordinal(m.Index)}/type", expression);
            }
        }

        if (o.Parent is not null && TypeExpressions.TryParse(o.Parent, out _) is { } parent)
        {
            yield return ("/parent", parent);
        }
    }

    private void Resolve(
        TypeExpr expression,
        string path,
        IReadOnlySet<string> parameters,
        bool allowAbstract
    )
    {
        switch (expression)
        {
            case ListExpr list:
                Resolve(list.Item, path, parameters, allowAbstract: false);
                break;
            case MapExpr map:
                Resolve(map.Value, path, parameters, allowAbstract: false);
                break;
            case NullableExpr nullable:
                CheckNullable(nullable, path, parameters);
                Resolve(nullable.Inner, path, parameters, allowAbstract: false);
                break;
            case NamedExpr named:
                ResolveNamed(named, path, parameters, allowAbstract);
                break;
            default:
                break;
        }
    }

    private void CheckNullable(NullableExpr nullable, string path, IReadOnlySet<string> parameters)
    {
        if (nullable.Inner is NamedExpr { Args.Count: 0 } bare && parameters.Contains(bare.Name))
        {
            Report(
                "nullable-type-parameter",
                path,
                $"'{nullable.Text}' makes a type parameter nullable: in C# `T?` on an unconstrained type parameter is not a Nullable<T> and cannot hold null for a value type, so the argument itself must say it is nullable (OT-CAT-055)"
            );
        }

        if (nullable.Inner is NullableExpr)
        {
            Report(
                "nested-nullable",
                path,
                $"'{nullable.Text}' nests nullable: a nullable of a nullable does not exist (OT-WIRE-550)"
            );
        }
        else if (nullable.Inner is KindExpr { Kind: "json" })
        {
            Report(
                "redundant-nullable",
                path,
                $"'{nullable.Text}': a json slot holds null itself, so nullable<json> is a second form"
            );
        }
    }

    private void ResolveNamed(
        NamedExpr named,
        string path,
        IReadOnlySet<string> parameters,
        bool allowAbstract
    )
    {
        foreach (var argument in named.Args)
        {
            if (IsCollection(argument))
            {
                Report(
                    "generic-argument-is-collection",
                    path,
                    $"'{argument.Text}' is a collection and cannot be an argument of '{named.Name}': a generated DTO owns and freezes its collections, which it cannot do for a member typed by a type parameter; wrap the collection in an object type (OT-CAT-054)"
                );
            }

            Resolve(argument, path, parameters, allowAbstract: false);
        }

        if (parameters.Contains(named.Name))
        {
            if (named.Args.Count > 0)
            {
                Report(
                    "arity-mismatch",
                    path,
                    $"the type parameter '{named.Name}' takes no type argument"
                );
            }

            return;
        }

        if (_objects.TryGetValue(named.Name, out var obj) && !_unionBases.Contains(named.Name))
        {
            if (obj.Parameters.Count != named.Args.Count)
            {
                Report(
                    "arity-mismatch",
                    path,
                    $"'{obj.Name}' takes {obj.Parameters.Count} type argument(s), '{named.Text}' gives {named.Args.Count}"
                );
                return;
            }

            if (obj.Abstract && !allowAbstract)
            {
                Report(
                    "abstract-type-used",
                    path,
                    $"'{obj.Name}' is abstract and may only be named as a parent"
                );
            }

            if (obj.Parameters.Count > 0)
            {
                CheckClosure(obj, named, path, new HashSet<string>(StringComparer.Ordinal));
            }

            return;
        }

        if (_enums.ContainsKey(named.Name) || _unions.ContainsKey(named.Name))
        {
            if (named.Args.Count > 0)
            {
                Report(
                    "arity-mismatch",
                    path,
                    $"'{named.Name}' takes no type argument, '{named.Text}' gives {named.Args.Count}"
                );
            }

            return;
        }

        Report(
            "unknown-type",
            path,
            $"'{named.Name}' is not a kind, a declared type or a type parameter here"
        );
    }

    /// <summary>Substitutes the arguments of a closed generic into its member types and parent and checks them.</summary>
    private void CheckClosure(
        ObjectDecl template,
        NamedExpr use,
        string path,
        HashSet<string> visited
    )
    {
        if (_nonRegular.Contains(template.Name) || !visited.Add(use.Text))
        {
            return;
        }

        if (visited.Count > MAX_INSTANTIATIONS || Size(use) > MAX_NODES)
        {
            _closureRefused.Add(template.Name);
            if (!_limitReported)
            {
                _limitReported = true;
                Report(
                    "generic-instantiation-limit",
                    path,
                    $"closing '{template.Name}' leads to more than {MAX_INSTANTIATIONS} closed types or an expression of more than {MAX_NODES} parts: the check stops here (OT-CAT-022)"
                );
            }

            return;
        }

        var bindings = template
            .Parameters.Zip(use.Args)
            .ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
        var texts = template.Members.Select(m => (m.Name, m.Type)).ToList();
        if (template.Parent is not null)
        {
            texts.Add(("parent", template.Parent));
        }

        foreach (var (name, text) in texts)
        {
            var expression = TypeExpressions.TryParse(text, out _);
            if (expression is null)
            {
                continue;
            }

            var closed = Substitute(expression, bindings);
            if (
                TypeExpressions.Depth(closed) is var depth
                && depth > MAX_NESTING
                && TypeExpressions.Depth(expression) <= MAX_NESTING
                && TypeExpressions.Depth(use) <= MAX_NESTING
            )
            {
                Report(
                    "type-nesting-too-deep",
                    path,
                    $"closing '{use.Text}' makes '{template.Name}.{name}' nest {depth} levels and the most is {MAX_NESTING} (OT-CAT-053)"
                );
            }

            foreach (var inner in NamedUses(closed).Where(n => n.Args.Count > 0))
            {
                if (
                    _objects.TryGetValue(inner.Name, out var innerTemplate)
                    && innerTemplate.Parameters.Count == inner.Args.Count
                )
                {
                    CheckClosure(innerTemplate, inner, path, visited);
                }
            }
        }
    }

    private static int Size(TypeExpr expression) => 1 + Children(expression).Sum(Size);

    /// <summary>A list, a map or <c>bytes</c>, or a nullable of one (OT-CAT-054).</summary>
    private static bool IsCollection(TypeExpr expression) =>
        expression switch
        {
            ListExpr or MapExpr or KindExpr { Kind: "bytes" } => true,
            NullableExpr nullable => IsCollection(nullable.Inner),
            _ => false,
        };

    /// <summary>The direct sub-expressions of <paramref name="expression"/>.</summary>
    internal static IEnumerable<TypeExpr> Children(TypeExpr expression) =>
        expression switch
        {
            ListExpr list => [list.Item],
            MapExpr map => [map.Value],
            NullableExpr nullable => [nullable.Inner],
            NamedExpr named => named.Args,
            _ => [],
        };

    private static IEnumerable<NamedExpr> NamedUses(TypeExpr expression)
    {
        if (expression is NamedExpr named)
        {
            yield return named;
        }

        foreach (var child in Children(expression))
        {
            foreach (var use in NamedUses(child))
            {
                yield return use;
            }
        }
    }

    private static TypeExpr Substitute(
        TypeExpr expression,
        Dictionary<string, TypeExpr> bindings
    ) =>
        expression switch
        {
            NamedExpr { Args.Count: 0 } named
                when bindings.TryGetValue(named.Name, out var bound) => bound,
            NamedExpr named => named with
            {
                Args = [.. named.Args.Select(a => Substitute(a, bindings))],
            },
            ListExpr list => list with { Item = Substitute(list.Item, bindings) },
            MapExpr map => map with { Value = Substitute(map.Value, bindings) },
            NullableExpr nullable => nullable with { Inner = Substitute(nullable.Inner, bindings) },
            _ => expression,
        };

    /// <summary>
    /// OT-CAT-023: every type needs a finite value. A node is a declared type or one closed use of a template; it has a
    /// value when everything its required members name has one. A list, a map and a nullable slot can be empty and need
    /// nothing; a union needs one case. The closed uses it visits are bounded by the regularity rule, and an expression of
    /// more than <see cref="MAX_NODES"/> parts is refused where the pass stops (<c>generic-instantiation-limit</c>).
    /// </summary>
    private void CheckFiniteValues()
    {
        var nodes = new Dictionary<string, (List<string> Needs, bool AnyOf)>(
            StringComparer.Ordinal
        );
        var queue = new Queue<(NamedExpr Use, string Path)>();
        foreach (var o in _model.Objects.Where(o => _objects[o.Name] == o))
        {
            queue.Enqueue(
                (
                    new NamedExpr(
                        o.Name,
                        [.. o.Parameters.Select(p => (TypeExpr)new NamedExpr(p, []))]
                    ),
                    "/types/" + Ordinal(o.Index)
                )
            );
        }

        foreach (var u in _unions.Values)
        {
            queue.Enqueue((new NamedExpr(u.Name, []), "/types/" + Ordinal(u.Index)));
        }

        var stopped = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var (use, path) = queue.Dequeue();
            if (nodes.ContainsKey(use.Text))
            {
                continue;
            }

            if (_workUnits >= MAX_WORK)
            {
                if (!_workReported)
                {
                    _workReported = true;
                    Report(
                        "generic-instantiation-limit",
                        path,
                        $"the finite-value check has visited {MAX_WORK} closed uses in this catalog and stops at '{use.Name}': the closures are too many to check (OT-CAT-022)"
                    );
                }

                break;
            }

            _workUnits++;
            if (
                Size(use) > MAX_NODES
                || _nonRegular.Contains(use.Name)
                || _closureRefused.Contains(use.Name)
            )
            {
                nodes[use.Text] = ([], false);
                if (Size(use) > MAX_NODES && stopped.Add(path))
                {
                    Report(
                        "generic-instantiation-limit",
                        path,
                        $"the finite-value check stops at '{use.Name}': a closed use of more than {MAX_NODES} parts (OT-CAT-022)"
                    );
                }

                continue;
            }

            var isBase = use.Name.StartsWith('@');
            var typeName = isBase ? use.Name[1..] : use.Name;
            if (!isBase && _unions.TryGetValue(use.Name, out var union))
            {
                var cases = union.Cases.Select(c => new NamedExpr(c.Type, [])).ToList();
                nodes[use.Text] = ([.. cases.Select(c => c.Text)], true);
                cases.ForEach(c => queue.Enqueue((c, path)));
                continue;
            }

            if (!_objects.TryGetValue(typeName, out var obj) || _enums.ContainsKey(typeName))
            {
                nodes[use.Text] = ([], false);
                continue;
            }

            var bindings = obj
                .Parameters.Zip(use.Args)
                .ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
            var needs = new List<NamedExpr>();
            foreach (var (member, expression) in TemplateExpressions(obj))
            {
                if (Substitute(expression, bindings) is not NamedExpr required)
                {
                    continue;
                }

                if (member == "/parent" && _unionBases.Contains(required.Name))
                {
                    needs.Add(new NamedExpr("@" + required.Name, []));
                }
                else if (_declared.Contains(required.Name))
                {
                    needs.Add(required);
                }
            }

            nodes[use.Text] = ([.. needs.Select(n => n.Text)], false);
            needs.ForEach(n => queue.Enqueue((n, path)));
        }

        var inhabited = Inhabited(nodes);
        foreach (var o in _model.Objects.Where(o => _objects[o.Name] == o && Chain(o) is not null))
        {
            var key = new NamedExpr(
                o.Name,
                [.. o.Parameters.Select(p => (TypeExpr)new NamedExpr(p, []))]
            ).Text;
            if (nodes.ContainsKey(key) && !inhabited.Contains(key))
            {
                Report(
                    "uninhabitable-type",
                    "/types/" + Ordinal(o.Index),
                    $"'{o.Name}' has no finite value: its required members lead back to itself"
                );
            }
        }

        foreach (
            var u in _model.Unions.Where(u =>
                _unions[u.Name] == u && nodes.ContainsKey(u.Name) && !inhabited.Contains(u.Name)
            )
        )
        {
            Report(
                "uninhabitable-type",
                "/types/" + Ordinal(u.Index),
                $"'{u.Name}' has no finite value: none of its cases has one"
            );
        }
    }

    /// <summary>The nodes that have a value: a worklist over the reverse edges, linear in nodes and edges.</summary>
    private HashSet<string> Inhabited(Dictionary<string, (List<string> Needs, bool AnyOf)> nodes)
    {
        bool Trivial(string need) => !nodes.ContainsKey(need) || _enums.ContainsKey(need);
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var reverse = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inhabited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var (key, (needs, anyOf)) in nodes)
        {
            pending[key] = anyOf
                ? (needs.Count == 0 || needs.Any(Trivial) ? 0 : 1)
                : needs.Count(n => !Trivial(n));
            foreach (var need in needs.Where(n => !Trivial(n)))
            {
                if (!reverse.TryGetValue(need, out var list))
                {
                    reverse[need] = list = [];
                }

                list.Add(key);
            }

            if (pending[key] == 0 && inhabited.Add(key))
            {
                queue.Enqueue(key);
            }
        }

        while (queue.Count > 0)
        {
            var done = queue.Dequeue();
            foreach (var dependent in reverse.GetValueOrDefault(done) ?? [])
            {
                if (!inhabited.Contains(dependent) && --pending[dependent] == 0)
                {
                    inhabited.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return inhabited;
    }
}
