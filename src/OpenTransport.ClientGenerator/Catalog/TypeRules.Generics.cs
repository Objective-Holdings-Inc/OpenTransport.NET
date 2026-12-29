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
    /// <summary>
    /// The limits of OT-CAT-022, the only budget of a catalog: the distinct closed uses, the parts of one closed use and of
    /// each closed member of it (a part is a name, a kind, <c>list</c>, <c>map</c> or <c>nullable</c>), and the parts of all the
    /// closed members together.
    /// </summary>
    private const int MAX_CLOSED_USES = 16_384;
    private const int MAX_NODES = 1024;
    private const long MAX_CLOSED_PARTS = 1_048_576;

    /// <summary>The most levels a type expression may nest: the depth limit of a value, OT-WIRE-600 (OT-CAT-053).</summary>
    public const int MAX_NESTING = 64;

    private readonly HashSet<string> _nonRegular = new(StringComparer.Ordinal);

    // Every closed use of the catalog, once, by structure (OT-CAT-022): the uses a limit refuses are in it too, so that
    // naming one again adds nothing and reports nothing. _closed holds those that closed completely.
    private readonly HashSet<TypeExpr> _closedUses = new(StructuralComparer.Instance);
    private readonly HashSet<TypeExpr> _closed = new(StructuralComparer.Instance);
    private readonly Dictionary<string, List<(string Path, TypeExpr Expression)>> _expressions =
        new(StringComparer.Ordinal);
    private long _closedParts;
    private bool _limitReported;

    // Set when the count of closed uses or the parts budget is passed: nothing is closed after it (OT-CAT-022).
    private bool _closingStopped;

    /// <summary>
    /// True when OT-CAT-022 closed <paramref name="use"/> completely: a use a limit refused, a template refused as
    /// <c>non-regular-generic</c> and a use nothing visited are not closed, and a walk of the catalog stops there (OT-CAT-111).
    /// </summary>
    internal bool WasClosed(TypeExpr use) => _closed.Contains(use);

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
            .DistinctBy(o => o.Name, StringComparer.Ordinal)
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

        // Two templates reach each other when they are in one strongly connected component of the graph of uses (Tarjan, with
        // an explicit stack): one pass for the catalog, and not a search for each use.
        var component = Components(
            templates.Keys,
            name => uses[name].Select(u => u.Use.Name).ToList()
        );

        foreach (var template in templates.Values)
        {
            foreach (var (path, use) in uses[template.Name])
            {
                var own = string.Join(",", template.Parameters);
                if (
                    component[use.Name] == component[template.Name]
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

    /// <summary>The strongly connected component of each node (Tarjan's algorithm, with an explicit stack).</summary>
    private static Dictionary<string, int> Components(
        IEnumerable<string> nodes,
        Func<string, List<string>> edgesOf
    )
    {
        var component = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var open = new Stack<string>();
        var onOpen = new HashSet<string>(StringComparer.Ordinal);
        var work = new Stack<(string Node, int Next)>();
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var counter = 0;
        var components = 0;
        foreach (var root in nodes)
        {
            if (order.ContainsKey(root))
            {
                continue;
            }

            work.Push((root, 0));
            while (work.Count > 0)
            {
                var (node, next) = work.Pop();
                if (order.TryAdd(node, counter))
                {
                    low[node] = counter++;
                    open.Push(node);
                    onOpen.Add(node);
                    edges[node] = edgesOf(node);
                }

                var targets = edges[node];
                var descended = false;
                for (var i = next; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (!order.ContainsKey(target))
                    {
                        work.Push((node, i + 1));
                        work.Push((target, 0));
                        descended = true;
                        break;
                    }

                    if (onOpen.Contains(target))
                    {
                        low[node] = Math.Min(low[node], order[target]);
                    }
                }

                if (descended)
                {
                    continue;
                }

                if (low[node] == order[node])
                {
                    string member;
                    do
                    {
                        member = open.Pop();
                        onOpen.Remove(member);
                        component[member] = components;
                    } while (member != node);
                    components++;
                }

                if (work.Count > 0)
                {
                    var parent = work.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }
            }
        }

        return component;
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
        bool allowAbstract,
        bool insideNullable = false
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
                CheckNullable(nullable, path, parameters, insideNullable);
                Resolve(
                    nullable.Inner,
                    path,
                    parameters,
                    allowAbstract: false,
                    insideNullable: true
                );
                break;
            case NamedExpr named:
                ResolveNamed(named, path, parameters, allowAbstract);
                break;
            default:
                break;
        }
    }

    private void CheckNullable(
        NullableExpr nullable,
        string path,
        IReadOnlySet<string> parameters,
        bool insideNullable
    )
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
            // a chain of nullables is one fault at its site, reported at the outermost level, not once per level
            if (!insideNullable)
            {
                Report(
                    "nested-nullable",
                    path,
                    $"'{nullable.Text}' nests nullable: a nullable of a nullable does not exist (OT-WIRE-550)"
                );
            }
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

            // A use that still names a type parameter is no closed use: it is closed when a closed use of its template is.
            if (obj.Parameters.Count > 0 && !Mentions(named, parameters))
            {
                CheckClosure(obj, named, path);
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

    /// <summary>
    /// OT-CAT-022: counts the closed use <paramref name="use"/> of <paramref name="template"/> once for the whole catalog and
    /// closes it: every closed member (the member types and the parent of the template with the arguments in place) is checked
    /// for its parts and its nesting, and the closed uses it names are closed in turn, depth first in member order. The
    /// first limit that is passed is reported once, at <paramref name="path"/>, the type expression whose closing reached
    /// it; a closed use that passes the count or the total of parts closes nothing more, and a closed use with a closed member of
    /// more than 1,024 parts closes no further member and is not built.
    /// </summary>
    private void CheckClosure(ObjectDecl template, NamedExpr use, string path)
    {
        // An explicit stack: the depth of the closing costs no stack.
        var pending = new Stack<(ObjectDecl Template, NamedExpr Use)>();
        pending.Push((template, use));
        while (pending.Count > 0 && !_closingStopped)
        {
            var (current, closing) = pending.Pop();
            // a use that names a type that is not declared is no closed use: the rule of that name reports it
            if (
                HasFreeName(closing)
                || _nonRegular.Contains(current.Name)
                || _closedUses.Contains(closing)
            )
            {
                continue;
            }

            if (_closedUses.Count >= MAX_CLOSED_USES)
            {
                Limit(
                    path,
                    () => $"the catalog has more than {MAX_CLOSED_USES} distinct closed uses"
                );
                _closingStopped = true;
                break;
            }

            _closedUses.Add(closing);
            if (Size(closing) > MAX_NODES)
            {
                Limit(
                    path,
                    () => $"the closed use '{DisplayOf(closing)}' has more than {MAX_NODES} parts"
                );
                continue;
            }

            var argumentSizes = closing.Args.Select(Size).ToList();
            var bindings = current
                .Parameters.Zip(closing.Args)
                .ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
            var inner = new List<(ObjectDecl, NamedExpr)>();
            var tooDeep = new List<string>();
            var complete = true;
            foreach (var (member, expression) in TemplateExpressionsOf(current))
            {
                var parts = ClosedParts(expression, current.Parameters, argumentSizes);
                if (parts > MAX_NODES)
                {
                    Limit(
                        path,
                        () =>
                            $"closing '{DisplayOf(closing)}' makes '{current.Name}{member}' a closed member of {parts} parts and the most is {MAX_NODES}"
                    );
                    complete = false;
                    break;
                }

                _closedParts += parts;
                if (_closedParts > MAX_CLOSED_PARTS)
                {
                    Limit(
                        path,
                        () =>
                            $"the closed members of the catalog have more than {MAX_CLOSED_PARTS} parts in all"
                    );
                    _closingStopped = true;
                    complete = false;
                    break;
                }

                var closed = Substitute(expression, bindings);
                if (
                    TypeExpressions.Depth(closed) is var depth
                    && depth > MAX_NESTING
                    && TypeExpressions.Depth(expression) <= MAX_NESTING
                    && TypeExpressions.Depth(closing) <= MAX_NESTING
                )
                {
                    tooDeep.Add(
                        $"closing '{DisplayOf(closing)}' makes '{current.Name}{member}' nest {depth} levels and the most is {MAX_NESTING} (OT-CAT-053)"
                    );
                }

                foreach (var named in NamedUses(closed).Where(n => n.Args.Count > 0))
                {
                    if (
                        _objects.TryGetValue(named.Name, out var innerTemplate)
                        && !_unionBases.Contains(named.Name)
                        && innerTemplate.Parameters.Count == named.Args.Count
                    )
                    {
                        inner.Add((innerTemplate, named));
                    }
                }
            }

            if (!complete)
            {
                // a closing that a limit stopped closes nothing it reaches and reports nothing but the limit
                continue;
            }

            foreach (var message in tooDeep)
            {
                Report("type-nesting-too-deep", path, message);
            }

            _closed.Add(closing);
            for (var i = inner.Count - 1; i >= 0; i--)
            {
                pending.Push(inner[i]);
            }
        }
    }

    /// <summary>True when the expression names something that is no declared type and no kind: an undeclared name.</summary>
    internal bool HasFreeName(TypeExpr expression)
    {
        var pending = new Stack<TypeExpr>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            var next = pending.Pop();
            if (next is NamedExpr { Args.Count: 0 } named && !_declared.Contains(named.Name))
            {
                return true;
            }

            foreach (var child in Children(next))
            {
                pending.Push(child);
            }
        }

        return false;
    }

    /// <summary>Reports the first limit that is passed, once; the message is built only for that one.</summary>
    private void Limit(string path, Func<string> reason)
    {
        if (_limitReported)
        {
            return;
        }

        _limitReported = true;
        Report(
            "generic-instantiation-limit",
            path,
            $"{reason()}: the check stops here (OT-CAT-022)"
        );
    }

    private const int DISPLAY_LENGTH = 64;

    /// <summary>The text of a closed use as a message shows it: never more than 64 characters of it, built without the rest.</summary>
    private static string DisplayOf(TypeExpr use)
    {
        var text = new System.Text.StringBuilder();
        AppendText(use, text);
        return text.Length <= DISPLAY_LENGTH
            ? text.ToString()
            : text.ToString(0, DISPLAY_LENGTH) + "...";
    }

    /// <summary>Appends the canonical text of <paramref name="expression"/> and stops once it is past the display length.</summary>
    private static void AppendText(TypeExpr expression, System.Text.StringBuilder text)
    {
        if (text.Length > DISPLAY_LENGTH)
        {
            return;
        }

        switch (expression)
        {
            case ListExpr list:
                text.Append("list<");
                AppendText(list.Item, text);
                text.Append('>');
                break;
            case NullableExpr nullable:
                text.Append("nullable<");
                AppendText(nullable.Inner, text);
                text.Append('>');
                break;
            case MapExpr map:
                text.Append(map.UuidKeys ? "map<uuid," : "map<");
                AppendText(map.Value, text);
                text.Append('>');
                break;
            case NamedExpr { Args.Count: > 0 } named:
                text.Append(named.Name).Append('<');
                for (var i = 0; i < named.Args.Count && text.Length <= DISPLAY_LENGTH; i++)
                {
                    if (i > 0)
                    {
                        text.Append(',');
                    }

                    AppendText(named.Args[i], text);
                }

                text.Append('>');
                break;
            case NamedExpr named:
                text.Append(named.Name);
                break;
            case KindExpr kind:
                text.Append(kind.Kind);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// The parts of a closed member, counted before it is built: the parts of the template's expression with each type
    /// parameter standing for the parts of its argument.
    /// </summary>
    private static long ClosedParts(
        TypeExpr expression,
        IReadOnlyList<string> parameters,
        List<int> argumentSizes
    )
    {
        long total = 0;
        var pending = new Stack<TypeExpr>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current is NamedExpr { Args.Count: 0 } named)
            {
                var index = -1;
                for (var i = 0; i < parameters.Count; i++)
                {
                    if (string.Equals(parameters[i], named.Name, StringComparison.Ordinal))
                    {
                        index = i;
                        break;
                    }
                }

                total += index >= 0 ? argumentSizes[index] : 1;
                continue;
            }

            total++;
            foreach (var child in Children(current))
            {
                pending.Push(child);
            }
        }

        return total;
    }

    /// <summary>The member types and the parent of a template, parsed once, with the path text that names them.</summary>
    private List<(string Path, TypeExpr Expression)> TemplateExpressionsOf(ObjectDecl template)
    {
        if (!_expressions.TryGetValue(template.Name, out var list))
        {
            _expressions[template.Name] = list = [.. TemplateExpressions(template)];
        }

        return list;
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

    /// <summary>The names an expression uses, depth first in the order they are written. An explicit stack: no stack for its depth.</summary>
    private static IEnumerable<NamedExpr> NamedUses(TypeExpr expression)
    {
        var pending = new Stack<TypeExpr>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current is NamedExpr named)
            {
                yield return named;
            }

            switch (current)
            {
                case ListExpr list:
                    pending.Push(list.Item);
                    break;
                case MapExpr map:
                    pending.Push(map.Value);
                    break;
                case NullableExpr nullable:
                    pending.Push(nullable.Inner);
                    break;
                case NamedExpr arguments:
                    for (var i = arguments.Args.Count - 1; i >= 0; i--)
                    {
                        pending.Push(arguments.Args[i]);
                    }

                    break;
                default:
                    break;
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
    /// OT-CAT-023: every type needs a finite value. A node is a declared type; it has a value when everything its required
    /// members name has one. A list, a map and a nullable slot can be empty and need nothing; a union needs one case. A
    /// generic is judged once, as written, taking each type parameter for a type that has a finite value; a use of it needs
    /// the generic itself and the argument of each parameter that the generic requires, which a generic that names another
    /// generic requires too. The check closes no use and has no budget: its work is bounded by the types and their members.
    /// What another rule has refused at its own place is taken to have a value and is not followed: a template refused as
    /// <c>non-regular-generic</c>, and a name, an arity or a <c>parent</c> that <c>unknown-type</c>, <c>arity-mismatch</c> or
    /// <c>parent-cycle</c> refuses.
    /// </summary>
    private void CheckFiniteValues()
    {
        var required = RequiredParameters();
        var nodes = new Dictionary<string, (List<string> Needs, bool AnyOf)>(
            StringComparer.Ordinal
        );
        foreach (var o in _model.Objects.Where(o => _objects[o.Name] == o))
        {
            if (_nonRegular.Contains(o.Name))
            {
                nodes[o.Name] = ([], false);
                continue;
            }

            var needs = new List<string>();
            // a parent that parent-cycle refuses is not followed
            var parentFollowed = ChainInfoOf(o).Depth >= 0;
            foreach (var (member, expression) in TemplateExpressionsOf(o))
            {
                if (member == "/parent" && !parentFollowed)
                {
                    continue;
                }

                if (
                    member == "/parent"
                    && expression is NamedExpr { Args.Count: 0 } parent
                    && _unionBases.Contains(parent.Name)
                )
                {
                    needs.Add("@" + parent.Name);
                }
                else
                {
                    Needs(expression, o.Parameters, required, needs);
                }
            }

            nodes[o.Name] = (needs, false);
        }

        foreach (var name in _unionBases)
        {
            var needs = new List<string>();
            foreach (var (_, expression) in TemplateExpressionsOf(_objects[name]))
            {
                Needs(expression, [], required, needs);
            }

            nodes["@" + name] = (needs, false);
        }

        foreach (var u in _unions.Values)
        {
            nodes[u.Name] = ([.. u.Cases.Select(c => c.Type)], true);
        }

        var inhabited = Inhabited(nodes);
        foreach (
            var o in _model.Objects.Where(o => _objects[o.Name] == o && ChainInfoOf(o).Depth >= 0)
        )
        {
            if (nodes.ContainsKey(o.Name) && !inhabited.Contains(o.Name))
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

    /// <summary>
    /// What the expression <paramref name="expression"/>, a required member of a type, needs: the declared types it names, and
    /// for a use of a generic the generic and the arguments at the parameters the generic requires.
    /// </summary>
    private void Needs(
        TypeExpr expression,
        IReadOnlyList<string> parameters,
        Dictionary<string, HashSet<int>> required,
        List<string> needs
    )
    {
        if (expression is not NamedExpr named)
        {
            return;
        }

        if (named.Args.Count == 0)
        {
            // A generic named without its arguments is an arity mismatch, which is refused at its own place.
            if (
                !parameters.Contains(named.Name)
                && _declared.Contains(named.Name)
                && !(_objects.TryGetValue(named.Name, out var plain) && plain.Parameters.Count > 0)
            )
            {
                needs.Add(named.Name);
            }

            return;
        }

        if (
            !_objects.TryGetValue(named.Name, out var generic)
            || _unionBases.Contains(named.Name)
            || generic.Parameters.Count != named.Args.Count
            || _nonRegular.Contains(named.Name)
        )
        {
            return;
        }

        needs.Add(named.Name);
        foreach (var index in required[named.Name])
        {
            Needs(named.Args[index], parameters, required, needs);
        }
    }

    /// <summary>
    /// The type parameters of each generic that its values need: a parameter that a required member is, or that a required
    /// argument of a generic it names needs. A worklist over the generics, which name each other: a generic is judged again
    /// only when a generic it names has a new required parameter.
    /// </summary>
    private Dictionary<string, HashSet<int>> RequiredParameters()
    {
        var required = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var generics = _model
            .Objects.Where(o => o.Parameters.Count > 0 && _objects[o.Name] == o)
            .ToList();
        foreach (var generic in generics)
        {
            required[generic.Name] = [];
        }

        var judged = generics.Where(g => !_nonRegular.Contains(g.Name)).ToList();
        var namedBy = new Dictionary<string, HashSet<ObjectDecl>>(StringComparer.Ordinal);
        foreach (var generic in judged)
        {
            foreach (var (_, expression) in TemplateExpressionsOf(generic))
            {
                foreach (var use in NamedUses(expression).Where(n => n.Args.Count > 0))
                {
                    if (!namedBy.TryGetValue(use.Name, out var users))
                    {
                        namedBy[use.Name] = users = new HashSet<ObjectDecl>(
                            ReferenceEqualityComparer.Instance
                        );
                    }

                    users.Add(generic);
                }
            }
        }

        var queue = new Queue<ObjectDecl>(judged);
        var queued = new HashSet<ObjectDecl>(judged, ReferenceEqualityComparer.Instance);
        while (queue.Count > 0)
        {
            var generic = queue.Dequeue();
            queued.Remove(generic);
            var changed = false;
            foreach (var (_, expression) in TemplateExpressionsOf(generic))
            {
                changed |= AddRequired(expression, generic, required);
            }

            if (changed && namedBy.TryGetValue(generic.Name, out var users))
            {
                foreach (var user in users.Where(queued.Add))
                {
                    queue.Enqueue(user);
                }
            }
        }

        return required;
    }

    private bool AddRequired(
        TypeExpr expression,
        ObjectDecl owner,
        Dictionary<string, HashSet<int>> required
    )
    {
        if (expression is not NamedExpr named)
        {
            return false;
        }

        if (named.Args.Count == 0)
        {
            for (var index = 0; index < owner.Parameters.Count; index++)
            {
                if (string.Equals(owner.Parameters[index], named.Name, StringComparison.Ordinal))
                {
                    return required[owner.Name].Add(index);
                }
            }

            return false;
        }

        if (
            !required.TryGetValue(named.Name, out var of)
            || _objects[named.Name].Parameters.Count != named.Args.Count
            || _nonRegular.Contains(named.Name)
        )
        {
            return false;
        }

        var changed = false;
        foreach (var index in of.ToList())
        {
            changed |= AddRequired(named.Args[index], owner, required);
        }

        return changed;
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
